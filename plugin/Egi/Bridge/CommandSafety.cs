using Newtonsoft.Json.Linq;

namespace Egi.Bridge;

/// <summary>
/// The command safety gate: the static allow/deny matrix from commands.md
/// ("Safety semantics"). Every inbound command passes through here before any
/// executor runs.
///
/// This is the structural ToS boundary made code. Note what *isn't* here: there
/// is no combat command to allow or deny, because the vocabulary can't express
/// one. The gate's job is the non-combat matrix — chat gating and the
/// mode-dependent rules — not to be the thing standing between the agent and a
/// rotation. Keep it that way.
/// </summary>
internal static class CommandSafety
{
    /// <summary>
    /// The full command vocabulary (commands.md). Recognized here even when the
    /// executor doesn't exist yet, so "unknown type" stays distinct from "known
    /// but not implemented".
    /// </summary>
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "move_to", "follow", "stop",
        "interact", "menu_select", "dismiss_dialog",
        "emote", "chat", "posture",
        "query", "request_mode", "call_human",
    };

    public static bool IsKnown(string type) => Known.Contains(type);

    /// <summary>
    /// The <em>write</em> subset: commands that act on the world/body and would
    /// fight a human at the controls. These are suspended while the driver is
    /// "human" (see <see cref="DriverHolder"/>). Everything else — stop, query,
    /// request_mode, call_human — is a de-escalation or pure meta and stays
    /// honored even when the human holds the wheel. This is a static
    /// classification of the vocabulary; the runtime "is egi driving?" decision
    /// lives in the dispatcher, keeping it orthogonal to the commands.md matrix.
    /// </summary>
    private static readonly HashSet<string> Writes = new(StringComparer.Ordinal)
    {
        "move_to", "follow", "interact",
        "menu_select", "dismiss_dialog",
        "emote", "chat", "posture",
    };

    public static bool IsWrite(string type) => Writes.Contains(type);

    /// <summary>
    /// Is <paramref name="type"/> allowed in <paramref name="mode"/>? Encodes the
    /// commands.md matrix. <paramref name="command"/> is available for
    /// per-argument gates (e.g. a chat channel) as executors grow. On denial,
    /// <paramref name="reason"/> is the human-readable explanation for the ack.
    ///
    /// Note: move_to / interact return true here even in solo, where they carry
    /// *internal* restrictions (safe-zone only / non-combat NPCs). Those are
    /// runtime refusals the executor raises once it exists — still a
    /// blocked_by_safety ack, just decided deeper in.
    /// </summary>
    public static bool IsAllowed(string type, string mode, JObject command, out string reason)
    {
        reason = "";
        switch (type)
        {
            case "move_to":
            case "follow":
            case "stop":
            case "interact":
            case "menu_select":
            case "dismiss_dialog":
            case "emote":
            case "posture":
            case "query":
            case "request_mode":
            case "call_human": // asking for a human is never unsafe
                return true;

            case "chat":
                // No chat executor yet, so all chat is rejected for now. The
                // *planned* policy is visibility-tiered, not a blanket block:
                // the real risk is social/detection (a nearby player reporting
                // the character as a bot), not message content. So private /
                // known-audience channels (tell, party, fc) open up, while
                // public broadcast (say, shout, yell, cross-world) stays gated
                // behind a human being present (coop). See commands.md "chat".
                // Until the executor lands: fail closed.
                reason = "chat has no executor yet (planned: visibility-tiered — see commands.md)";
                return false;

            default:
                reason = $"no safety rule defined for \"{type}\"";
                return false;
        }
    }
}
