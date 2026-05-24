using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;

namespace Egi.Bridge;

/// <summary>
/// Executes move_to / stop on the framework thread via vnavmesh, and owns the
/// async ack lifecycle: a move_to is acked `accepted` when it starts, then
/// `completed` on arrival or `failed` (with a code) if it can't path, gets
/// stuck, is superseded, or the danger reflex takes the wheel (combat).
///
/// One move at a time — the body is single-inhabitant. Tick() runs every frame
/// (driven by the dispatcher) to advance the in-flight move.
///
/// v1 caveats: "safe-zone only in solo" (commands.md) is approximated by
/// refusing to start in combat + aborting if combat begins mid-move — a precise
/// "does the path cross hostile territory" check is deferred. Cross-zone targets
/// aren't supported (vnavmesh pathing is within the loaded zone); an
/// out-of-zone point simply fails to path. Plugin unload does not halt an
/// in-flight move (vnavmesh keeps walking) — fine for supervised testing.
/// </summary>
internal sealed class MovementController
{
    /// <summary>Within this many units of the target counts as "arrived".</summary>
    private const float ArrivalTolerance = 3.0f;

    /// <summary>If movement never visibly starts within this long, give up (no path).</summary>
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(3);

    private readonly NavmeshIpc navmesh;
    private readonly IObjectTable objectTable;
    private readonly ICondition condition;
    private readonly IPluginLog log;

    private sealed record InFlight(EgiSession Session, string Id, Vector3 Target)
    {
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public bool ObservedMoving { get; set; }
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
        if (!navmesh.IsReady())
        {
            Ack(session, id, "failed", "navmesh_unavailable",
                "vnavmesh isn't installed/loaded, or its navmesh isn't built for this zone");
            return;
        }

        var player = objectTable.LocalPlayer;
        if (player == null)
        {
            Ack(session, id, "failed", "not_logged_in", "no character to move");
            return;
        }

        // Don't navigate while in combat. This is the v1 stand-in for the
        // commands.md "safe-zone only" rule in solo; combat-abort in Tick()
        // covers a fight that starts mid-move. A runtime safety denial, so
        // blocked_by_safety (per CommandSafety's note that some denials are
        // decided deeper in).
        if (condition[ConditionFlag.InCombat])
        {
            Ack(session, id, "rejected", "blocked_by_safety", "cannot navigate while in combat");
            return;
        }

        var target = new Vector3(
            (float?)command["x"] ?? 0f,
            (float?)command["y"] ?? 0f,
            (float?)command["z"] ?? 0f);

        // Supersede any move already in flight — the agent changed its mind.
        if (active != null)
            Ack(active.Session, active.Id, "failed", "superseded", "replaced by a new move_to");
        active = null;

        if (!navmesh.PathfindAndMoveTo(target, fly: false))
        {
            Ack(session, id, "failed", "no_path", "could not find a path to the destination");
            return;
        }

        active = new InFlight(session, id, target);
        Ack(session, id, "accepted", null, "moving");
        log.Information("egi: move_to ({X:F1}, {Y:F1}, {Z:F1}) started", target.X, target.Y, target.Z);
    }

    public void Stop(EgiSession session, string id)
    {
        navmesh.Stop();
        if (active != null)
        {
            Ack(active.Session, active.Id, "failed", "stopped", "movement stopped by command");
            active = null;
        }
        Ack(session, id, "completed", null, "stopped");
    }

    /// <summary>Advance the in-flight move. Framework thread only.</summary>
    public void Tick()
    {
        if (active == null) return;

        var player = objectTable.LocalPlayer;
        if (player == null) { Finish("failed", "player_gone", "the character is no longer present"); return; }

        var dist = Vector3.Distance(player.Position, active.Target);
        if (dist <= ArrivalTolerance)
        {
            navmesh.Stop();
            Finish("completed", null, "arrived");
            return;
        }

        // Combat began mid-move: the danger reflex takes the wheel.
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

        // Not moving any more.
        if (active.ObservedMoving)
            Finish("failed", "stuck", "stopped before reaching the destination");
        else if (DateTime.UtcNow - active.StartedAt > StartupGrace)
            Finish("failed", "no_path", "could not start moving toward the destination");
        // else: still within the startup grace — vnavmesh may still be computing the path.
    }

    private void Finish(string status, string? code, string detail)
    {
        if (active == null) return;
        Ack(active.Session, active.Id, status, code, detail);
        log.Information("egi: move_to {Status} ({Code})", status, code ?? "-");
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
