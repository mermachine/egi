using System;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Egi;

/// <summary>
/// Entry point for the egi Dalamud plugin.
/// Phase 0 (this commit): scaffold only. Registers /egi, prints "online" on
/// load. No websocket, no event hooks yet. Just a heartbeat to confirm the
/// build, manifest, and dev-plugin loading path all work end to end.
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/egi";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IChatGui chatGui;
    private readonly ICommandManager commandManager;
    private readonly IPluginLog log;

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

        this.commandManager.AddHandler(CommandName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "egi bridge — currently a stub. Prints status. (Bridge not yet wired up.)",
            ShowInHelp = true,
        });

        this.log.Information("egi: plugin loaded. Bridge offline (scaffold only).");
        this.chatGui.Print("[egi] online — bridge not yet wired up. Phase 0 scaffold.");
    }

    public void Dispose()
    {
        this.commandManager.RemoveHandler(CommandName);
        this.log.Information("egi: plugin unloaded.");
    }

    private void OnCommand(string command, string args)
    {
        // For phase 0 the only behavior is "yes, I'm here." Subsequent phases
        // will dispatch subcommands (e.g. /egi status, /egi reload) from here.
        this.chatGui.Print("[egi] alive. Bridge not yet wired up.");
        this.log.Information("egi: /egi invoked with args: \"{Args}\"", args);
    }
}
