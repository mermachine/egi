using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;

namespace Egi.Bridge;

/// <summary>
/// The server end of the bridge: HttpListener-based WebSocket accept loop,
/// handshake state machine, single-inhabitant kick-race semantics.
///
/// Mirrors client-ts/src/mock-server.ts deliberately: same close codes, same
/// "do not disturb the incumbent until the challenger sends a valid hello"
/// pattern that fixes #1. The TS file is the canonical reference; if the
/// behavior of the two ever drifts, the TS version is right.
/// </summary>
internal sealed class EgiServer : IAsyncDisposable
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AcceptLoopShutdownGrace = TimeSpan.FromSeconds(2);

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly Func<Character> characterProvider;
    private readonly ModeHolder mode;
    private readonly DriverHolder driver;
    private readonly TranscriptRecorder? transcript;

    private readonly ConcurrentDictionary<WebSocket, byte> pending = new();
    private readonly object activeLock = new();
    private EgiSession? active;

    /// <summary>
    /// Commands from the agent, parsed off the recv-loop threadpool task and
    /// drained on the framework thread by the CommandDispatcher. Bounded with
    /// FullMode=Wait so a synchronous TryWrite returns false (never blocks the
    /// recv task) when full. Command volume is agent-driven and the dispatcher
    /// empties it every frame, so it effectively never fills — but if a flood
    /// ever did, we reject with an ack rather than grow without bound.
    /// </summary>
    private readonly Channel<(EgiSession Session, JObject Payload)> inbound =
        Channel.CreateBounded<(EgiSession Session, JObject Payload)>(
            new BoundedChannelOptions(256)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
            });

    /// <summary>Reader the CommandDispatcher drains on the framework thread.</summary>
    public ChannelReader<(EgiSession Session, JObject Payload)> InboundReader => inbound.Reader;

    private HttpListener? listener;
    private CancellationTokenSource? cts;
    private Task? acceptLoop;
    private int disposed;

    public bool IsListening => listener?.IsListening == true;
    public string BoundAddress => $"{config.BindAddress}:{config.Port}";
    public bool AuthEnabled => !string.IsNullOrEmpty(config.Secret);
    public bool HasActiveAgent => active != null;
    public DateTime? ActiveSince => active?.ConnectedAt;
    public string? ActiveRemote => active?.RemoteEndpoint;

    /// <summary>
    /// Bumped on every successful inhabitant handshake. The PerceptionPump
    /// reads this each framework tick and, on change, re-introduces the world
    /// (location + entity_nearby) to the freshly-connected agent — the fix for
    /// spawn-blindness, since those events are otherwise emit-on-change.
    /// </summary>
    public int ConnectionGeneration => Volatile.Read(ref connectionGeneration);
    private int connectionGeneration;

    /// <summary>
    /// Enqueue a wire event for the currently-connected agent, if any. Safe
    /// to call from any thread; no-op if no agent is connected. The bounded
    /// outbound channel is drop-oldest, so this never blocks the caller —
    /// suitable for IFramework.Update producers that must not stall the
    /// game thread.
    /// </summary>
    public void BroadcastEvent(object evt)
    {
        // Snapshot under the same lock that protects active assignment so
        // we can't race against a fresh promotion mid-broadcast. The lock
        // is held only for the reference read; the actual TryEnqueue is
        // already non-blocking and thread-safe on its own.
        EgiSession? session;
        lock (activeLock) { session = active; }
        session?.TryEnqueue(evt);
    }

    public EgiServer(
        Configuration config,
        IPluginLog log,
        Func<Character> characterProvider,
        ModeHolder mode,
        DriverHolder driver,
        TranscriptRecorder? transcript = null)
    {
        this.config = config;
        this.log = log;
        this.characterProvider = characterProvider;
        this.mode = mode;
        this.driver = driver;
        this.transcript = transcript;
    }

    /// <summary>
    /// Start listening. Returns synchronously (the accept loop runs in the
    /// background). Throws if the configured address is invalid or the bind
    /// fails — caller should surface the error to the user.
    /// </summary>
    public void Start()
    {
        if (listener != null) throw new InvalidOperationException("server already started");
        config.ValidateOrThrow();

        var prefix = $"http://{config.BindAddress}:{config.Port}/";
        var l = new HttpListener();
        l.Prefixes.Add(prefix);
        try
        {
            l.Start();
        }
        catch (HttpListenerException ex) when (ex.ErrorCode == 5)
        {
            // Windows: non-loopback HttpListener binds require admin or a URL ACL
            // reservation. This is the most common failure mode when someone
            // flips BindAddress to a LAN IP for the "agent on another machine"
            // topology — give them a useful pointer rather than a raw HRESULT.
            var user = $"{Environment.UserDomainName}\\{Environment.UserName}";
            throw new InvalidOperationException(
                $"Cannot bind to {prefix}: access denied. On Windows, non-loopback " +
                "binds need either administrator privileges or a one-time URL ACL " +
                "reservation. From an elevated shell: " +
                $"netsh http add urlacl url={prefix} user=\"{user}\"",
                ex);
        }

        this.listener = l;
        this.cts = new CancellationTokenSource();
        this.acceptLoop = Task.Run(() => AcceptLoopAsync(cts.Token));

        log.Information("egi: bridge listening on {Prefix} (auth={Auth})",
            prefix, AuthEnabled ? "enabled" : "disabled");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var l = listener!;
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await l.GetContextAsync().WaitAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            catch (HttpListenerException) { return; }    // listener stopped
            catch (ObjectDisposedException) { return; }  // listener disposed
            catch (Exception ex)
            {
                log.Error(ex, "egi: accept loop unexpected error; continuing");
                continue;
            }

            // Fire-and-forget handshake so a slow or hostile peer can't
            // block the next accept.
            _ = Task.Run(() => HandleAcceptAsync(context, ct));
        }
    }

    private async Task HandleAcceptAsync(HttpListenerContext context, CancellationToken ct)
    {
        if (!context.Request.IsWebSocketRequest)
        {
            context.Response.StatusCode = 400;
            try { context.Response.Close(); } catch { }
            return;
        }

        var remote = context.Request.RemoteEndPoint?.ToString() ?? "unknown";
        HttpListenerWebSocketContext wsCtx;
        try
        {
            wsCtx = await context.AcceptWebSocketAsync(subProtocol: null);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "egi: failed to accept websocket from {Remote}", remote);
            return;
        }

        var ws = wsCtx.WebSocket;
        pending.TryAdd(ws, 0);
        var promoted = false;

        try
        {
            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hsCts.CancelAfter(HandshakeTimeout);

            promoted = await DoHandshakeAsync(ws, remote, hsCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Either parent cancellation or handshake-timeout. From the peer's
            // perspective, treating both as "handshake timeout" is honest enough.
            try
            {
                await ws.CloseAsync(CloseCodes.HandshakeTimeout, "handshake timeout", CancellationToken.None);
            }
            catch { }
        }
        catch (Exception ex)
        {
            log.Warning(ex, "egi: handshake error from {Remote}", remote);
        }
        finally
        {
            pending.TryRemove(ws, out _);
            // If we didn't promote, the EgiSession never took ownership and we
            // own teardown here. If we did, the session owns it.
            if (!promoted)
            {
                try { ws.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// Receive one frame, validate it as a hello, and on success promote
    /// this socket to the active session (displacing any incumbent).
    /// Returns true if the socket was promoted (caller relinquishes
    /// ownership), false if the handshake failed (caller disposes).
    /// </summary>
    private async Task<bool> DoHandshakeAsync(WebSocket ws, string remote, CancellationToken ct)
    {
        var buffer = new byte[8 * 1024];
        var assembled = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                // Peer closed before sending hello. Nothing to do.
                return false;
            }
            assembled.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        if (result.MessageType != WebSocketMessageType.Text)
        {
            await ws.CloseAsync(CloseCodes.ExpectedHello, "expected text hello", ct);
            return false;
        }

        var text = Encoding.UTF8.GetString(assembled.GetBuffer(), 0, (int)assembled.Length);
        // The hello is read here, BEFORE the EgiSession exists — so it never
        // reaches the session's recv-loop transcript intercept. Tap it
        // directly so the transcript shows the full conversation including
        // its opening line (the recorder redacts the secret field for us).
        transcript?.RecordIn(text);

        HelloCommand? hello;
        try
        {
            hello = Wire.Deserialize<HelloCommand>(text);
        }
        catch
        {
            await ws.CloseAsync(CloseCodes.ExpectedHello, "expected hello (malformed JSON)", ct);
            return false;
        }

        if (hello == null || hello.Type != "hello")
        {
            await ws.CloseAsync(CloseCodes.ExpectedHello, "expected hello as first message", ct);
            return false;
        }

        if (AuthEnabled && hello.Secret != config.Secret)
        {
            await ws.CloseAsync(CloseCodes.Unauthorized, "unauthorized", ct);
            log.Warning("egi: rejected hello from {Remote} (bad or missing secret)", remote);
            return false;
        }

        if (hello.ProtocolVersion > Wire.ProtocolVersion)
        {
            await ws.CloseAsync(
                CloseCodes.UnsupportedVersion,
                $"unsupported protocolVersion {hello.ProtocolVersion} (server speaks {Wire.ProtocolVersion})",
                ct);
            return false;
        }

        // Valid hello. Promote — only NOW do we displace any incumbent
        // (the kick-race fix from #1).
        EgiSession? incumbent;
        EgiSession session;
        lock (activeLock)
        {
            incumbent = active;
            session = new EgiSession(ws, remote, OnInboundCommand, log, cts!.Token, transcript);
            active = session;
            // A new inhabitant has woken: bump the generation so the perception
            // pump re-introduces the world (location + entity_nearby) to them
            // on its next framework tick.
            Interlocked.Increment(ref connectionGeneration);
        }

        if (incumbent != null)
        {
            log.Information(
                "egi: replacing incumbent agent at {OldRemote} with new agent at {NewRemote}",
                incumbent.RemoteEndpoint, remote);
            await incumbent.CloseAsync(CloseCodes.Replaced, "replaced", CancellationToken.None);
            // The incumbent's completion-watcher (registered when it was promoted)
            // will dispose it once its loops exit; we don't await here.
        }

        log.Information("egi: agent connected from {Remote} (protocolVersion={Version})",
            remote, hello.ProtocolVersion);

        // Welcome carries the live character snapshot and the current mode + driver.
        var welcome = new WelcomeEvent
        {
            Character = characterProvider(),
            Mode = mode.Current,
            Driver = driver.Current,
        };
        session.TryEnqueue(welcome);

        // Watch for session completion to clear `active` and dispose. Fire-and-forget
        // is fine: the task only references the session and outer logger.
        _ = Task.Run(async () =>
        {
            try { await session.Completion; } catch { }
            lock (activeLock)
            {
                if (ReferenceEquals(active, session)) active = null;
            }
            try { await session.DisposeAsync(); } catch { }
            log.Information("egi: agent at {Remote} disconnected", remote);
        });

        return true;
    }

    /// <summary>
    /// Inbound handler, invoked on the session's recv-loop threadpool task. Does
    /// NO game-state work — it only checks framing and hands the command to the
    /// framework-thread CommandDispatcher via the bounded inbound queue, which is
    /// where validation + execution + the command_ack happen. (A duplicate hello
    /// after handshake is a protocol slip we log and ignore.)
    /// </summary>
    private void OnInboundCommand(EgiSession session, JObject command)
    {
        var type = (string?)command["type"] ?? "";

        if (type == "hello")
        {
            log.Warning("egi: received duplicate hello after handshake from {Remote}",
                session.RemoteEndpoint);
            return;
        }

        if (!inbound.Writer.TryWrite((session, command)))
        {
            // Queue full (pathological — the dispatcher drains every frame).
            // Tell the agent rather than drop its command silently.
            var id = (string?)command["id"] ?? "";
            session.TryEnqueue(new CommandAckEvent
            {
                CommandId = id,
                Status = "rejected",
                Code = "overloaded",
                Detail = "command queue is full; retry shortly",
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        try { cts?.Cancel(); } catch { }

        // Stop the listener — this unblocks any pending GetContextAsync.
        try { listener?.Stop(); } catch { }
        try { listener?.Close(); } catch { }

        // Wait for accept loop to drain (bounded).
        if (acceptLoop != null)
        {
            try
            {
                await Task.WhenAny(acceptLoop, Task.Delay(AcceptLoopShutdownGrace));
            }
            catch { }
        }

        // Close the active session if any.
        EgiSession? a;
        lock (activeLock) { a = active; active = null; }
        if (a != null)
        {
            try
            {
                await a.CloseAsync(WebSocketCloseStatus.NormalClosure, "shutting down", CancellationToken.None);
            }
            catch { }
            try { await a.DisposeAsync(); } catch { }
        }

        // Tear down any sockets still in handshake.
        foreach (var ws in pending.Keys)
        {
            try
            {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "shutting down", CancellationToken.None);
            }
            catch { }
            try { ws.Dispose(); } catch { }
        }
        pending.Clear();

        try { cts?.Dispose(); } catch { }
        log.Information("egi: bridge stopped");
    }
}
