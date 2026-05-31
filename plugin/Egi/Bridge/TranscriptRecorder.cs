using System;
using System.IO;
using System.Text;
using Dalamud.Plugin.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Egi.Bridge;

/// <summary>
/// Plugin-side JSONL wire-transcript — captures every inbound command and
/// outbound event to a file so a live session is observable from this side
/// without a second socket (which would <em>displace</em> the inhabitant
/// under the single-inhabitant rule, breaking exactly the use case we want
/// to watch). The downstream observer plan is a <c>mode:"observer"</c> hello
/// shape; until then, a transcript file is the bridge to "watch what's
/// happening" without interfering.
///
/// Lifecycle: always-on by default — <see cref="Plugin"/> auto-starts a
/// capture in its constructor so the very first hello after a plugin reload
/// is captured; <c>/egi transcript off</c> stops mid-session if needed.
/// Reload-aware (closes on plugin Dispose). Each Start creates a fresh
/// timestamped file under <c>{configDir}/transcripts/</c> — never
/// appended-to across sessions, so a transcript file always belongs to
/// exactly one capture window.
///
/// Threading: <see cref="RecordIn"/> / <see cref="RecordOut"/> are called
/// from the session's send/recv threadpool loops, possibly concurrently;
/// <see cref="Start"/> / <see cref="Stop"/> are called from the framework
/// thread via the <c>/egi transcript</c> command. A single lock guards the
/// writer — file I/O is cheap enough that the contention is invisible.
///
/// Failure isolation: a write failure auto-stops the recorder rather than
/// propagating; the bridge must keep working even if disk is full or the
/// file vanishes.
/// </summary>
internal sealed class TranscriptRecorder : IDisposable
{
    private readonly string baseDir;
    private readonly IPluginLog log;
    private readonly object writerLock = new();
    private StreamWriter? writer;
    private string? currentPath;
    private int disposed;

    public TranscriptRecorder(string baseDir, IPluginLog log)
    {
        this.baseDir = baseDir;
        this.log = log;
    }

    public bool IsActive
    {
        get { lock (writerLock) { return writer != null; } }
    }

    public string? CurrentPath
    {
        get { lock (writerLock) { return currentPath; } }
    }

    /// <summary>
    /// Open a new timestamped JSONL file under <c>{baseDir}/transcripts/</c>
    /// and start recording. Returns the absolute file path. Idempotent — if a
    /// recording is already active, returns the current path without opening
    /// a new file.
    /// </summary>
    public string Start()
    {
        lock (writerLock)
        {
            if (writer != null) return currentPath!;

            var dir = Path.Combine(baseDir, "transcripts");
            Directory.CreateDirectory(dir);
            // Filesystem-safe ISO timestamp (':' replaced with '-'). Sortable.
            var stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH-mm-ssZ");
            var path = Path.Combine(dir, $"egi-{stamp}.jsonl");

            // CreateNew so a clock-collision (two transcripts started within
            // the same second) bumps out cleanly instead of clobbering.
            var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true,
            };
            currentPath = path;

            writer.WriteLine($"{{\"t\":\"{Wire.Now()}\",\"event\":\"transcript_started\"}}");
            log.Information("egi: transcript started → {Path}", path);
            return path;
        }
    }

    /// <summary>Close the current transcript file. Idempotent.</summary>
    public void Stop()
    {
        lock (writerLock)
        {
            if (writer == null) return;
            try
            {
                writer.WriteLine($"{{\"t\":\"{Wire.Now()}\",\"event\":\"transcript_stopped\"}}");
                writer.Flush();
            }
            catch (Exception ex)
            {
                log.Warning(ex, "egi: transcript stop write failed (ignored)");
            }
            try { writer.Dispose(); } catch { }
            // currentPath is non-null by invariant (set in lock-step with writer
            // in Start) — the null-suppress matches the lock semantics, not a
            // best-effort guess.
            log.Information("egi: transcript stopped → {Path}", currentPath!);
            writer = null;
            currentPath = null;
        }
    }

    /// <summary>Record an inbound (agent → plugin) raw JSON message. The
    /// hello's <c>secret</c> is redacted before write — transcripts are
    /// debug-shareable, secrets are not.</summary>
    public void RecordIn(string rawJson) => Append("in", rawJson, redactHelloSecret: true);

    /// <summary>Record an outbound (plugin → agent) raw JSON message.</summary>
    public void RecordOut(string rawJson) => Append("out", rawJson, redactHelloSecret: false);

    private void Append(string dir, string rawJson, bool redactHelloSecret)
    {
        if (string.IsNullOrEmpty(rawJson)) return;
        lock (writerLock)
        {
            if (writer == null) return;
            try
            {
                var msg = redactHelloSecret ? RedactHelloSecret(rawJson) : rawJson;
                // One line per message; the wire JSON is embedded as the
                // "msg" value verbatim. No re-parsing — keeps the recorder
                // off the perception hot path.
                writer.Write("{\"t\":\"");
                writer.Write(Wire.Now());
                writer.Write("\",\"dir\":\"");
                writer.Write(dir);
                writer.Write("\",\"msg\":");
                writer.Write(msg);
                writer.WriteLine("}");
            }
            catch (Exception ex)
            {
                // A transcript write must NEVER take down the bridge. Drop the
                // recorder rather than let a disk error propagate into the
                // send/recv loops.
                log.Warning(ex, "egi: transcript append failed; auto-stopping");
                try { writer.Dispose(); } catch { }
                writer = null;
                currentPath = null;
            }
        }
    }

    /// <summary>
    /// Replace any <c>secret</c> field in a hello message with <c>"***"</c>.
    /// Cheap string pre-check avoids parsing every line (most messages aren't
    /// hellos); on hit we parse + rewrite + reserialize. Malformed input
    /// passes through untouched (the bridge's own warning path will catch it
    /// downstream).
    /// </summary>
    private static string RedactHelloSecret(string rawJson)
    {
        if (rawJson.IndexOf("\"hello\"", StringComparison.Ordinal) < 0) return rawJson;
        if (rawJson.IndexOf("\"secret\"", StringComparison.Ordinal) < 0) return rawJson;
        try
        {
            var obj = JObject.Parse(rawJson);
            if ((string?)obj["type"] == "hello" && obj["secret"] != null)
            {
                obj["secret"] = "***";
                return obj.ToString(Formatting.None);
            }
        }
        catch
        {
            // Malformed JSON — leave the raw line as-is; the bridge logs it
            // elsewhere.
        }
        return rawJson;
    }

    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref disposed, 1) != 0) return;
        Stop();
    }
}
