using System;
using System.Threading;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Plugin.Services;
using Egi.Bridge;
using LSheets = Lumina.Excel.Sheets;

namespace Egi.Perception;

/// <summary>
/// The unit that translates Dalamud's view of the world into wire events.
///
/// Owns subscriptions to the IClientState event surface (TerritoryChanged,
/// Login, Logout, ClassJobChanged, LevelChanged) and pushes the
/// corresponding wire events through <see cref="EgiServer.BroadcastEvent"/>.
/// Also maintains a cached <see cref="Character"/> snapshot so that
/// EgiServer's welcome handshake — which runs on a threadpool task —
/// doesn't have to call game-state accessors directly. (Dalamud's contract
/// is that LocalPlayer / sheet reads happen on the framework thread; we
/// honor that by populating the snapshot inside framework-thread events
/// and letting the threadpool only Volatile.Read it.)
///
/// Phase 1 scope: character snapshot + zone_change. Subsequent commits
/// extend this with chat, dialogue, quest, location, entity_nearby,
/// combat_state.
/// </summary>
internal sealed class PerceptionPump : IDisposable
{
    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IDataManager dataManager;
    private readonly IChatGui chatGui;
    private readonly IPluginLog log;
    private readonly EgiServer server;

    private Character snapshot = PlaceholderCharacter;
    private string lastZoneName = "";
    private uint lastTerritoryId;
    private int disposed;

    private static readonly Character PlaceholderCharacter = new()
    {
        Name = "(not logged in)",
        World = "",
        DataCenter = "",
        Job = "",
        Level = 0,
    };

    public PerceptionPump(
        IClientState clientState,
        IObjectTable objectTable,
        IDataManager dataManager,
        IChatGui chatGui,
        IPluginLog log,
        EgiServer server)
    {
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.dataManager = dataManager;
        this.chatGui = chatGui;
        this.log = log;
        this.server = server;

        // Bootstrap if the player is already logged in when the plugin loads.
        // Dalamud only attaches post-login per CLAUDE.md, so this is the
        // expected path on plugin enable; the Login handler covers the
        // fresh-login case (player relogs without restarting the game).
        if (clientState.IsLoggedIn)
        {
            RefreshCharacterSnapshot();
            BootstrapZone(clientState.TerritoryType);
        }

        clientState.Login += OnLogin;
        clientState.Logout += OnLogout;
        clientState.ClassJobChanged += OnClassJobChanged;
        clientState.LevelChanged += OnLevelChanged;
        clientState.TerritoryChanged += OnTerritoryChanged;
        chatGui.ChatMessage += OnChatMessage;
    }

