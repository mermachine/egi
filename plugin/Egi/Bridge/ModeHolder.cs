namespace Egi.Bridge;

/// <summary>
/// Single source of truth for the bridge's current mode ("solo" | "coop"),
/// shared by the server (welcome / handshake), the perception pump (danger
/// reflex gating), and the command dispatcher (safety matrix + request_mode).
///
/// Reads happen on several threads — the handshake on a threadpool task, the
/// danger gate on the framework thread; writes happen only on the framework
/// thread (the dispatcher, via request_mode). A volatile reference is enough
/// for this single-field, last-writer-wins state: no torn reads, and nothing
/// needs a compound check-then-set across threads.
/// </summary>
internal sealed class ModeHolder
{
    private volatile string current;

    public ModeHolder(string initial) => current = initial;

    /// <summary>The current mode. Cheap; safe to read from any thread.</summary>
    public string Current => current;

    /// <summary>Set the mode. Called on the framework thread by request_mode.</summary>
    public void Set(string mode) => current = mode;
}
