using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;

namespace Egi.Bridge;

/// <summary>
/// One connected, fully-handshaked agent. Owns the WebSocket and runs two
/// threadpool loops: SendLoop drains an outbound bounded channel and writes
/// frames; RecvLoop reads frames, parses JSON, and hands a JObject to the
/// session's onInbound delegate.
///
/// Threading: the producer side of the outbound channel is thread-safe, so
/// any callsite can TryEnqueue freely. The onInbound delegate runs on the
/// recv loop's threadpool task — for phase 1 it does no game-state work,
/// only logs and acks. When real perception/command handlers land, the
/// pattern grows: server holds an inbound Channel&lt;JObject&gt;, recv writes
/// to it, IFramework.Update drains and dispatches on the main thread.
/// </summary>
internal sealed class EgiSession : IAsyncDisposable
{
    /// <summary>
    /// Bounded outbound channel. Drop-oldest is correct for this shape: the
    /// producer is eventually IFramework.Update which we cannot block, and
    /// the high-volume events (location/entity_nearby/hp_changed) are
    /// throttled at the producer per protocol/events.md. 256 slots is
    /// generous for the low-volume events we actually care about losing
    /// (welcome, command_ack, dialogue, zone_change). TODO: when real
    /// perception lands, consider a small priority hack so command_acks
    /// can never get evicted by a flood of position updates.
    /// </summary>
    private const int OutboundCapacity = 256;

    /// <summary>How long to wait for the send/recv loops to drain on dispose
    /// before aborting the socket. Keeps plugin unload bounded.</summary>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(2);

    private readonly WebSocket socket;
    private readonly Action<EgiSession, JObject> onInbound;
    private readonly IPluginLog log;
    private readonly TranscriptRecorder? transcript;
    private readonly Channel<object> outbound;
    private readonly CancellationTokenSource cts;
    private readonly Task sendLoop;
    private readonly Task recvLoop;
    private int disposed;

    public string RemoteEndpoint { get; }
    public DateTime ConnectedAt { get; } = DateTime.UtcNow;

    /// <summary>Completes when both loops have exited.</summary>
    public Task Completion => Task.WhenAll(sendLoop, recvLoop);

    public EgiSession(
        WebSocket socket,
        string remoteEndpoint,
        Action<EgiSession, JObject> onInbound,
        IPluginLog log,
        CancellationToken parentCt,
        TranscriptRecorder? transcript = null)
    {
        this.socket = socket;
        this.RemoteEndpoint = remoteEndpoint;
        this.onInbound = onInbound;
        this.log = log;
        this.transcript = transcript;
        this.outbound = Channel.CreateBounded<object>(new BoundedChannelOptions(OutboundCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        this.cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        // Start loops AFTER all fields are assigned so the loops never observe
        // a half-constructed `this`.
        this.sendLoop = Task.Run(() => SendLoopAsync(cts.Token));
        this.recvLoop = Task.Run(() => RecvLoopAsync(cts.Token));
    }

    /// <summary>
    /// Enqueue an event for delivery. Returns false only if the channel is
    /// closed (session shutting down) — never blocks. Drop-oldest backpressure
    /// means a true return doesn't guarantee the event reaches the wire if
    /// the agent is pathologically slow; high-rate events should self-throttle
    /// at the producer.
    /// </summary>
    public bool TryEnqueue(object evt) => outbound.Writer.TryWrite(evt);

    private async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var evt in outbound.Reader.ReadAllAsync(ct))
            {
                if (socket.State != WebSocketState.Open) break;
                var json = Wire.Serialize(evt);
                transcript?.RecordOut(json);
                var bytes = Encoding.UTF8.GetBytes(json);
                await socket.SendAsync(
                    new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    ct);
            }
        }
        catch (OperationCanceledException) { /* normal shutdown */ }
        catch (WebSocketException ex)
        {
            log.Debug(ex, "egi: send loop ended (websocket error) for {Remote}", RemoteEndpoint);
        }
        catch (Exception ex)
        {
            log.Error(ex, "egi: send loop crashed for {Remote}", RemoteEndpoint);
        }
        finally
        {
            // If send dies, the recv loop should also wind down.
            try { cts.Cancel(); } catch { /* may already be disposed */ }
        }
    }

    private async Task RecvLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var assembled = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                assembled.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        // Peer-initiated close. Acknowledge and exit.
                        try
                        {
                            await socket.CloseAsync(
                                WebSocketCloseStatus.NormalClosure,
                                "peer closed",
                                CancellationToken.None);
                        }
                        catch { /* socket already gone */ }
                        return;
                    }
                    assembled.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text)
                {
                    log.Warning("egi: ignoring non-text frame from {Remote}", RemoteEndpoint);
                    continue;
                }

                var text = Encoding.UTF8.GetString(assembled.GetBuffer(), 0, (int)assembled.Length);
                transcript?.RecordIn(text);
                JObject parsed;
                try
                {
                    parsed = JObject.Parse(text);
                }
                catch (Exception ex)
                {
                    log.Warning(ex, "egi: agent at {Remote} sent malformed JSON; ignoring", RemoteEndpoint);
                    continue;
                }

                try
                {
                    onInbound(this, parsed);
                }
                catch (Exception ex)
                {
                    // A handler bug must not kill the connection.
                    log.Error(ex, "egi: inbound handler threw for message from {Remote}", RemoteEndpoint);
                }
            }
        }
        catch (OperationCanceledException) { /* normal shutdown */ }
        catch (WebSocketException ex)
        {
            log.Debug(ex, "egi: recv loop ended (websocket error) for {Remote}", RemoteEndpoint);
        }
        catch (Exception ex)
        {
            log.Error(ex, "egi: recv loop crashed for {Remote}", RemoteEndpoint);
        }
        finally
        {
            try { cts.Cancel(); } catch { /* may already be disposed */ }
        }
    }

    /// <summary>
    /// Send a close frame and stop the send loop. Does NOT wait for the recv
    /// loop or dispose the socket — callers that want full teardown should
    /// also DisposeAsync.
    /// </summary>
    public async Task CloseAsync(WebSocketCloseStatus code, string reason, CancellationToken ct = default)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseAsync(code, reason, ct);
            }
        }
        catch (Exception ex)
        {
            log.Debug(ex, "egi: error during CloseAsync for {Remote} (ignored)", RemoteEndpoint);
        }
        finally
        {
            // Stop the send loop; recv will follow when the close frame round-trips
            // or when DisposeAsync aborts the socket.
            outbound.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        try { cts.Cancel(); } catch { }
        outbound.Writer.TryComplete();

        // Bounded wait so plugin unload never blocks longer than ShutdownGrace.
        var both = Task.WhenAll(sendLoop, recvLoop);
        var winner = await Task.WhenAny(both, Task.Delay(ShutdownGrace));
        if (winner != both)
        {
            log.Warning("egi: session loops for {Remote} did not finish within {Grace}; aborting socket",
                RemoteEndpoint, ShutdownGrace);
        }

        try { socket.Abort(); } catch { }
        try { socket.Dispose(); } catch { }
        try { cts.Dispose(); } catch { }
    }
}
