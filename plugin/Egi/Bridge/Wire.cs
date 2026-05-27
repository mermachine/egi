using System;
using System.Net.WebSockets;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Egi.Bridge;

/// <summary>
/// JSON shapes for the egi wire protocol. Mirrors protocol/events.md and
/// protocol/commands.md. Field naming is camelCase to match the canonical
/// protocol; we install a CamelCasePropertyNamesContractResolver here and
/// reuse it everywhere we serialize.
///
/// Incoming commands beyond `hello` are intentionally NOT modeled as strong
/// types in this commit — we parse them to a JObject, ack with status
/// "rejected" and code "not_implemented", and grow the typed surface as
/// each command lands behind a real handler.
/// </summary>
internal static class Wire
{
    /// <summary>Protocol version this plugin speaks. Must match the TS client.</summary>
    public const int ProtocolVersion = 1;

    public static readonly JsonSerializerSettings JsonSettings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Include,
        Formatting = Formatting.None,
    };

    public static string Serialize(object value) =>
        JsonConvert.SerializeObject(value, JsonSettings);

    public static T? Deserialize<T>(string json) where T : class =>
        JsonConvert.DeserializeObject<T>(json, JsonSettings);

    /// <summary>UTC ISO 8601 with millisecond precision — matches JS Date.toISOString().</summary>
    public static string Now() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
}

/// <summary>
/// WebSocket close codes used by the egi protocol. The TS mock-server at
/// client-ts/src/mock-server.ts uses the same numbers, deliberately, so a
/// client can react to either implementation uniformly. 4000-4999 is the
/// private-use range reserved by RFC 6455 for application protocols.
/// </summary>
internal static class CloseCodes
{
    /// <summary>An incoming valid-hello displaced this socket. Single-inhabitant rule.</summary>
    public static readonly WebSocketCloseStatus Replaced = (WebSocketCloseStatus)4000;
    /// <summary>Hello carried a missing or wrong secret.</summary>
    public static readonly WebSocketCloseStatus Unauthorized = (WebSocketCloseStatus)4001;
    /// <summary>Hello carried a protocolVersion newer than this server speaks.</summary>
    public static readonly WebSocketCloseStatus UnsupportedVersion = (WebSocketCloseStatus)4002;
    /// <summary>Pending socket failed to send a hello before the handshake timeout.</summary>
    public static readonly WebSocketCloseStatus HandshakeTimeout = (WebSocketCloseStatus)4003;
    /// <summary>First message was not a valid hello (malformed JSON, wrong type, etc.).</summary>
    public static readonly WebSocketCloseStatus ExpectedHello = (WebSocketCloseStatus)4004;
}

/// <summary>The first message every connecting agent must send.</summary>
internal sealed record HelloCommand
{
    public string Type { get; init; } = "";
    public int ProtocolVersion { get; init; }
    public string? Secret { get; init; }
}

/// <summary>Character summary embedded in the welcome event.</summary>
internal sealed record Character
{
    public string Name { get; init; } = "";
    public string World { get; init; } = "";
    public string DataCenter { get; init; } = "";
    public string Job { get; init; } = "";
    public int Level { get; init; }
}

/// <summary>Sent immediately after a successful hello.</summary>
internal sealed record WelcomeEvent
{
    public string Type => "welcome";
    public string Timestamp { get; init; } = Wire.Now();
    public int ProtocolVersion { get; init; } = Wire.ProtocolVersion;
    public Character Character { get; init; } = new();
    public string Mode { get; init; } = "solo";
    /// <summary>"egi" | "human" — who holds the wheel at connect time.</summary>
    public string Driver { get; init; } = "egi";
}

/// <summary>
/// The bridge's mode (supervision posture) changed. Emitted when the mode
/// actually transitions — today only via a `request_mode` the plugin honored
/// (coop → solo); later also on a human-side toggle. Lets the agent (and the
/// consumer HUD) track its current leash without re-querying.
/// </summary>
internal sealed record ModeChangeEvent
{
    public string Type => "mode_change";
    public string Timestamp { get; init; } = Wire.Now();
    /// <summary>"solo" | "coop".</summary>
    public string Mode { get; init; } = "solo";
}

