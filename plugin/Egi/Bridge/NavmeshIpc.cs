using System;
using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace Egi.Bridge;

/// <summary>
/// Thin, defensive wrapper over the vnavmesh plugin's IPC surface
/// (github.com/awgil/ffxiv_navmesh). vnavmesh is a separate, optional plugin,
/// so every call is wrapped: if it isn't installed — or the mesh isn't built
/// for the current zone — we degrade to a graceful "unavailable" (logged once)
/// instead of throwing into the game thread.
///
/// IPC keys + signatures are taken from vnavmesh's IPCProvider. If they drift in
/// a future vnavmesh version, calls here fail closed (caught), so the worst case
/// is "movement reports unavailable", never a crash. The keys are the single
/// thing to re-verify against the installed build during live testing.
/// </summary>
internal sealed class NavmeshIpc
{
    private readonly IPluginLog log;
    private readonly ICallGateSubscriber<bool> navIsReady;
    private readonly ICallGateSubscriber<Vector3, bool, bool> simpleMoveTo;
    private readonly ICallGateSubscriber<Vector3, bool, float, bool> simpleMoveCloseTo;
    private readonly ICallGateSubscriber<bool> simpleMoveInProgress;
    private readonly ICallGateSubscriber<bool> pathIsRunning;
    private readonly ICallGateSubscriber<object> pathStop;
    private readonly ICallGateSubscriber<object> navPathfindCancelAll;
    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> queryNearestPointReachable;
    private bool warned;

    public NavmeshIpc(IDalamudPluginInterface pi, IPluginLog log)
    {
        this.log = log;
        navIsReady = pi.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
        simpleMoveTo = pi.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo");
        simpleMoveCloseTo = pi.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo");
        simpleMoveInProgress = pi.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");
        pathIsRunning = pi.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        pathStop = pi.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
        navPathfindCancelAll = pi.GetIpcSubscriber<object>("vnavmesh.Nav.PathfindCancelAll");
        queryNearestPointReachable = pi.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPointReachable");
    }

    /// <summary>Navmesh loaded and ready to path. False (caught) if vnavmesh is absent.</summary>
    public bool IsReady() => Try(() => navIsReady.InvokeFunc(), false);

    /// <summary>Pathfind to dest and start walking. Returns whether movement started.</summary>
    public bool PathfindAndMoveTo(Vector3 dest, bool fly) =>
        Try(() => simpleMoveTo.InvokeFunc(dest, fly), false);

    /// <summary>Pathfind to within <paramref name="range"/> of dest and start walking.</summary>
    public bool PathfindAndMoveCloseTo(Vector3 dest, bool fly, float range) =>
        Try(() => simpleMoveCloseTo.InvokeFunc(dest, fly, range), false);

    /// <summary>True while vnavmesh is actively pathfinding or following a path.</summary>
    public bool Busy() =>
        Try(() => simpleMoveInProgress.InvokeFunc(), false) ||
        Try(() => pathIsRunning.InvokeFunc(), false);

    /// <summary>
    /// Is <paramref name="target"/> reachable on the current navmesh from
    /// the player's island? Returns true if vnavmesh finds a reachable
    /// navmesh point within the given search extents of the target. Returns
    /// false if no reachable point exists (e.g. target is on a different
    /// floor with no walkable path between, like Baderon upstairs at the
    /// Drowning Wench when Sho is in Bulwark Hall). Fails-OPEN if vnavmesh
    /// isn't loaded — we'd rather show the entity and risk a path-fail than
    /// silently hide it because navmesh is missing.
    /// </summary>
    public bool IsReachable(Vector3 target, float halfExtentXZ = 5f, float halfExtentY = 8f)
    {
        try
        {
            var point = queryNearestPointReachable.InvokeFunc(target, halfExtentXZ, halfExtentY);
            if (point is not { } p) return false;
            // The returned point can be reachable but FAR from the target
            // (e.g. the target floats above geometry, the nearest reachable
            // ground point is the floor below). If that point is more than
            // ~half the Y extent away from the target, treat as unreachable
            // — that gap typically means "different navmesh component."
            var dist = Vector3.Distance(p, target);
            return dist <= halfExtentY;
        }
        catch (Exception ex)
        {
            WarnOnce(ex);
            return true; // fail open
        }
    }

    /// <summary>
    /// Halt any current movement AND cancel any pending pathfind queries.
    /// vnavmesh has two layers — <c>SimpleMove.PathfindAndMoveTo</c> (queries
    /// a path, then drives Path) and <c>Path</c> (the follower that drives
    /// the body along waypoints). <c>Path.Stop</c> alone leaves any in-flight
    /// pathfind from SimpleMove to complete and re-issue a fresh path, which
    /// is exactly the "I move her away from the wall and she walks right
    /// back" bug we hit 2026-05-31. <c>Nav.PathfindCancelAll</c> drops the
    /// pending queries so SimpleMove has nothing to re-issue with.
    ///
    /// Order matters slightly: cancel the queries first so a query that
    /// completes between the two calls can't immediately kick a fresh Path.
    /// Both are safe to call when nothing is moving (no-op).
    /// </summary>
    public void Stop()
    {
        try { navPathfindCancelAll.InvokeAction(); }
        catch (Exception ex) { WarnOnce(ex); }
        try { pathStop.InvokeAction(); }
        catch (Exception ex) { WarnOnce(ex); }
    }

    private T Try<T>(Func<T> f, T fallback)
    {
        try { return f(); }
        catch (Exception ex) { WarnOnce(ex); return fallback; }
    }

    private void WarnOnce(Exception ex)
    {
        if (warned) return;
        log.Warning(ex, "egi: vnavmesh IPC unavailable — is the ffxiv_navmesh plugin installed and loaded?");
        warned = true;
    }
}
