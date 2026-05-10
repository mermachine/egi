using System;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Egi.Bridge;

namespace Egi;

/// <summary>
/// Entry point for the egi Dalamud plugin.
///
/// Phase 1 (this commit): bridge wired up. The plugin starts a WebSocket
/// server bound to the configured address (loopback by default) and accepts
/// one connected agent at a time, with the kick-race semantics from
/// client-ts/src/mock-server.ts mirrored on the C# side. Welcome carries
/// stub character/mode data — real values come from IClientState in the
/// next commit, when the plugin starts emitting actual perception events.
/// Inbound commands are logged and acked as not_implemented for now.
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
    private readonly string? startupError;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        IChatGui chatGui,
        ICommandManager commandManager,
        IPluginLog log)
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
            this.server = new EgiServer(
                config,
                log,
                characterProvider: StubCharacter,
                modeProvider: () => "solo");
            this.server.Start();
            this.chatGui.Print($"[egi] online — bridge listening on {server.BoundAddress} " +
                $"(auth: {(server.AuthEnabled ? "enabled" : "disabled")}).");
        }
        catch (Exception ex)
        {
            this.startupError = ex.Message;
            this.server = null;
            this.log.Error(ex, "egi: bridge failed to start");
            this.chatGui.PrintError($"[egi] bridge failed to start: {ex.Message}");
        }
    }

    public void Dispose()
    {
        try
        {
            // Bounded shutdown: EgiServer/EgiSession both use grace timeouts so
            // this won't block the game's plugin-unload path indefinitely.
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
        var sub = (args ?? string.Empty).Trim().ToLowerInvariant();
        switch (sub)
        {
            case "":
            case "status":
                PrintStatus();
                break;
            default:
                this.chatGui.Print($"[egi] unknown subcommand \"{sub}\". Try \"/egi status\".");
                break;
        }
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
    }

    /// <summary>
    /// Stub character data for phase 1. Real values come from IClientState in
    /// the perception commit; sending placeholders now keeps this PR focused
    /// on the wire layer. Documented in protocol/events.md as the welcome
    /// payload shape.
    /// </summary>
    private static Character StubCharacter() => new()
    {
        Name = "Egi'ko Tia",
        World = "Sargatanas",
        DataCenter = "Aether",
        Job = "ACN",
        Level = 1,
    };
}