/// <summary>
/// Who holds the wheel changed (see <see cref="DriverHolder"/>). Orthogonal to
/// <see cref="ModeChangeEvent"/>: mode is the standing supervision posture,
/// driver is who acts right now. When driver flips to "human", egi's write
/// commands are suspended and in-flight movement is cancelled; perception keeps
/// flowing. The agent should treat "human" as "wait — I've been benched; ride
/// along and keep perceiving". See protocol/events.md "driver_change".
/// </summary>
internal sealed record DriverChangeEvent
{
    public string Type => "driver_change";
    public string Timestamp { get; init; } = Wire.Now();
    /// <summary>"egi" | "human".</summary>
    public string Driver { get; init; } = "egi";
}

/// <summary>Acknowledgement for a command from the agent. Carries the command's id.</summary>
internal sealed record CommandAckEvent
{
    public string Type => "command_ack";
    public string Timestamp { get; init; } = Wire.Now();
    public string CommandId { get; init; } = "";
    /// <summary>"accepted" | "rejected" | "completed" | "failed".</summary>
    public string Status { get; init; } = "rejected";
    /// <summary>Human-readable explanation.</summary>
    public string? Detail { get; init; }
    /// <summary>
    /// Machine-readable reason, on rejected/failed (allowed elsewhere):
    /// "blocked_by_safety" | "unknown_command" | "needs_human" | "human_driving" | …
    /// </summary>
    public string? Code { get; init; }
    /// <summary>Structured result payload (e.g. a query answer); null when nothing to return.</summary>
    public object? Data { get; init; }
}

/// <summary>Plugin-side error the agent should know about.</summary>
internal sealed record ErrorEvent
{
    public string Type => "error";
    public string Timestamp { get; init; } = Wire.Now();
    public string Code { get; init; } = "";
    public string Message { get; init; } = "";
}

/// <summary>
/// The character entered a new zone (or logged in / teleported).
/// <c>From</c> is null on the first transition the agent observes — the
/// pump deliberately does not synthesize a "from null to here" event at
/// connect time; the first real zone transition is the first one we fire.
/// </summary>
internal sealed record ZoneChangeEvent
{
    public string Type => "zone_change";
    public string Timestamp { get; init; } = Wire.Now();
    public string? From { get; init; }
    public string To { get; init; } = "";
    public uint TerritoryId { get; init; }
}

