using System;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Egi.Bridge;
using Egi.Perception;

namespace Egi;

/// <summary>
/// Entry point for the egi Dalamud plugin.
///
/// Phase 1 (this commit): bridge wired up + first slice of perception
/// (real character data in welcome, zone_change events on territory
/// transitions). Subsequent commits extend the perception layer with
/// chat, dialogue, quest, location, entity_nearby, combat_state.
///
/// Inbound commands are still acked as not_implemented today; the
/// IFramework-driven dispatcher lands in the phase-2 commits.
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/egi";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IChatGui chatGui;
    private readonly ICommandManager commandManager;
    private readonly IPluginLog log;

    private readonly Configuration config;
    private readonly EgiServer? server;
    private readonly PerceptionPump? perception;
    private readonly string? startupError;

    // Held for the /egi command handler (the human-side control surface). Set
    // inside the constructor's try, so nullable: null means the bridge failed
    // to start. mode/driver are the orthogonal control axes (supervision posture
    // vs who holds the wheel); movement is here so flipping to human-driver can
    // cancel an in-flight move.
    private ModeHolder? mode;
    private DriverHolder? driver;
    private MovementController? movement;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        IChatGui chatGui,
        ICommandManager commandManager,
        IPluginLog log,
        IClientState clientState,
        IObjectTable objectTable,
        IDataManager dataManager,
        IFramework framework,
        ICondition condition,
        IGameGui gameGui)
    {
        this.pluginInterface = pluginInterface;
        this.chatGui = chatGui;
        this.commandManager = commandManager;
        this.log = log;

        this.config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        // Persist immediately so the file appears with defaults on first run.
        this.pluginInterface.SavePluginConfig(this.config);

        this.commandManager.AddHandler(CommandName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "egi bridge — \"/egi\" or \"/egi status\" to inspect the bridge.",
            ShowInHelp = true,
        });

        try
        {
            // The two pieces have a one-way reference: the pump needs the server
            // to BroadcastEvent into, and the server pulls character data via a
            // closure over `this.perception`. We build the server first with a
            // lambda that reads `this.perception` lazily (it'll be non-null
            // before the lambda is invoked, because Start() comes after the
            // pump's construction below), then build the pump pointing at the
            // server, then Start.
            // Two orthogonal control axes, each a single source of truth:
            //   mode (solo/coop)   — supervision posture; read by server (welcome),
            //                        pump (danger gating), dispatcher (safety matrix);
            //                        written by request_mode. Starts solo; only a
            //                        human can widen it to coop (see CommandDispatcher).
            //   driver (egi/human) — who holds the wheel right now; read by the
            //                        dispatcher (suspend egi's writes) and the pump
            //                        (danger reflex); flipped by /egi driver. Starts
            //                        egi (autonomous); the human takes over on demand.
            this.mode = new ModeHolder("solo");
            this.driver = new DriverHolder("egi");

            this.server = new EgiServer(
                config,
                log,
                characterProvider: () => this.perception?.CharacterSnapshot ?? StubCharacter(),
                mode: this.mode,
                driver: this.driver);

            // Movement rides vnavmesh (a separate, optional plugin) via IPC;
            // NavmeshIpc degrades gracefully if it isn't installed. MovementController
            // owns the async move_to lifecycle; the dispatcher delegates to it.
            var navmesh = new NavmeshIpc(this.pluginInterface, log);
            this.movement = new MovementController(navmesh, objectTable, condition, log);

            // Dialogue UI write-side: menu_select (and, later in Task 5,
            // confirmation-dialog buttons). Parallel to MovementController —
            // small focused class so the addon-touching code lives in one place
            // and CommandDispatcher stays a router. PerceptionPump owns the read
            // side of the same UIs (SelectString → options on the wire).
            var dialogue = new DialogueController(gameGui, log);

            // Drains the server's inbound command queue on the pump's framework
            // tick. Built between the two so the pump can call it.
            var dispatcher = new CommandDispatcher(this.server, this.mode, this.driver, this.movement, dialogue, log);

            this.perception = new PerceptionPump(
                clientState, objectTable, dataManager, chatGui, gameGui, framework, condition, log, this.server,
                this.mode, this.driver, dispatcher);
            this.server.Start();
            this.chatGui.Print($"[egi] online — bridge listening on {server.BoundAddress} " +
                $"(auth: {(server.AuthEnabled ? "enabled" : "disabled")}).");
        }
        catch (Exception ex)
        {
            this.startupError = ex.Message;
            this.server = null;
            this.perception?.Dispose();
            this.perception = null;
            this.log.Error(ex, "egi: bridge failed to start");
            this.chatGui.PrintError($"[egi] bridge failed to start: {ex.Message}");
        }
    }

    public void Dispose()
    {
        try
        {
            // Tear down the perception pump first so it stops feeding the
            // bridge; then close the bridge bounded by its own grace timeout.
            this.perception?.Dispose();
            this.server?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "egi: error during bridge shutdown");
        }

        this.commandManager.RemoveHandler(CommandName);
        this.log.Information("egi: plugin unloaded.");
    }

    private void OnCommand(string command, string args)
    {
        var parts = (args ?? string.Empty).Trim().ToLowerInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sub = parts.Length > 0 ? parts[0] : "";
        switch (sub)
        {
            case "":
            case "status":
                PrintStatus();
                break;
            case "driver":
                HandleDriverCommand(parts.Length > 1 ? parts[1] : null);
                break;
            default:
                this.chatGui.Print(
                    $"[egi] unknown subcommand \"{sub}\". Try \"/egi status\" or \"/egi driver [human|egi]\".");
                break;
        }
    }

    /// <summary>
    /// The human-side wheel toggle. <c>/egi driver</c> flips who's driving;
    /// <c>/egi driver human|egi</c> sets it explicitly. Flipping to human cancels
    /// any in-flight egi movement (so the body stops fighting the human) and emits
    /// a driver_change so the agent knows it's been benched — but perception keeps
    /// streaming either way (egi still experiences its body while piloted). Runs on
    /// the framework thread (the command-manager callback), which is where the
    /// DriverHolder and MovementController want to be touched.
    /// </summary>
    private void HandleDriverCommand(string? arg)
    {
        if (this.driver == null || this.server == null)
        {
            this.chatGui.PrintError($"[egi] bridge offline: {this.startupError ?? "unknown error"}.");
            return;
        }

        string target;
        switch (arg)
        {
            case null:
                target = this.driver.EgiDriving ? "human" : "egi";
                break;
            case "human":
            case "egi":
                target = arg;
                break;
            default:
                this.chatGui.Print("[egi] usage: \"/egi driver\" (toggle) or \"/egi driver human|egi\".");
                return;
        }

        if (target == this.driver.Current)
        {
            this.chatGui.Print($"[egi] driver already {target}.");
            return;
        }

        this.driver.Set(target);
        if (target == "human")
            this.movement?.Cancel(); // halt egi's walk so it doesn't fight the human
        this.server.BroadcastEvent(new DriverChangeEvent { Driver = target });

        this.chatGui.Print(target == "human"
            ? "[egi] you have the wheel — egi's actions are suspended (it's still perceiving). \"/egi driver egi\" hands it back."
            : "[egi] egi has the wheel again — autonomy resumed.");
        this.log.Information("egi: driver changed → {Driver}", target);
    }

    private void PrintStatus()
    {
        if (this.server == null)
        {
            this.chatGui.PrintError($"[egi] bridge offline: {this.startupError ?? "unknown error"}.");
            return;
        }

        var s = this.server;
        this.chatGui.Print($"[egi] bridge listening on {s.BoundAddress} " +
            $"(auth: {(s.AuthEnabled ? "enabled" : "disabled")}).");
        if (s.HasActiveAgent && s.ActiveSince is { } since)
        {
            var uptime = DateTime.UtcNow - since;
            this.chatGui.Print(
                $"[egi] agent connected from {s.ActiveRemote} (since {since:HH:mm:ss}Z, {(int)uptime.TotalSeconds}s ago).");
        }
        else
        {
            this.chatGui.Print("[egi] no agent connected.");
        }

        var snap = this.perception?.CharacterSnapshot;
        if (snap != null)
        {
            this.chatGui.Print(
                $"[egi] character: {snap.Name} / {snap.World} / {snap.DataCenter} / {snap.Job} / lv{snap.Level}");
        }

        if (this.mode != null && this.driver != null)
        {
            var wheel = this.driver.EgiDriving ? "egi (autonomous)" : "human (egi's actions suspended)";
            this.chatGui.Print($"[egi] mode: {this.mode.Current} | driver: {wheel}");
        }
    }

    /// <summary>
    /// Last-resort character data if the perception pump never came up. Should
    /// not be reached in normal operation; the pump's PlaceholderCharacter
    /// handles the "not logged in" path more gracefully.
    /// </summary>
    private static Character StubCharacter() => new()
    {
        Name = "(bridge starting)",
        World = "",
        DataCenter = "",
        Job = "",
        Level = 0,
    };
}
