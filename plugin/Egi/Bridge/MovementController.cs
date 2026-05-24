using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;
using CSTargetSystem = FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Egi.Bridge;

/// <summary>
/// Executes move_to / stop / interact on the framework thread via vnavmesh (and
/// FFXIVClientStructs for the interact trigger), owning the async ack lifecycle:
/// accepted when motion starts, then completed on arrival/interact or failed
/// (no_path, stuck, danger, superseded, target_not_found, too_far, …).
///
/// interact = resolve the *nearest* entity matching {name}|{id} → navigate into
/// range → InteractWithObject, which opens the Talk window / quest UI. The agent
/// perceives the *result* via the dialogue/quest event stream.
///
/// Re-resolution after navigating uses GameObjectId, NOT EntityId: event/quest
/// NPCs nearly all share EntityId 0xE0000000, so an EntityId lookup grabs the
/// wrong NPC (it picked a far Baderon when we'd resolved Zanthael). GameObjectId
/// is genuinely unique per object.
///
/// v1 caveats: "safe-zone only" approximated by combat refusal/abort; cross-zone
/// targets unsupported; plugin unload doesn't halt an in-flight move.
/// </summary>
internal sealed class MovementController
{
    private const float ArrivalTolerance = 3.0f;
    /// <summary>How close vnavmesh is asked to get to an interact target.</summary>
    private const float InteractRange = 2.0f;
    /// <summary>Declare "arrived at an interact target" within this (looser than the nav range).</summary>
    private const float InteractArriveWithin = 4.0f;
    /// <summary>Refuse to interact past this — the game's own interact range is ~4.5y.</summary>
    private const float InteractMaxRange = 5.5f;
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(3);

    private readonly NavmeshIpc navmesh;
    private readonly IObjectTable objectTable;
    private readonly ICondition condition;
    private readonly IPluginLog log;

    private sealed record InFlight(EgiSession Session, string Id, Vector3 Target, float ArriveWithin)
    {
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public bool ObservedMoving { get; set; }
        /// <summary>If set, interact with this (unique) game object on arrival; else a plain move.</summary>
        public ulong? InteractGameObjectId { get; init; }
        public string? InteractName { get; init; }
    }

    private InFlight? active;

    public MovementController(NavmeshIpc navmesh, IObjectTable objectTable, ICondition condition, IPluginLog log)
    {
        this.navmesh = navmesh;
        this.objectTable = objectTable;
        this.condition = condition;
        this.log = log;
    }

    public void BeginMoveTo(EgiSession session, string id, JObject command)
    {
        var player = PreflightOrAck(session, id);
        if (player == null) return;

        var target = new Vector3(
            (float?)command["x"] ?? 0f,
            (float?)command["y"] ?? 0f,
            (float?)command["z"] ?? 0f);

        if (Vector3.Distance(player.Position, target) <= ArrivalTolerance)
        {
            Ack(session, id, "completed", null, "already there");
            return;
        }

        Supersede();
        if (!navmesh.PathfindAndMoveTo(target, fly: false))
        {
            Ack(session, id, "failed", "no_path", "could not find a path to the destination");
            return;
        }

        active = new InFlight(session, id, target, ArrivalTolerance);
        Ack(session, id, "accepted", null, "moving");
        log.Information("egi: move_to ({X:F1}, {Y:F1}, {Z:F1}) started", target.X, target.Y, target.Z);
    }

    public void BeginInteract(EgiSession session, string id, JObject command)
    {
        var player = PreflightOrAck(session, id);
        if (player == null) return;

        var target = ResolveTarget(command["target"], player.Position);
        if (target == null)
        {
            Ack(session, id, "failed", "target_not_found", "no nearby entity matched the target");
            return;
        }

        var name = target.Name.TextValue;
        var pos = target.Position;

        // Already in range? Interact immediately — no navigation, single ack.
        if (Vector3.Distance(player.Position, pos) <= InteractArriveWithin)
        {
            var (status, code, detail) = DoInteract(target, player.Position);
            Ack(session, id, status, code, detail);
            return;
        }

        Supersede();
        if (!navmesh.PathfindAndMoveCloseTo(pos, false, InteractRange))
        {
            Ack(session, id, "failed", "no_path", $"could not find a path to {name}");
            return;
        }

        active = new InFlight(session, id, pos, InteractArriveWithin)
        {
            InteractGameObjectId = target.GameObjectId,
            InteractName = name,
        };
        Ack(session, id, "accepted", null, $"approaching {name}");
        log.Information("egi: interact with {Name} — approaching", name);
    }

    public void Stop(EgiSession session, string id)
    {
        navmesh.Stop();
        if (active != null)
        {
            Ack(active.Session, active.Id, "failed", "stopped", "stopped by command");
            active = null;
        }
        Ack(session, id, "completed", null, "stopped");
    }

    /// <summary>
    /// Halt any in-flight movement because the human took the wheel (no agent
    /// command behind it). Stops vnavmesh and fails the active action with
    /// "human_driving" so the agent learns its move was pre-empted, not that it
    /// failed on its own. A no-op when nothing is in flight. Framework thread only.
    /// </summary>
    public void Cancel()
    {
        navmesh.Stop();
        if (active != null)
        {
            Ack(active.Session, active.Id, "failed", "human_driving",
                "the human took the wheel; movement was cancelled");
            active = null;
        }
    }