/// <summary>
/// A chat message visible to the character. <c>World</c> is populated only
/// when the sender SeString carries a PlayerPayload (typical for
/// cross-world senders); same-world senders leave it null.
///
/// We deliberately do NOT forward every XivChatType — combat log entries,
/// loot rolls, system noise, etc. are filtered out at the producer so
/// that the agent's perception channel stays narrative-rate. See
/// PerceptionPump.MapChannel for the allow-list.
/// </summary>
internal sealed record ChatEvent
{
    public string Type => "chat";
    public string Timestamp { get; init; } = Wire.Now();
    public string Channel { get; init; } = "";
    public string Sender { get; init; } = "";
    public string? World { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>
/// Throttled position update. Default cadence: every ~5s or on
/// significant movement (>20m). The agent doesn't need a 60Hz feed; it
/// needs a sense of place.
/// </summary>
internal sealed record LocationEvent
{
    public string Type => "location";
    public string Timestamp { get; init; } = Wire.Now();
    public float X { get; init; }
    public float Y { get; init; }
    public float Z { get; init; }
    public float Heading { get; init; }
    public string Zone { get; init; } = "";
}

/// <summary>One entity in an <see cref="EntityNearbyEvent"/>.</summary>
internal sealed record NearbyEntity
{
    /// <summary>Entity id as decimal string (game uses uint64; JSON safety).</summary>
    public string Id { get; init; } = "";
    /// <summary>"monster" | "npc" | "player" | "object".</summary>
    public string Kind { get; init; } = "";
    public string Name { get; init; } = "";
    public int Level { get; init; }
    public bool Hostile { get; init; }
    public float Distance { get; init; }
}

/// <summary>
/// Periodic snapshot of nearby entities. Crucial for the safety gate —
/// this is how solo_mode notices when something hostile is in range.
/// Capped at <see cref="PerceptionPump.MaxNearbyEntities"/> to bound
/// agent-side context cost; closer entities win when the cap bites.
/// </summary>
internal sealed record EntityNearbyEvent
{
    public string Type => "entity_nearby";
    public string Timestamp { get; init; } = Wire.Now();
    public NearbyEntity[] Entities { get; init; } = Array.Empty<NearbyEntity>();
}

/// <summary>Combat began or ended.</summary>
internal sealed record CombatStateEvent
{
    public string Type => "combat_state";
    public string Timestamp { get; init; } = Wire.Now();
    public bool InCombat { get; init; }
}

/// <summary>
/// Throttled HP update during combat (so the agent has some sense of
/// what's going on, even though they can't act on it).
/// </summary>
internal sealed record HpChangedEvent
{
    public string Type => "hp_changed";
    public string Timestamp { get; init; } = Wire.Now();
    public int HpPercent { get; init; }
    public bool InCombat { get; init; }
}

// --- Dialogue & narrative -------------------------------------------------

/// <summary>
/// One speaker's contiguous turn within a <see cref="DialogueEvent"/> or
/// <see cref="CutsceneEvent"/>. Adjacent lines from the same speaker are
/// concatenated into one of these by the pump before it ships the block.
/// </summary>
internal sealed record DialogueLine
{
    /// <summary>Speaker name, or null for unattributed narration / on-screen text.</summary>
    public string? Speaker { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>One selectable option in a <see cref="DialogueEvent"/>.</summary>
internal sealed record DialogueOption
{
    public int Index { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>
/// A <em>scene block</em> of NPC dialogue from the Talk window — not a single
/// line. The pump accumulates the contiguous lines of one conversation and
/// emits them as one event, waking the agent once, at a natural break. See
/// protocol/events.md "dialogue".
///
/// v1 source is the NPCDialogue chat channel, which carries the text but not
/// the player-choice options: <see cref="Options"/> stays null until the Talk
/// / SelectString addon hook lands (that path needs FFXIVClientStructs). For
/// the same reason the block is flushed on a quiet-gap debounce rather than a
/// precise window-close signal. The wire shape is final; only the producer
/// grows.
/// </summary>
internal sealed record DialogueEvent
{
    public string Type => "dialogue";
    public string Timestamp { get; init; } = Wire.Now();
    /// <summary>Quest/event name when the pump can resolve it, else null.</summary>
    public string? Scene { get; init; }
    public DialogueLine[] Lines { get; init; } = Array.Empty<DialogueLine>();
    /// <summary>Present only when the block paused for a player choice.</summary>
    public DialogueOption[]? Options { get; init; }
}

/// <summary>
/// One token-budgeted chunk of a cutscene. Cutscenes can be enormous, so
/// they're delivered as a sequence of chunks rather than line-by-line or
/// all-at-once. See protocol/events.md "cutscene".
/// </summary>
internal sealed record CutsceneEvent
{
    public string Type => "cutscene";
    public string Timestamp { get; init; } = Wire.Now();
    public DialogueLine[] Lines { get; init; } = Array.Empty<DialogueLine>();
    /// <summary>Zero-based index of this chunk within the cutscene.</summary>
    public int Chunk { get; init; }
    /// <summary>True when further chunks of this same cutscene will follow.</summary>
    public bool More { get; init; }
    /// <summary>
    /// Whether the game allows skipping. Not yet read authoritatively (the
    /// pump can't see the skip-prompt state without the addon layer); ships
    /// as true and is cosmetic until a phase-2 skip command exists.
    /// </summary>
    public bool Skippable { get; init; } = true;
}

/// <summary>
/// Quest state changed.
/// <para>
/// NOTE: no producer yet. Honest quest tracking needs QuestManager (from
/// FFXIVClientStructs), which this csproj deliberately doesn't reference. The
/// record exists so the wire surface is complete and the TS types can mirror
/// it; the producer is the explicit next dependency step. See PerceptionPump.
/// </para>
/// </summary>
internal sealed record QuestUpdateEvent
{
    public string Type => "quest_update";
    public string Timestamp { get; init; } = Wire.Now();
    public uint QuestId { get; init; }
    public string QuestName { get; init; } = "";
    /// <summary>"accepted" | "progress" | "completed" | "abandoned".</summary>
    public string State { get; init; } = "";
    public string? Objective { get; init; }
}

/// <summary>
/// The body's "busy" state changed — whether it is occupied in something the
/// agent should NOT be re-prompted to act through: a cutscene (including silent
/// video stretches with no text), gathering, crafting, an NPC event, or zoning.
/// Edge-triggered (emitted only when busy flips). Consumers gate idle-initiative
/// on this — re-prompt the agent only when the body is free. "No events" is not
/// the same as "idle"; this is how a quiet-but-busy body is distinguished from a
/// genuinely idle one. See protocol/events.md "activity".
/// </summary>
internal sealed record ActivityEvent
{
    public string Type => "activity";
    public string Timestamp { get; init; } = Wire.Now();
    /// <summary>True when occupied and not free to act.</summary>
    public bool Busy { get; init; }
    /// <summary>"cutscene" | "zoning" | "gathering" | "crafting" | "occupied", or null when free.</summary>
    public string? Kind { get; init; }
}

/// <summary>
/// Someone emoted at or near the character.
/// <para>
/// NOTE: no producer yet. Reliable actor + emote-name + targeted extraction
/// wants the emote hooks, not the fuzzy localized chat line; deferred so we
/// don't mislabel the wire fields. Record + seam only for now.
/// </para>
/// </summary>
internal sealed record EmoteReceivedEvent
{
    public string Type => "emote_received";
    public string Timestamp { get; init; } = Wire.Now();
    public string Actor { get; init; } = "";
    public string Emote { get; init; } = "";
    public bool Targeted { get; init; }
}

// --- Danger ---------------------------------------------------------------

/// <summary>The threat that triggered a <see cref="DangerEvent"/>.</summary>
internal sealed record Threat
{
    public string Name { get; init; } = "";
    /// <summary>"monster" | "npc" | "player" | "object".</summary>
    public string Kind { get; init; } = "";
    public float Distance { get; init; }
    public bool Hostile { get; init; }
}

/// <summary>
/// High-priority safety signal — a threat to the body the agent is too slow
/// to react to itself (the "RUN AWAY" event). See protocol/events.md "danger".
///
/// Fires only when egi is both alone AND actually driving (solo mode + egi
/// driver). In coop the human is driving any combat intentionally, and when the
/// human holds the wheel (driver = "human") the "stuck and alone" assumption is
/// false — either way combat_state + hp_changed already inform the agent and a
/// danger alert would be noise. <see cref="Response"/> is "alert" today — there's no
/// movement layer yet, so the plugin can only warn — and becomes "fleeing"
/// once vnavmesh lets it auto-retreat the body, without the wire shape
/// changing.
/// </summary>
internal sealed record DangerEvent
{
    public string Type => "danger";
    public string Timestamp { get; init; } = Wire.Now();
    /// <summary>"hostile_in_range" | "combat_started" | "low_hp".</summary>
    public string Reason { get; init; } = "";
    public Threat? Threat { get; init; }
    /// <summary>"alert" | "fleeing". Always "alert" until the movement layer lands.</summary>
    public string Response { get; init; } = "alert";
}

// --- Help ----------------------------------------------------------------

/// <summary>
/// The agent called for a human (via the `call_human` command), or — later —
/// the plugin escalated on its behalf. The consumer (runner / nightjar) owns
/// turning this into an out-of-band notification (phone push, Discord, a
/// sound); the bridge just makes the cry for help a uniform event on the
/// stream. See protocol/events.md "help_requested".
/// </summary>
internal sealed record HelpRequestedEvent
{
    public string Type => "help_requested";
    public string Timestamp { get; init; } = Wire.Now();
    /// <summary>"stuck" | "danger" | "scared" | "lonely" | "confused" | "wants_coop" | "other".</summary>
    public string Reason { get; init; } = "other";
    public string? Message { get; init; }
    /// <summary>Originating call_human id, or null if the plugin raised it autonomously.</summary>
    public string? CommandId { get; init; }
}