    /// <summary>
    /// Latest cached character snapshot. Returned by reference; the
    /// snapshot itself is immutable (it's a record), so threadpool readers
    /// observe a coherent view. Volatile.Read pairs with the Volatile.Write
    /// in <see cref="RefreshCharacterSnapshot"/>.
    /// </summary>
    public Character CharacterSnapshot => Volatile.Read(ref snapshot);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        clientState.Login -= OnLogin;
        clientState.Logout -= OnLogout;
        clientState.ClassJobChanged -= OnClassJobChanged;
        clientState.LevelChanged -= OnLevelChanged;
        clientState.TerritoryChanged -= OnTerritoryChanged;
        chatGui.ChatMessage -= OnChatMessage;
    }

    // --- Dalamud event handlers (all run on the framework thread) ---

    private void OnLogin()
    {
        RefreshCharacterSnapshot();
        BootstrapZone(clientState.TerritoryType);
        log.Information("egi: player logged in — character snapshot refreshed");
    }

    private void OnLogout(int type, int code)
    {
        // Deliberately keep the last snapshot rather than reverting to the
        // placeholder. If an agent connects mid-logout, "still seeing who
        // they were" is friendlier than a sudden "(not logged in)" wipe.
        log.Information("egi: player logged out (type={Type} code={Code})", type, code);
    }

    private void OnClassJobChanged(uint classJobId) => RefreshCharacterSnapshot();
    private void OnLevelChanged(uint classJobId, uint level) => RefreshCharacterSnapshot();

    private void OnTerritoryChanged(uint territoryId)
    {
        var newName = ResolveTerritoryName(territoryId);
        var ev = new ZoneChangeEvent
        {
            From = string.IsNullOrEmpty(lastZoneName) ? null : lastZoneName,
            To = newName,
            TerritoryId = territoryId,
        };
        lastZoneName = newName;
        lastTerritoryId = territoryId;
        server.BroadcastEvent(ev);
    }

    // --- helpers (also framework-thread; called from the handlers above) ---

    private void RefreshCharacterSnapshot()
    {
        var player = objectTable.LocalPlayer;
        if (player == null)
        {
            // Edge case: event fired but LocalPlayer isn't available yet.
            // Leave the existing snapshot in place rather than wiping it.
            return;
        }

        var homeWorld = player.HomeWorld.ValueNullable;
        var classJob = player.ClassJob.ValueNullable;
        var dataCenter = homeWorld?.DataCenter.ValueNullable;

        var fresh = new Character
        {
            Name = player.Name.TextValue,
            World = homeWorld?.Name.ExtractText() ?? "",
            DataCenter = dataCenter?.Name.ExtractText() ?? "",
            Job = classJob?.Abbreviation.ExtractText() ?? "",
            Level = player.Level,
        };
        Volatile.Write(ref snapshot, fresh);
    }

    private void BootstrapZone(uint territoryId)
    {
        // Record current zone WITHOUT firing a zone_change — the agent
        // hasn't connected yet, and we want their first event to be the
        // next real transition rather than a synthetic "from null to here."
        lastZoneName = ResolveTerritoryName(territoryId);
        lastTerritoryId = territoryId;
    }

    private string ResolveTerritoryName(uint territoryId)
    {
        var sheet = dataManager.GetExcelSheet<LSheets.TerritoryType>();
        if (sheet == null) return $"Territory#{territoryId}";
        if (!sheet.TryGetRow(territoryId, out var row)) return $"Territory#{territoryId}";
        var placeName = row.PlaceName.ValueNullable?.Name.ExtractText();
        return string.IsNullOrWhiteSpace(placeName) ? $"Territory#{territoryId}" : placeName;
    }

    // --- chat ---

    private void OnChatMessage(IHandleableChatMessage message)
    {
        var channel = MapChannel(message.LogKind);
        if (channel == null)
        {
            // Filtered at the producer: combat-log entries, loot rolls,
            // glamour/alarm noise, NPCDialogue (which flows through the
            // Talk addon hook in a later commit), and so on. Keeping the
            // agent's perception channel narrative-rate.
            return;
        }

        // OriginalSender / OriginalMessage are the pre-plugin-modification
        // values — that's what the player would see on screen if no chat
        // bridge were rewriting things, and it's the honest input for the
        // agent. Modified versions are for plugins like TextToTalk that
        // mutate the displayed line.
        //
        // Both are Lumina ReadOnlySeString in modern Dalamud; ExtractText()
        // strips the rich payloads and yields the plain text the agent
        // actually wants to read. World extraction (walking the SeString
        // for a player payload's server name) is TODO — same-world chats
        // have no payload anyway, and the protocol allows null world.
        var sender = message.OriginalSender.ExtractText();
        var text = message.OriginalMessage.ExtractText();

        var ev = new ChatEvent
        {
            Channel = channel,
            Sender = sender,
            World = null,
            Text = text,
        };
        server.BroadcastEvent(ev);
    }

    /// <summary>
    /// Map an XivChatType to one of the protocol's channel strings, or null
    /// to drop the message. Allow-list rather than deny-list — the long
    /// tail of XivChatType is combat / system noise that the agent
    /// shouldn't see as "chat."
    /// </summary>
    private static string? MapChannel(XivChatType type) => type switch
    {
        XivChatType.Say => "say",
        XivChatType.Shout => "shout",
        XivChatType.Yell => "yell",
        XivChatType.TellIncoming or XivChatType.TellOutgoing => "tell",
        XivChatType.Party or XivChatType.CrossParty => "party",
        XivChatType.Alliance => "alliance",
        XivChatType.FreeCompany or XivChatType.FreeCompanyAnnouncement => "fc",
        XivChatType.Ls1 => "linkshell:1",
        XivChatType.Ls2 => "linkshell:2",
        XivChatType.Ls3 => "linkshell:3",
        XivChatType.Ls4 => "linkshell:4",
        XivChatType.Ls5 => "linkshell:5",
        XivChatType.Ls6 => "linkshell:6",
        XivChatType.Ls7 => "linkshell:7",
        XivChatType.Ls8 => "linkshell:8",
        XivChatType.NoviceNetwork => "novice",
        XivChatType.SystemMessage or XivChatType.SystemError or XivChatType.ErrorMessage => "system",
        // Deliberately excluded:
        //   NPCDialogue / NPCDialogueAnnouncements: routed through the
        //     Talk addon hook (separate `dialogue` event).
        //   StandardEmote / CustomEmote: emote_received belongs to its own
        //     event with `targeted` semantics, not bare chat.
        //   CrossLinkShell* / PvPTeam: protocol doesn't model these yet;
        //     skip until the spec adopts them rather than guess a shape.
        //   Combat log (Damage/Miss/Action/Item/Healing/GainBuff/...): the
        //     agent gets combat awareness through combat_state + hp_changed,
        //     not the line-by-line damage feed.
        _ => null,
    };

    // TODO: ExtractWorldFromSender — walk message.OriginalSender's
    // ReadOnlySeString payloads looking for the cross-world player payload
    // and pull the resolved server name. Modern Lumina ReadOnlySeString
    // has its own payload-walking surface that's distinct from the legacy
    // Dalamud SeString.Payloads; needs a focused look. The protocol
    // already allows world=null, so we ship without it.
}
