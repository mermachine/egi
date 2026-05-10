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
}

/// <summary>Acknowledgement for a command from the agent. Carries the command's id.</summary>
internal sealed record CommandAckEvent
{
    public string Type => "command_ack";
    public string Timestamp { get; init; } = Wire.Now();
    public string CommandId { get; init; } = "";
    /// <summary>"accepted" | "rejected" | "completed" | "failed".</summary>
    public string Status { get; init; } = "rejected";
    public string? Detail { get; init; }
    public string? Code { get; init; }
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
