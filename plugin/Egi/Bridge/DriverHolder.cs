namespace Egi.Bridge;

/// <summary>
/// Single source of truth for who currently holds the wheel ("egi" | "human"),
/// the companion to <see cref="ModeHolder"/>. The two are deliberately
/// <em>orthogonal</em>:
///
/// <list type="bullet">
///   <item><b>mode</b> (solo/coop) is the standing supervision posture — is a
///   human supervising, and will egi start combat/duty content.</item>
///   <item><b>driver</b> (egi/human) is who is issuing actions <em>right now</em>.</item>
/// </list>
///
/// When the driver is "human", the dispatcher suspends egi's <em>write</em>
/// commands (move/interact/menu/etc.) and the danger reflex stays quiet (a human
/// is at the wheel, so the "stuck and alone" assumption is false). Perception is
/// never gated on the driver — egi keeps experiencing its body while being
/// piloted. This is the explicit gate that lets egi and the human share one body
/// without fighting over the controls; see CLAUDE.md "Task 12".
///
/// Threading mirrors ModeHolder: reads happen on several threads (the handshake
/// on a threadpool task, the danger gate + dispatcher on the framework thread);
/// writes happen only on the framework thread (the /egi command handler). A
/// volatile reference is enough for this single-field, last-writer-wins state.
/// </summary>
internal sealed class DriverHolder
{
    private volatile string current;

    public DriverHolder(string initial) => current = initial;

    /// <summary>The current driver ("egi" | "human"). Cheap; safe from any thread.</summary>
    public string Current => current;

    /// <summary>True when egi is autonomous (holds the wheel itself).</summary>
    public bool EgiDriving => current == "egi";

    /// <summary>Set the driver. Called on the framework thread by the /egi command.</summary>
    public void Set(string driver) => current = driver;
}