    /// <summary>Advance the in-flight action. Framework thread only.</summary>
    public void Tick()
    {
        if (active == null) return;

        var player = objectTable.LocalPlayer;
        if (player == null) { Finish("failed", "player_gone", "the character is no longer present"); return; }

        if (Vector3.Distance(player.Position, active.Target) <= active.ArriveWithin)
        {
            navmesh.Stop();
            OnArrived();
            return;
        }

        if (condition[ConditionFlag.InCombat])
        {
            navmesh.Stop();
            Finish("failed", "danger", "combat interrupted movement");
            return;
        }

        if (navmesh.Busy())
        {
            active.ObservedMoving = true;
            return;
        }

        if (active.ObservedMoving)
            Finish("failed", "stuck", "stopped before reaching the destination");
        else if (DateTime.UtcNow - active.StartedAt > StartupGrace)
            Finish("failed", "no_path", "could not start moving");
        // else: still within startup grace — vnavmesh may be computing the path.
    }

    private void OnArrived()
    {
        if (active == null) return;

        if (active.InteractGameObjectId is { } goid)
        {
            var player = objectTable.LocalPlayer;
            var obj = FindByGameObjectId(goid);
            if (player == null || obj == null)
            {
                Finish("failed", "target_gone", $"{active.InteractName} is no longer here");
                return;
            }
            var (status, code, detail) = DoInteract(obj, player.Position);
            Finish(status, code, detail);
        }
        else
        {
            Finish("completed", null, "arrived");
        }
    }

    /// <summary>Range-check, then fire the interaction. Shared by the immediate + on-arrival paths.</summary>
    private (string status, string? code, string detail) DoInteract(IGameObject obj, Vector3 playerPos)
    {
        var name = obj.Name.TextValue;
        var dist = Vector3.Distance(playerPos, obj.Position);
        if (dist > InteractMaxRange)
            return ("failed", "too_far", $"{name} is {dist:F1}m away — too far to interact");

        var (ok, result) = TryInteract(obj);
        return ok
            ? ("completed", null, $"interacted with {name} at {dist:F1}m (result={result})")
            : ("failed", "interact_failed", $"interaction with {name} threw");
    }

    /// <summary>Common preflight: navmesh ready, logged in, not in combat. Acks + returns null on failure.</summary>
    private IGameObject? PreflightOrAck(EgiSession session, string id)
    {
        if (!navmesh.IsReady())
        {
            Ack(session, id, "failed", "navmesh_unavailable",
                "vnavmesh isn't installed/loaded, or its navmesh isn't built for this zone");
            return null;
        }

        IGameObject? player = objectTable.LocalPlayer;
        if (player == null)
        {
            Ack(session, id, "failed", "not_logged_in", "no character");
            return null;
        }

        if (condition[ConditionFlag.InCombat])
        {
            Ack(session, id, "rejected", "blocked_by_safety", "cannot navigate/interact while in combat");
            return null;
        }

        return player;
    }

    private void Supersede()
    {
        if (active != null)
            Ack(active.Session, active.Id, "failed", "superseded", "replaced by a new command");
        active = null;
    }

    /// <summary>Resolve {name} | {id} against the object table, picking the NEAREST match.</summary>
    private IGameObject? ResolveTarget(JToken? target, Vector3 fromPos)
    {
        if (target == null) return null;
        var name = (string?)target["name"];
        var idStr = (string?)target["id"];
        var wantId = uint.TryParse(idStr, out var parsed) ? parsed : (uint?)null;

        IGameObject? best = null;
        var bestDist = float.MaxValue;
        for (var i = 0; i < objectTable.Length; i++)
        {
            var obj = objectTable[i];
            if (obj == null) continue;
            var match = (wantId is { } w && obj.EntityId == w)
                || (name != null && string.Equals(obj.Name.TextValue, name, StringComparison.OrdinalIgnoreCase));
            if (!match) continue;

            var d = Vector3.Distance(fromPos, obj.Position);
            if (d < bestDist) { bestDist = d; best = obj; }
        }
        return best;
    }

    private IGameObject? FindByGameObjectId(ulong gameObjectId)
    {
        for (var i = 0; i < objectTable.Length; i++)
        {
            var obj = objectTable[i];
            if (obj != null && obj.GameObjectId == gameObjectId) return obj;
        }
        return null;
    }

    /// <summary>
    /// Hard-target the object and fire the interaction. Returns (ok = no
    /// exception, result = InteractWithObject's raw return, surfaced in the ack
    /// so we can read what a working vs no-op interact reports). LoS off — we
    /// navigate into clear range first.
    /// </summary>
    private unsafe (bool ok, ulong result) TryInteract(IGameObject obj)
    {
        try
        {
            var native = (CSGameObject*)obj.Address;
            if (native == null) return (false, 0);
            var ts = CSTargetSystem.Instance();
            ts->SetHardTarget(native);
            var result = ts->InteractWithObject(native, false);
            log.Information("egi: interact issued with {Name} (result={Result})", obj.Name.TextValue, result);
            return (true, result);
        }
        catch (Exception ex)
        {
            log.Error(ex, "egi: interact threw");
            return (false, 0);
        }
    }

    private void Finish(string status, string? code, string detail)
    {
        if (active == null) return;
        Ack(active.Session, active.Id, status, code, detail);
        log.Information("egi: action {Status} ({Code})", status, code ?? "-");
        active = null;
    }

    private static void Ack(EgiSession session, string id, string status, string? code, string? detail)
    {
        session.TryEnqueue(new CommandAckEvent
        {
            CommandId = id,
            Status = status,
            Code = code,
            Detail = detail,
        });
    }
}
