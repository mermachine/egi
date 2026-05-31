using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Text;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using Egi.Bridge;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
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
    private readonly IGameGui gameGui;
    private readonly IFramework framework;
    private readonly ICondition condition;
    private readonly IPluginLog log;
    private readonly EgiServer server;
    private readonly ModeHolder mode;
    private readonly DriverHolder driver;
    private readonly CommandDispatcher dispatcher;
    private readonly NavmeshIpc navmesh;

    private Character snapshot = PlaceholderCharacter;
    private string lastZoneName = "";
    private uint lastTerritoryId;
    private int disposed;

    // --- world-perception throttle state (framework-thread only) ---

    /// <summary>Cap on entity_nearby payload size so flood zones don't bloat agent context.</summary>
    public const int MaxNearbyEntities = 30;

    private const float LocationDistanceThreshold = 20f;

    private static readonly TimeSpan EntityNearbyCadence = TimeSpan.FromSeconds(3);
    private const float EntityNearbyMaxDistance = 50f;

    /// <summary>Y-axis difference at which we skip the vnavmesh reachability
    /// check (entity is clearly on the same floor, IPC would be wasted). Most
    /// of an NPC's vertical variation comes from the model's bounding box and
    /// minor ramps — anything within this window is "same level enough."</summary>
    private const float SameFloorYDelta = 2f;

    /// <summary>Search half-extents passed to vnavmesh's NearestPointReachable
    /// query for entity reachability filtering. XZ half-extent stays small
    /// (NPCs are points, not areas); Y half-extent is the floor-height budget
    /// — a reachable navmesh point this far below the entity is "the floor
    /// they're on," anything further is a different floor we can't reach.</summary>
    private const float ReachabilityHalfExtentXZ = 2f;
    private const float ReachabilityHalfExtentY = 5f;

    /// <summary>Cadence for hp_changed during combat, plus a delta gate to suppress noise.</summary>
    private static readonly TimeSpan HpEmitCadence = TimeSpan.FromSeconds(1);
    private const int HpEmitPercentDelta = 5;

    private Vector3? lastLocationPosition;

    /// <summary>Last connection generation we re-introduced the world for. A
    /// change (a new inhabitant connected) invalidates the spatial throttle so
    /// we re-emit a fresh location + entity_nearby snapshot — see
    /// <see cref="EgiServer.ConnectionGeneration"/>.</summary>
    private int lastConnectionGeneration;

    /// <summary>Cached "busy" state (cutscene / gather / craft / occupied /
    /// zoning) for edge-only activity emission. Touched on the condition
    /// callback + framework thread only.</summary>
    private bool busyCached;
    private string? busyKind;

    private DateTime lastEntityNearbyEmit = DateTime.MinValue;
    /// <summary>Signature of the last-emitted nearby set, for change-only emission.</summary>
    private string lastEntitySignature = "";

    private DateTime lastHpEmit = DateTime.MinValue;
    private int lastHpPercentSent = -1;

    private bool inCombatCached;
    private bool bootstrapped;

    // --- narrative accumulator (framework-thread only) ---

    /// <summary>Soft per-chunk token budget for cutscenes (rough chars/4 estimate).</summary>
    private const int CutsceneChunkTokenCap = 500;

    private readonly List<DialogueLine> narrativeBuffer = new(16);
    private bool narrativeIsCutscene;
    private int cutsceneChunkIndex;
    private bool wasInCutscene;

    /// <summary>Last Talk-addon line read, so each distinct line is fed once.</summary>
    private string lastTalkText = "";

    /// <summary>Was AddonTalk visible last tick? Falling edge = Talk closed = flush
    /// the buffered non-cutscene dialogue as one scene block. Replaces the older
    /// quiet-gap debounce, which fragmented long conversations and (worse) let
    /// the chat-NPCDialogue path double-capture lines the addon already read —
    /// the Ahldskyf "captured twice, joined by \n" bug (live-verify.md
    /// 2026-05-27).</summary>
    private bool wasTalkVisible;

    // --- AddonTalk auto-advance ----------------------------------------------
    //
    // Dwell-then-click: only advance once the page text has been STABLE across
    // ≥N consecutive ticks (typewriter done). Clicking every frame would throw
    // text away — the addon read is the only capture path, so a still-typing
    // page must be allowed to settle. After clicking we also enforce a small
    // per-key throttle so a fast-typewritten line can't spin the advance loop.

    /// <summary>Stable-reads needed before auto-advance fires. At 60fps that's ≥1
    /// frame of "same text twice in a row" — enough to mean the typewriter has
    /// stopped writing characters.</summary>
    private const int TalkStableReadsToAdvance = 2;

    /// <summary>Belt-and-suspenders minimum gap between two auto-advance clicks.
    /// The natural cycle (click → new page → typewriter → stable) already paces
    /// itself; this only matters if a typewriter completes inside a single tick.</summary>
    private static readonly TimeSpan TalkAdvanceCooldown = TimeSpan.FromMilliseconds(200);

    private int talkStableReads;
    private DateTime lastTalkAdvanceAt = DateTime.MinValue;

    /// <summary>Was AddonSelectString visible last tick? Rising edge = a choice
    /// just appeared = flush the buffered dialogue with the options attached.
    /// The agent wakes on the choice; <c>menu_select</c> commits it.</summary>
    private bool wasSelectStringVisible;

    /// <summary>Was AddonSelectYesno visible last tick? Mirror of
    /// <see cref="wasSelectStringVisible"/> for the Yes/No (and optional third
    /// button) confirmation dialog. Never auto-confirmed — the agent gets the
    /// choice surfaced and commits it via <c>menu_select</c>.</summary>
    private bool wasSelectYesnoVisible;

    /// <summary>Was AddonJournalAccept visible last tick? Rising edge = a
    /// quest offer just appeared = flush a dialogue event with the offer body
    /// + Accept/Decline options. The agent reads + decides via menu_select;
    /// executor is already wired in DialogueController.</summary>
    private bool wasJournalAcceptVisible;

    /// <summary>Was AddonJournalResult visible last tick? Rising edge = a
    /// quest completion window just appeared = flush a dialogue event with
    /// the completion body + Complete/Decline options.</summary>
    private bool wasJournalResultVisible;

    /// <summary>Hard cap on the option list we ship — defends against a corrupt
    /// EntryCount read or a future menu with absurdly many entries.</summary>
    private const int MaxSelectStringEntries = 32;

    /// <summary>Minimum text-node length to include in JournalAccept/Result
    /// body reads. Filters out button labels ("Accept" = 6 chars) and short
    /// UI labels while keeping prose quest descriptions.</summary>
    private const int JournalBodyMinTextLength = 10;

    // --- quest tracking (Task 13) --------------------------------------------

    /// <summary>How often the quest log is scanned for state changes.
    /// QuestManager reads aren't free (touches many fields per quest) so we
    /// don't poll every frame; once a second is plenty for narrative pacing.</summary>
    private static readonly TimeSpan QuestScanCadence = TimeSpan.FromSeconds(1);

    private DateTime lastQuestScanAt = DateTime.MinValue;
    private int lastQuestScanGeneration = -1;

    /// <summary>Last-seen active quest snapshot, keyed by questId. Value is the
    /// quest's current sequence number — used to detect "progress" updates
    /// (the sequence ticks up as objectives complete).</summary>
    private readonly Dictionary<ushort, byte> lastActiveQuests = new(16);

    /// <summary>Last-seen objective text per active quest, parsed from the
    /// <c>_ToDoList</c> addon. When this changes for a known questId we emit
    /// a fresh <c>quest_update progress</c> so the agent's stream carries the
    /// new objective — they don't have to ask. The sequence number tracks the
    /// game's mechanical step; the objective text tracks the player-facing
    /// "what to do next" line, and the two don't always change together.</summary>
    private readonly Dictionary<ushort, string> lastObjectives = new(16);

    // --- danger: the "RUN AWAY" reflex (solo-mode only) ---

    /// <summary>A hostile this close (or closer) while solo trips a danger alert.</summary>
    private const float HostileAttackRange = 12f;
    private const int DangerLowHpPercent = 25;
    private static readonly TimeSpan DangerCooldown = TimeSpan.FromSeconds(8);

    private DateTime lastDangerEmit = DateTime.MinValue;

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
        IGameGui gameGui,
        IFramework framework,
        ICondition condition,
        IPluginLog log,
        EgiServer server,
        ModeHolder mode,
        DriverHolder driver,
        CommandDispatcher dispatcher,
        NavmeshIpc navmesh)
    {
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.dataManager = dataManager;
        this.chatGui = chatGui;
        this.gameGui = gameGui;
        this.framework = framework;
        this.condition = condition;
        this.log = log;
        this.server = server;
        this.mode = mode;
        this.driver = driver;
        this.dispatcher = dispatcher;
        this.navmesh = navmesh;

        // The initial snapshot / zone / combat reads touch game state
        // (LocalPlayer, Excel sheets, condition flags), which Dalamud only
        // permits on the framework thread. Modern Dalamud can construct a
        // plugin OFF that thread (async plugin load), so doing these reads in
        // the ctor threw "not on main thread" when the plugin was reloaded
        // while already logged in. Defer the one-time bootstrap to the first
        // OnFrameworkUpdate tick, which is guaranteed to be on the framework
        // thread. (See EnsureBootstrapped.)
        clientState.Login += OnLogin;
        clientState.Logout += OnLogout;
        clientState.ClassJobChanged += OnClassJobChanged;
        clientState.LevelChanged += OnLevelChanged;
        clientState.TerritoryChanged += OnTerritoryChanged;
        chatGui.ChatMessage += OnChatMessage;
        condition.ConditionChange += OnConditionChange;
        framework.Update += OnFrameworkUpdate;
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
        condition.ConditionChange -= OnConditionChange;
        framework.Update -= OnFrameworkUpdate;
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

    /// <summary>
    /// One-time initial read of logged-in character / zone / combat state. Runs
    /// on the first framework tick (never in the ctor — see the ctor comment),
    /// so the game-state accessors are touched on the framework thread.
    /// Idempotent.
    /// </summary>
    private void EnsureBootstrapped()
    {
        if (bootstrapped) return;
        bootstrapped = true;

        if (clientState.IsLoggedIn)
        {
            RefreshCharacterSnapshot();
            BootstrapZone(clientState.TerritoryType);
        }
        inCombatCached = condition[ConditionFlag.InCombat];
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
        // NPC dialogue (the Talk window) is mirrored into the chat pipeline as
        // the NPCDialogue kinds. Two possible sources for the same content:
        // this chat event AND the direct AddonTalk read in TickTalkAddon.
        // Empirically they BOTH fire for some Talk windows (Ahldskyf, 2026-05-27),
        // which produced lines captured twice — joined by \n — when accumulated.
        // Resolution: AddonTalk is the source of truth for non-cutscene dialogue
        // (it's the only path that catches every Talk window AND will carry
        // player-choice options once SelectString reading lands). The
        // chat-NPCDialogue path is kept only for **cutscenes**, which don't
        // reach AddonTalk (TickTalkAddon gates itself off via IsInCutscene).
        if (message.LogKind is XivChatType.NPCDialogue or XivChatType.NPCDialogueAnnouncements)
        {
            if (!IsInCutscene()) return; // AddonTalk owns this; don't double-feed
            var npcName = message.OriginalSender.ExtractText();
            AccumulateNarrative(
                speaker: string.IsNullOrWhiteSpace(npcName) ? null : npcName,
                text: message.OriginalMessage.ExtractText());
            return;
        }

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

    // --- combat state ---

    private void OnConditionChange(ConditionFlag flag, bool value)
    {
        if (flag == ConditionFlag.InCombat && value != inCombatCached)
        {
            inCombatCached = value;
            server.BroadcastEvent(new CombatStateEvent { InCombat = value });

            if (value)
            {
                // Combat started. In solo_mode the agent can't fight and is too
                // slow to dodge, so the plugin owns the reflex. EmitDanger gates on
                // mode + cooldown, so this is a no-op in coop.
                EmitDanger("combat_started", FindNearestHostile());
            }
            else
            {
                // Combat ended — reset the HP throttle so a fresh future combat
                // emits its first hp_changed without being suppressed by a
                // stale "we just sent X% recently" gate.
                lastHpPercentSent = -1;
                lastHpEmit = DateTime.MinValue;
            }
        }

        // Any condition change might flip the body's *busy* state — a cutscene
        // starting/ending, gathering, crafting, an NPC event, zoning. Recompute
        // and emit on the edge so consumers can gate idle-initiative on "free"
        // rather than on event-silence (a silent cutscene emits nothing else).
        UpdateBusy();
    }

    /// <summary>Recompute the busy state; emit an ActivityEvent on a change.</summary>
    private void UpdateBusy()
    {
        var (busy, kind) = ComputeBusy();
        if (busy == busyCached && kind == busyKind) return;
        busyCached = busy;
        busyKind = kind;
        server.BroadcastEvent(new ActivityEvent { Busy = busy, Kind = kind });
    }

    /// <summary>
    /// Is the body occupied in something the agent should NOT be re-prompted
    /// through? Checked in priority order so <c>kind</c> is the most salient
    /// reason. Combat is deliberately NOT here — it's handled separately (the
    /// danger reflex + the consumer's own combat check), and it's a state the
    /// agent is meant to react to, not sit silently-idle through.
    /// </summary>
    private (bool busy, string? kind) ComputeBusy()
    {
        if (condition[ConditionFlag.OccupiedInCutSceneEvent]
            || condition[ConditionFlag.WatchingCutscene]
            || condition[ConditionFlag.WatchingCutscene78])
            return (true, "cutscene");
        if (condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51])
            return (true, "zoning");
        if (condition[ConditionFlag.Gathering])
            return (true, "gathering");
        if (condition[ConditionFlag.Crafting])
            return (true, "crafting");
        if (condition[ConditionFlag.OccupiedInEvent]
            || condition[ConditionFlag.OccupiedInQuestEvent]
            || condition[ConditionFlag.OccupiedSummoningBell]
            || condition[ConditionFlag.Occupied30]
            || condition[ConditionFlag.Occupied33]
            || condition[ConditionFlag.Occupied38]
            || condition[ConditionFlag.Occupied39])
            return (true, "occupied");
        return (false, null);
    }

    // --- framework tick: location, entity_nearby, hp_changed ---

    private void OnFrameworkUpdate(IFramework fw)
    {
        // Defensive: any throw here would propagate into Dalamud's update
        // loop. Catch and log so a bug in perception can't take the game
        // thread down with it.
        try
        {
            EnsureBootstrapped();
            // Tick the command dispatcher: advance any in-flight movement and
            // dispatch newly queued commands, so their effects (a mode change,
            // an arrival) are visible to this same frame's perception + gating.
            dispatcher.Tick();
            TickLocationAndEntities();
            TickHp();
            TickTalkAddon();
            TickSelectString();
            TickSelectYesno();
            TickJournalAccept();
            TickJournalResult();
            TickQuests();
            TickNarrative();
        }
        catch (Exception ex)
        {
            log.Error(ex, "egi: perception tick threw");
        }
    }

    private void TickLocationAndEntities()
    {
        // A newly-woken inhabitant is spawn-blind: location and entity_nearby
        // are emit-on-change, so without a nudge a fresh connection perceives
        // nothing until the body crosses a threshold. On each new inhabitant,
        // invalidate the spatial throttle so this very tick re-emits a fresh
        // location + entity_nearby — the world reintroduces itself to a
        // newly-woken egi.
        var generation = server.ConnectionGeneration;
        if (generation != lastConnectionGeneration)
        {
            lastConnectionGeneration = generation;
            lastLocationPosition = null;
            lastEntitySignature = "";
            lastEntityNearbyEmit = DateTime.MinValue;
        }

        var player = objectTable.LocalPlayer;
        if (player == null) return; // not logged in / between zones

        // During a cutscene the agent is watching a scene, not navigating —
        // suppress positional telemetry entirely. (Combat can't start mid-
        // cutscene either, so the safety scan isn't needed here.)
        if (IsInCutscene()) return;

        var now = DateTime.UtcNow;
        var pos = player.Position;

        // location is ambient status, not narrative: emit only on real movement,
        // never on an idle heartbeat. A stationary character emits nothing; the
        // consumer keeps the last position as its current-status snapshot.
        var moved = lastLocationPosition is null
            || Vector3.Distance(lastLocationPosition.Value, pos) >= LocationDistanceThreshold;
        if (moved)
        {
            server.BroadcastEvent(new LocationEvent
            {
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                Heading = player.Rotation,
                Zone = lastZoneName,
            });
            lastLocationPosition = pos;
        }

        // entity_nearby: scan on a fixed cadence (cheap), but EmitEntityNearby
        // only ships an event when the set actually changes.
        if ((now - lastEntityNearbyEmit) >= EntityNearbyCadence)
        {
            EmitEntityNearby(player, pos);
            lastEntityNearbyEmit = now;
        }
    }

    private void EmitEntityNearby(IPlayerCharacter player, Vector3 playerPos)
    {
        // Walk the full object table once, filter to "things the agent
        // would notice in their immediate vicinity," sort by distance,
        // cap at MaxNearbyEntities. Keeps payload bounded in busy zones
        // (a Lominsa aetheryte plaza has hundreds of objects in range).
        var collected = new List<NearbyEntity>(64);
        NearbyEntity? nearestHostile = null;
        for (var i = 0; i < objectTable.Length; i++)
        {
            var obj = objectTable[i];
            if (obj == null) continue;
            if (obj.EntityId == player.EntityId) continue; // skip self

            var kind = MapObjectKind(obj);
            if (kind == null) continue; // not a thing the agent perceives as an entity

            var distance = Vector3.Distance(playerPos, obj.Position);
            if (distance > EntityNearbyMaxDistance) continue;

            // Reachability filter: drop entities on a different navmesh
            // island from the player (typically: different floors with no
            // walkable path between, like Baderon upstairs at the Drowning
            // Wench when Sho is in Bulwark Hall). Without this the agent
            // sees "Baderon at 20m" and tries to walk straight there — but
            // the path doesn't exist without taking the Crow's Lift first,
            // so the move wedges or fails. Cheap optimization: skip the
            // navmesh IPC for entities on the player's own floor (|yDelta|
            // small), since they're obviously same-island.
            //
            // Hostile entities are NOT filtered — the danger reflex relies
            // on seeing them even when they're elevated/awkwardly placed.
            var isHostile = IsHostile(obj);
            if (!isHostile)
            {
                var yDelta = Math.Abs(obj.Position.Y - playerPos.Y);
                if (yDelta > SameFloorYDelta &&
                    !navmesh.IsReachable(obj.Position, ReachabilityHalfExtentXZ, ReachabilityHalfExtentY))
                    continue;
            }

            var entity = new NearbyEntity
            {
                Id = obj.EntityId.ToString(),
                Kind = kind,
                Name = obj.Name.TextValue,
                Level = obj is ICharacter ch ? ch.Level : 0,
                Hostile = isHostile,
                Distance = distance,
            };
            collected.Add(entity);

            if (isHostile && distance <= HostileAttackRange &&
                (nearestHostile is null || distance < nearestHostile.Distance))
            {
                nearestHostile = entity;
            }
        }

        collected.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        var capped = collected.Count > MaxNearbyEntities
            ? collected.GetRange(0, MaxNearbyEntities)
            : collected;

        // entity_nearby is ambient status — only emit when the SET changes
        // (membership + hostility), not on distance jitter. A character
        // standing among the same NPCs emits nothing; a new (or newly hostile)
        // entity is exactly the "significant change" worth surfacing.
        var signature = BuildEntitySignature(capped);
        if (signature != lastEntitySignature)
        {
            lastEntitySignature = signature;
            server.BroadcastEvent(new EntityNearbyEvent { Entities = capped.ToArray() });
        }

        // hostile_in_range reflex runs every scan, regardless of the emit gate.
        // Skip when already in combat (combat_started covers that case);
        // EmitDanger gates on solo_mode + cooldown.
        if (!inCombatCached && nearestHostile != null)
            EmitDanger("hostile_in_range", ThreatFrom(nearestHostile));
    }

    /// <summary>
    /// Stable, distance-independent signature of the nearby set (entity ids +
    /// hostility, sorted) for change detection. Distance jitter among the same
    /// entities doesn't alter it, so an idle character emits no entity_nearby.
    /// </summary>
    private static string BuildEntitySignature(IReadOnlyList<NearbyEntity> entities)
    {
        if (entities.Count == 0) return "";
        var parts = new List<string>(entities.Count);
        foreach (var e in entities)
            parts.Add(e.Hostile ? e.Id + "!" : e.Id);
        parts.Sort(StringComparer.Ordinal);
        return string.Join(";", parts);
    }

    private void TickHp()
    {
        if (!inCombatCached) return; // hp_changed is combat-only by spec

        var player = objectTable.LocalPlayer;
        if (player == null) return;

        var maxHp = player.MaxHp;
        if (maxHp == 0) return;
        var pct = (int)Math.Clamp(100L * player.CurrentHp / maxHp, 0L, 100L);

        // Low-HP reflex (solo only). Checked before — and independent of — the
        // hp_changed throttle, so a dangerous drop still alerts promptly even
        // if the last hp_changed was just suppressed. EmitDanger has its own
        // cooldown, so this won't spam.
        if (pct <= DangerLowHpPercent)
            EmitDanger("low_hp", FindNearestHostile());

        var now = DateTime.UtcNow;
        if ((now - lastHpEmit) < HpEmitCadence) return;

        // Suppress chatter: only emit if the percentage moved enough OR
        // we haven't sent anything yet this combat.
        if (lastHpPercentSent >= 0 && Math.Abs(pct - lastHpPercentSent) < HpEmitPercentDelta) return;

        server.BroadcastEvent(new HpChangedEvent
        {
            HpPercent = pct,
            InCombat = true,
        });
        lastHpEmit = now;
        lastHpPercentSent = pct;
    }

    /// <summary>
    /// Map a game ObjectKind to one of the protocol's entity kinds, or
    /// return null to drop. We deliberately filter the long tail —
    /// mounts, minions, ornaments, areas, cards — so the agent's
    /// perception doesn't fill with chocobo trails and player minions.
    /// </summary>
    private static string? MapObjectKind(IGameObject obj) => obj.ObjectKind switch
    {
        ObjectKind.Pc => "player",
        ObjectKind.BattleNpc => "monster",
        ObjectKind.EventNpc or ObjectKind.Retainer => "npc",
        ObjectKind.EventObj or ObjectKind.Treasure or ObjectKind.Aetheryte => "object",
        _ => null,
    };

    /// <summary>
    /// Hostility heuristic. v1: a character with the Hostile StatusFlag
    /// is hostile (the same flag the game uses for the red-bracket UI
    /// treatment); for non-characters it's always false. Players in PvP
    /// zones aren't flagged hostile here — solo_mode refuses PvP zones
    /// entirely (per the explicitly-excluded list in commands.md), so
    /// the distinction would be cosmetic at best.
    /// </summary>
    private static bool IsHostile(IGameObject obj)
    {
        if (obj is not ICharacter ch) return false;
        return (ch.StatusFlags & StatusFlags.Hostile) != 0;
    }

    // --- narrative: dialogue scene blocks & cutscene chunks ---

    /// <summary>
    /// Append a line of NPC narrative to the current block. The block's kind
    /// (dialogue vs cutscene) is decided when it begins and held until it
    /// flushes, so a cutscene that ends mid-buffer still ships as a cutscene.
    /// Contiguous lines from the same speaker are concatenated into one entry,
    /// matching the protocol's scene-block shape.
    /// </summary>
    private void AccumulateNarrative(string? speaker, string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        if (narrativeBuffer.Count == 0)
            narrativeIsCutscene = IsInCutscene();

        if (narrativeBuffer.Count > 0 && narrativeBuffer[^1].Speaker == speaker)
        {
            var prev = narrativeBuffer[^1];
            narrativeBuffer[^1] = prev with { Text = prev.Text + "\n" + text };
        }
        else
        {
            narrativeBuffer.Add(new DialogueLine { Speaker = speaker, Text = text });
        }

        // Cutscenes can be enormous; flush a chunk once the buffer reaches the
        // soft token budget and keep accumulating (More = true). Non-cutscene
        // dialogue isn't chunked — one Talk window = one scene block, flushed
        // when the addon closes (TickTalkAddon).
        if (narrativeIsCutscene && EstimateTokens(narrativeBuffer) >= CutsceneChunkTokenCap)
            FlushNarrative(more: true);
    }

    /// <summary>
    /// Framework-tick driver for cutscene narrative flushing. Non-cutscene
    /// dialogue is flushed by AddonTalk's lifecycle edge in <see cref="TickTalkAddon"/>
    /// instead — one Talk window's open→close lifetime is exactly one scene block.
    /// Here we only handle the cutscene-flag falling edge; the token cap inside
    /// <see cref="AccumulateNarrative"/> handles mid-cutscene chunking.
    /// </summary>
    private void TickNarrative()
    {
        var inCutscene = IsInCutscene();

        // Falling edge of the cutscene flag: ship whatever's buffered as the
        // final chunk rather than fragmenting a slowly-clicked-through cutscene
        // into a separate event per line (the Ryssfloh-monologue-in-4-pieces
        // bug). Mid-cutscene chunking already happens in AccumulateNarrative
        // once the token cap is hit.
        if (wasInCutscene && !inCutscene && narrativeIsCutscene && narrativeBuffer.Count > 0)
            FlushNarrative(more: false);
        wasInCutscene = inCutscene;
    }

    private void FlushNarrative(bool more, DialogueOption[]? options = null)
    {
        var lines = narrativeBuffer.ToArray();
        narrativeBuffer.Clear();

        if (narrativeIsCutscene)
        {
            // Cutscenes don't carry options today — drop them silently if a
            // caller passes any (degenerate; SelectString and cutscenes are
            // mutually exclusive in practice).
            if (lines.Length == 0) return;
            server.BroadcastEvent(new CutsceneEvent
            {
                Lines = lines,
                Chunk = cutsceneChunkIndex,
                More = more,
            });
            if (more)
                cutsceneChunkIndex++;
            else
                cutsceneChunkIndex = 0; // cutscene complete; reset for the next one
        }
        else
        {
            // Dialogue scene block. Options present ⇒ the scene paused at a
            // choice (SelectString visible); the agent wakes here and commits
            // via menu_select. Options absent ⇒ scene ended (Talk closed).
            // Empty-lines-AND-empty-options is a non-event; suppress it.
            if (lines.Length == 0 && (options == null || options.Length == 0)) return;
            server.BroadcastEvent(new DialogueEvent { Lines = lines, Options = options });
        }
    }

    private bool IsInCutscene() =>
        condition[ConditionFlag.OccupiedInCutSceneEvent]
        || condition[ConditionFlag.WatchingCutscene];

    /// <summary>
    /// Read the standalone Talk dialogue box (AddonTalk) and feed each new line
    /// into the narrative accumulator — the canonical source of non-cutscene
    /// dialogue (the chat-NPCDialogue path is gated to cutscenes; see
    /// <see cref="OnChatMessage"/>). Field accesses (AtkTextNode220 = speaker,
    /// AtkTextNode228 = body) per FFXIVClientStructs / TextToTalk's reader.
    ///
    /// Also: tracks the addon's visibility edge to flush the scene block on
    /// close (one Talk window = one <c>dialogue</c> event), and auto-advances
    /// the page once its text settles, so a multi-page conversation surfaces as
    /// ONE event at scene end rather than a wake per click — the turn-based-RPG
    /// shape in events.md. Auto-advance is gated on egi-driving + a connected
    /// agent + no choice menu open (Task 3+); otherwise the plugin only reads,
    /// it never clicks.
    /// </summary>
    private unsafe void TickTalkAddon()
    {
        if (IsInCutscene())
        {
            // Cutscenes route through chat-NPCDialogue, not the addon, and they
            // can mask AddonTalk visibility transiently — don't fire a stale
            // falling edge against the in-progress cutscene buffer.
            lastTalkText = "";
            wasTalkVisible = false;
            talkStableReads = 0;
            return;
        }

        var addonPtr = gameGui.GetAddonByName("Talk", 1);
        var talkVisible = false;

        if (addonPtr.Address != nint.Zero)
        {
            var addon = (AddonTalk*)addonPtr.Address;
            talkVisible = addon->AtkUnitBase.IsVisible;

            if (talkVisible)
            {
                var text = ReadTextNode(addon->AtkTextNode228);
                if (!string.IsNullOrEmpty(text))
                {
                    if (text != lastTalkText)
                    {
                        // New page (or first read of this scene). Capture once
                        // and reset the dwell counter — the page may still be
                        // typing, so we must NOT click on this tick.
                        lastTalkText = text;
                        talkStableReads = 1;
                        var speaker = ReadTextNode(addon->AtkTextNode220);
                        AccumulateNarrative(string.IsNullOrWhiteSpace(speaker) ? null : speaker, text);
                    }
                    else
                    {
                        // Same text as last tick. Once we've seen ≥N stable
                        // reads, the typewriter is done and we can advance.
                        // (Capping at the threshold avoids unbounded growth.)
                        if (talkStableReads < TalkStableReadsToAdvance) talkStableReads++;

                        if (talkStableReads >= TalkStableReadsToAdvance && ShouldAutoAdvance())
                        {
                            AdvanceTalk(addon);
                            lastTalkAdvanceAt = DateTime.UtcNow;
                            // Don't reset talkStableReads here — the next page's
                            // text-change will reset it. If the click was a
                            // no-op (race with disconnect / human takeover),
                            // the cooldown gate keeps us from spinning.
                        }
                    }
                }
            }
        }

        // Lifecycle edge: Talk went visible→gone. Flush the buffered scene block
        // (non-cutscene only — cutscene buffers are owned by TickNarrative's
        // cutscene-flag edge). One window's open-to-close = one DialogueEvent.
        //
        // BUT: when a choice/confirmation addon (SelectString, SelectYesno,
        // JournalAccept, JournalResult) opens on the SAME frame Talk closes —
        // which is the game's normal "Talk window replaced by a choice popup"
        // pattern — defer this flush. The choice's rising-edge tick that runs
        // immediately after will flush the buffer WITH the prompt text and
        // options together, so a "scene with intro then choice" surfaces as
        // ONE dialogue event rather than splitting into intro-then-empty-
        // options. Validated live 2026-05-31: Grehfarr "Welcome to Limsa...
        // Take the Crow's Lift? Yes/No" used to flush as two events; now one.
        if (wasTalkVisible && !talkVisible)
        {
            lastTalkText = "";
            talkStableReads = 0;
            if (narrativeBuffer.Count > 0 && !narrativeIsCutscene && !IsChoiceAddonVisible())
                FlushNarrative(more: false);
        }
        wasTalkVisible = talkVisible;
    }

    /// <summary>
    /// Should auto-advance fire this tick? Four gates: a connected agent (don't
    /// fast-forward a real player's dialogue with no inhabitant home); egi
    /// driving (the human reads at their own pace when piloting); no
    /// choice/confirm addon up (we wake the agent on those, never click past
    /// them); and the per-key throttle has elapsed.
    /// </summary>
    private bool ShouldAutoAdvance()
    {
        if (!server.HasActiveAgent) return false;
        if (!driver.EgiDriving) return false;
        if ((DateTime.UtcNow - lastTalkAdvanceAt) < TalkAdvanceCooldown) return false;
        if (IsChoiceAddonVisible()) return false;
        return true;
    }

    /// <summary>
    /// Is ANY choice/confirmation addon up? The auto-advance loop suspends
    /// itself for all of them so the agent decides the branch via
    /// <c>menu_select</c>, never auto-confirmed. Order doesn't matter for the
    /// gate — any visible one short-circuits. JournalAccept/JournalResult
    /// (quest accept/complete) producers land in Task 13; gating on them now
    /// keeps the auto-advance honest if a quest UI opens before then.
    /// </summary>
    private unsafe bool IsChoiceAddonVisible()
    {
        return IsAddonVisible("SelectString")
            || IsAddonVisible("SelectYesno")
            || IsAddonVisible("JournalAccept")
            || IsAddonVisible("JournalResult");
    }

    private unsafe bool IsAddonVisible(string name)
    {
        var p = gameGui.GetAddonByName(name, 1);
        if (p.Address == nint.Zero) return false;
        return ((AtkUnitBase*)p.Address)->IsVisible;
    }

    /// <summary>
    /// Fire a synthetic click on AddonTalk to advance to the next page. Matches
    /// ECommons' AddonMaster.Talk.Click() recipe verbatim: three sequential
    /// events (MouseDown → MouseClick → MouseUp) with eventParam=0, against an
    /// AtkEvent whose Listener is the addon itself, Target is AtkStage's event
    /// target, and State.StateFlags=132. The AtkEventData buffer is zeroed —
    /// AddonTalk's click handler doesn't read mouse coordinates from it, only
    /// the click trigger matters.
    /// </summary>
    private static unsafe void AdvanceTalk(AddonTalk* addon)
    {
        var evt = new AtkEvent
        {
            Listener = (AtkEventListener*)addon,
            Target = (AtkEventTarget*)&AtkStage.Instance()->AtkEventTarget,
            State = new AtkEventState { StateFlags = (AtkEventStateFlags)132 },
        };
        AtkEventData data = default;
        addon->AtkUnitBase.ReceiveEvent(AtkEventType.MouseDown, 0, &evt, &data);
        addon->AtkUnitBase.ReceiveEvent(AtkEventType.MouseClick, 0, &evt, &data);
        addon->AtkUnitBase.ReceiveEvent(AtkEventType.MouseUp, 0, &evt, &data);
    }

    // --- SelectString (choice menu) ------------------------------------------

    /// <summary>
    /// Detect AddonSelectString's rising edge (a choice menu just appeared) and
    /// flush the buffered dialogue with the options attached — one
    /// <c>dialogue</c> event with <c>options</c> populated, the agent's wake
    /// signal for "pick a branch." Auto-advance is already suspended while
    /// SelectString is visible (see <see cref="ShouldAutoAdvance"/>), so we
    /// will sit on this state until the agent commits via <c>menu_select</c>
    /// (Task 4) or the human takes the wheel.
    /// </summary>
    private unsafe void TickSelectString()
    {
        var addonPtr = gameGui.GetAddonByName("SelectString", 1);
        var visible = false;
        AddonSelectString* addon = null;
        if (addonPtr.Address != nint.Zero)
        {
            addon = (AddonSelectString*)addonPtr.Address;
            visible = addon->AtkUnitBase.IsVisible;
        }

        // Rising edge: a choice just appeared. Flush buffered Talk lines (if
        // any) WITH the SelectString's own header text + options — the agent
        // sees the conversation up to this point PLUS the question being
        // asked PLUS the choices to pick from. Without the header, an agent
        // sees naked button labels and can't tell what they're choosing
        // between. If the buffer is empty (e.g. a bare zone-exit menu), the
        // event still ships with just the header + options.
        if (visible && !wasSelectStringVisible)
        {
            var options = ReadSelectStringOptions(addon);
            var header = ReadSelectStringHeader(addon);
            if (options.Length > 0 && !narrativeIsCutscene)
            {
                if (!string.IsNullOrWhiteSpace(header))
                    AccumulateNarrative(speaker: null, text: header);
                FlushNarrative(more: false, options: options);
            }
        }
        wasSelectStringVisible = visible;
    }

    /// <summary>
    /// Read the SelectString's header text — the question above the option
    /// list (e.g. "What would you like to ask about?"). Lives on the addon's
    /// TextNodeId=2, per ECommons' AddonMaster.SelectString.Text. Returns ""
    /// if the node is absent or the text is empty.
    /// </summary>
    private static unsafe string ReadSelectStringHeader(AddonSelectString* addon)
    {
        if (addon == null) return "";
        var node = addon->AtkUnitBase.GetTextNodeById(2);
        return ReadTextNode(node);
    }

    /// <summary>
    /// Read the option list from AddonSelectString. Source: the addon's
    /// PopupMenu.EntryNames — null-terminated SeString-encoded byte buffers
    /// (one per entry). Per ECommons' AddonMaster.SelectString.Entry, the
    /// canonical decode is <c>MemoryHelper.ReadSeStringNullTerminated</c> +
    /// <c>.TextValue</c>, which drops the control payloads and yields the
    /// clean visible option label.
    /// </summary>
    private static unsafe DialogueOption[] ReadSelectStringOptions(AddonSelectString* addon)
    {
        if (addon == null) return Array.Empty<DialogueOption>();
        var count = (int)addon->PopupMenu.PopupMenu.EntryCount;
        if (count <= 0 || count > MaxSelectStringEntries) return Array.Empty<DialogueOption>();

        var result = new DialogueOption[count];
        for (var i = 0; i < count; i++)
        {
            var ptr = (nint)addon->PopupMenu.PopupMenu.EntryNames[i].Value;
            var text = ptr == nint.Zero
                ? ""
                : MemoryHelper.ReadSeStringNullTerminated(ptr).TextValue;
            result[i] = new DialogueOption { Index = i, Text = text };
        }
        return result;
    }

    // --- SelectYesno (confirmation dialog) -----------------------------------

    /// <summary>
    /// Detect AddonSelectYesno's rising edge — a Yes/No (or three-button)
    /// confirmation just appeared. Flush the buffered dialogue with the button
    /// labels as options. The agent wakes here and commits via
    /// <c>menu_select</c>; the plugin NEVER auto-confirms. Mirror of
    /// <see cref="TickSelectString"/>.
    /// </summary>
    private unsafe void TickSelectYesno()
    {
        var addonPtr = gameGui.GetAddonByName("SelectYesno", 1);
        var visible = false;
        AddonSelectYesno* addon = null;
        if (addonPtr.Address != nint.Zero)
        {
            addon = (AddonSelectYesno*)addonPtr.Address;
            visible = addon->AtkUnitBase.IsVisible;
        }

        if (visible && !wasSelectYesnoVisible)
        {
            var options = ReadSelectYesnoOptions(addon);
            var prompt = ReadSelectYesnoPrompt(addon);
            if (options.Length > 0 && !narrativeIsCutscene)
            {
                // Prepend the popup's own question to the buffer — without
                // this the agent sees naked "Yes/No" with no idea what they're
                // agreeing to. (The intro text in the Talk buffer alone isn't
                // enough; SelectYesno's question lives in AtkValues[0], not in
                // any prior Talk page.)
                if (!string.IsNullOrWhiteSpace(prompt))
                    AccumulateNarrative(speaker: null, text: prompt);
                FlushNarrative(more: false, options: options);
            }
        }
        wasSelectYesnoVisible = visible;
    }

    /// <summary>
    /// Read SelectYesno's prompt text — the question shown above the buttons.
    /// Lives in <c>AtkValues[0]</c> as a SeString-encoded byte buffer, per
    /// ECommons' AddonMaster.SelectYesno.SeStringNullTerminated. The prompt
    /// is what the agent NEEDS to answer the choice meaningfully; without it
    /// the dialogue event carries only button labels.
    /// </summary>
    private static unsafe string ReadSelectYesnoPrompt(AddonSelectYesno* addon)
    {
        if (addon == null) return "";
        var value = addon->AtkUnitBase.AtkValues[0];
        if (value.Type != AtkValueType.String && value.Type != AtkValueType.ManagedString)
            return "";
        if (!value.String.HasValue) return "";
        return MemoryHelper.ReadSeStringNullTerminated((nint)value.String.Value).TextValue;
    }

    /// <summary>
    /// Build the option list for a SelectYesno. The button labels live in
    /// <c>AtkValues[1..3]</c> as SeString-encoded byte pointers (per ECommons'
    /// AddonMaster.SelectYesno.ButtonsVisible); we read up to three. If a slot
    /// isn't a String, the run ends — that's how the addon signals "only N
    /// buttons present." Falls back to synthetic "Yes"/"No"/"Wait" labels if
    /// reads come back empty.
    /// </summary>
    private static unsafe DialogueOption[] ReadSelectYesnoOptions(AddonSelectYesno* addon)
    {
        if (addon == null) return Array.Empty<DialogueOption>();

        var result = new List<DialogueOption>(3);
        for (var i = 1; i <= 3; i++)
        {
            var value = addon->AtkUnitBase.AtkValues[i];
            if (value.Type != AtkValueType.String && value.Type != AtkValueType.ManagedString)
                break;
            var label = !value.String.HasValue
                ? ""
                : MemoryHelper.ReadSeStringNullTerminated((nint)value.String.Value).TextValue;
            if (string.IsNullOrWhiteSpace(label))
                label = FallbackYesnoLabel(i - 1);
            result.Add(new DialogueOption { Index = i - 1, Text = label });
        }

        // If AtkValues didn't yield anything (e.g. a future addon variant), at
        // least give the agent the standard two-button shape so the choice is
        // actionable rather than empty.
        if (result.Count == 0)
        {
            result.Add(new DialogueOption { Index = 0, Text = "Yes" });
            result.Add(new DialogueOption { Index = 1, Text = "No" });
        }
        return result.ToArray();
    }

    private static string FallbackYesnoLabel(int index) => index switch
    {
        0 => "Yes",
        1 => "No",
        2 => "Wait",
        _ => $"Option{index}",
    };

    // --- JournalAccept (quest offer window) ----------------------------------

    /// <summary>
    /// Detect AddonJournalAccept's rising edge — a quest offer just appeared —
    /// and flush a dialogue event with the offer body text + Accept/Decline
    /// options. The agent reads the offer and decides via <c>menu_select</c>;
    /// the executor for the button clicks already landed with Task 12. JournalAccept
    /// proper has no specialized FCS struct (it's a generic AtkUnitBase with
    /// buttons by id 44/45), so we read body text by walking the node tree —
    /// robust against the addon's text layout changing across game updates.
    /// </summary>
    private unsafe void TickJournalAccept()
    {
        var addonPtr = gameGui.GetAddonByName("JournalAccept", 1);
        var visible = false;
        AtkUnitBase* addon = null;
        if (addonPtr.Address != nint.Zero)
        {
            addon = (AtkUnitBase*)addonPtr.Address;
            visible = addon->IsVisible;
        }

        if (visible && !wasJournalAcceptVisible && !narrativeIsCutscene)
        {
            var body = ReadJournalBodyText(addon);
            if (!string.IsNullOrWhiteSpace(body))
                AccumulateNarrative(speaker: null, text: "[Quest Offer]\n" + body);
            FlushNarrative(more: false, options: new[]
            {
                new DialogueOption { Index = 0, Text = "Accept" },
                new DialogueOption { Index = 1, Text = "Decline" },
            });
        }
        wasJournalAcceptVisible = visible;
    }

    // --- JournalResult (quest completion window) -----------------------------

    /// <summary>
    /// Detect AddonJournalResult's rising edge — a quest completion popup just
    /// appeared. Same shape as JournalAccept: read body text via node walk,
    /// emit a dialogue event with Complete/Decline options. Reward picking
    /// (when a quest forces a reward choice — multiple items to choose between)
    /// surfaces in the body text via the node walk and is handled at the
    /// agent's reasoning layer for now; structured reward parsing is a future
    /// refinement.
    /// </summary>
    private unsafe void TickJournalResult()
    {
        var addonPtr = gameGui.GetAddonByName("JournalResult", 1);
        var visible = false;
        AtkUnitBase* addon = null;
        if (addonPtr.Address != nint.Zero)
        {
            addon = (AtkUnitBase*)addonPtr.Address;
            visible = addon->IsVisible;
        }

        if (visible && !wasJournalResultVisible && !narrativeIsCutscene)
        {
            var body = ReadJournalBodyText(addon);
            if (!string.IsNullOrWhiteSpace(body))
                AccumulateNarrative(speaker: null, text: "[Quest Complete]\n" + body);
            FlushNarrative(more: false, options: new[]
            {
                new DialogueOption { Index = 0, Text = "Complete" },
                new DialogueOption { Index = 1, Text = "Decline" },
            });
        }
        wasJournalResultVisible = visible;
    }

    /// <summary>
    /// Walk the addon's full node tree and collect every visible text node
    /// carrying substantive text (≥ <see cref="JournalBodyMinTextLength"/>
    /// chars). Filters out short labels (button text "Accept", count badges,
    /// "Lv. N", etc.) while keeping the prose body. Sorted by NodeId so
    /// adjacent UI elements stay in order in the output. Joined by blank
    /// lines so the agent can read the structure even if the exact layout
    /// shifts. Robust against FCS field renames or addon revisions —
    /// hard-coded TextNodeIds would silently break on game updates.
    /// </summary>
    private static unsafe string ReadJournalBodyText(AtkUnitBase* addon)
    {
        if (addon == null) return "";
        var nodes = addon->UldManager.NodeList;
        if (nodes == null) return "";
        var count = (int)addon->UldManager.NodeListCount;

        var pieces = new List<(uint id, string text)>(count);
        for (var i = 0; i < count; i++)
        {
            var node = nodes[i];
            if (node == null) continue;
            if (!node->IsVisible()) continue;
            if (node->Type != NodeType.Text) continue;
            var text = ReadTextNode((AtkTextNode*)node);
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (text.Length < JournalBodyMinTextLength) continue;
            pieces.Add((node->NodeId, text));
        }
        if (pieces.Count == 0) return "";
        pieces.Sort((a, b) => a.id.CompareTo(b.id));

        var sb = new System.Text.StringBuilder();
        foreach (var p in pieces)
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(p.text);
        }
        return sb.ToString();
    }

    // --- Quest tracking ------------------------------------------------------

    /// <summary>
    /// Throttled diff scan of QuestManager.NormalQuests. Emits quest_update
    /// events on:
    /// <list type="bullet">
    /// <item>accepted — a questId that wasn't in last snapshot appears</item>
    /// <item>progress — a known questId's sequence number ticks up</item>
    /// <item>completed — a known questId disappears from NormalQuests AND
    ///   QuestManager.IsQuestComplete returns true for it</item>
    /// <item>abandoned — disappears without being marked complete</item>
    /// </list>
    /// On new-inhabitant generation change, re-emits an "accepted" beat for
    /// every active quest so the freshly-woken agent has the world's quest
    /// state in their stream (mirrors the location/entity_nearby spawn-
    /// blindness fix).
    /// </summary>
    private unsafe void TickQuests()
    {
        var generation = server.ConnectionGeneration;
        var reintroduce = generation != lastQuestScanGeneration;

        var now = DateTime.UtcNow;
        if (!reintroduce && (now - lastQuestScanAt) < QuestScanCadence) return;
        lastQuestScanAt = now;

        var mgr = FFXIVClientStructs.FFXIV.Client.Game.QuestManager.Instance();
        if (mgr == null) return;

        // Build the current snapshot. NormalQuests is a fixed-size span (30
        // slots in modern game state); empty slots have QuestId == 0.
        var current = new Dictionary<ushort, byte>(16);
        var nameToId = new Dictionary<string, ushort>(16, StringComparer.Ordinal);
        foreach (ref readonly var work in mgr->NormalQuests)
        {
            if (work.QuestId == 0) continue;
            current[work.QuestId] = work.Sequence;
            nameToId[ResolveQuestName(work.QuestId)] = work.QuestId;
        }

        // Read the on-screen quest tracker and map its lines to quest ids by
        // matching against active quest names (which appear as headers in the
        // tracker). The tracker also drives a "progress" emit when its text
        // for a known quest changes — the agent gets the new objective
        // without having to query.
        var objectives = ParseToDoListByQuest(nameToId);

        if (reintroduce)
        {
            // New inhabitant: re-introduce every active quest as a fresh
            // "accepted" beat WITH its current objective text. Reset the diff
            // snapshot so we DON'T also fire spurious "abandoned" events from
            // the previous inhabitant's cache being wiped here.
            lastActiveQuests.Clear();
            lastObjectives.Clear();
            lastQuestScanGeneration = generation;
            foreach (var (questId, sequence) in current)
            {
                objectives.TryGetValue(questId, out var obj);
                EmitQuestUpdate(questId, sequence, "accepted", obj);
            }
            foreach (var (questId, sequence) in current)
                lastActiveQuests[questId] = sequence;
            foreach (var (questId, obj) in objectives)
                lastObjectives[questId] = obj;
            return;
        }

        // New + progress (by sequence OR by objective text change)
        foreach (var (questId, sequence) in current)
        {
            objectives.TryGetValue(questId, out var obj);
            if (!lastActiveQuests.TryGetValue(questId, out var lastSeq))
            {
                EmitQuestUpdate(questId, sequence, "accepted", obj);
            }
            else if (sequence != lastSeq)
            {
                EmitQuestUpdate(questId, sequence, "progress", obj);
            }
            else if (!string.IsNullOrEmpty(obj))
            {
                // Sequence unchanged but the tracker text for this quest may
                // have updated mid-step (e.g. an objective tick-mark or a
                // sub-task swap). Only fire when the text actually differs to
                // avoid spamming the same line.
                lastObjectives.TryGetValue(questId, out var lastObj);
                if (obj != lastObj)
                    EmitQuestUpdate(questId, sequence, "progress", obj);
            }
        }

        // Completed or abandoned
        foreach (var (questId, _) in lastActiveQuests)
        {
            if (current.ContainsKey(questId)) continue;
            var state = FFXIVClientStructs.FFXIV.Client.Game.QuestManager.IsQuestComplete(questId)
                ? "completed"
                : "abandoned";
            EmitQuestUpdate(questId, 0, state, null);
        }

        lastActiveQuests.Clear();
        foreach (var (k, v) in current) lastActiveQuests[k] = v;
        lastObjectives.Clear();
        foreach (var (k, v) in objectives) lastObjectives[k] = v;
    }

    private void EmitQuestUpdate(ushort questId, byte sequence, string state, string? objective)
    {
        var name = ResolveQuestName(questId);
        server.BroadcastEvent(new QuestUpdateEvent
        {
            QuestId = questId,
            QuestName = name,
            State = state,
            Objective = string.IsNullOrWhiteSpace(objective) ? null : objective,
        });
        log.Information(
            "egi: quest_update questId={Id} name=\"{Name}\" state={State} seq={Seq} obj=\"{Obj}\"",
            questId, name, state, sequence, objective ?? "");
    }

    /// <summary>
    /// Parse the <c>_ToDoList</c> tracker into per-quest objective text.
    /// Strategy: walk the addon's visible text lines (already sorted by
    /// NodeId). For each line, if it exactly matches an active quest name,
    /// treat it as a section header and start a new objective accumulator
    /// for that quest; otherwise it's an objective line under the most
    /// recent header. Lines before the first header are ignored (probably
    /// HUD chrome). Returns a map from questId to its concatenated objective
    /// text. Quiet on parse failure — better an empty objective than a
    /// crashed perception tick.
    /// </summary>
    private unsafe Dictionary<ushort, string> ParseToDoListByQuest(IReadOnlyDictionary<string, ushort> nameToId)
    {
        var result = new Dictionary<ushort, string>(nameToId.Count);
        var lines = ReadToDoListLines();
        if (lines.Count == 0) return result;

        ushort? currentId = null;
        var buf = new System.Text.StringBuilder();

        void Flush()
        {
            if (currentId is { } id && buf.Length > 0)
            {
                var text = buf.ToString().Trim();
                if (text.Length > 0) result[id] = text;
            }
            buf.Clear();
        }

        foreach (var line in lines)
        {
            if (nameToId.TryGetValue(line, out var nextId))
            {
                Flush();
                currentId = nextId;
            }
            else if (currentId is not null)
            {
                if (buf.Length > 0) buf.Append('\n');
                buf.Append(line);
            }
        }
        Flush();
        return result;
    }

    /// <summary>
    /// Lower-level read of the <c>_ToDoList</c> — returns each visible text
    /// node's content as a list of strings, in UI order (sorted by NodeId).
    /// Used by both <see cref="ReadToDoListText"/> (joined for the raw query
    /// response) and <see cref="ParseToDoListByQuest"/> (line-by-line for
    /// quest matching).
    ///
    /// Recursive descent: FFXIV HUD addons like <c>_ToDoList</c> nest text
    /// inside per-entry component subtrees (one ComponentNode per tracked
    /// quest, each with its own header + objective text nodes). A flat
    /// top-level NodeList walk misses everything because the only direct
    /// children are container components — first-pass live test on
    /// 2026-05-31 returned <c>tracker:""</c> for exactly that reason. The
    /// recursive walker descends into each ComponentNode's own UldManager
    /// so the text inside is captured too.
    /// </summary>
    private unsafe List<string> ReadToDoListLines()
    {
        var result = new List<string>();
        var addonPtr = gameGui.GetAddonByName("_ToDoList", 1);
        if (addonPtr.Address == nint.Zero) return result;
        var addon = (AtkUnitBase*)addonPtr.Address;
        if (!addon->IsVisible) return result;

        var pieces = new List<(uint id, string text)>(32);
        var nodes = addon->UldManager.NodeList;
        var count = (int)addon->UldManager.NodeListCount;
        for (var i = 0; i < count; i++)
            CollectVisibleTextNodes(nodes[i], pieces);

        pieces.Sort((a, b) => a.id.CompareTo(b.id));
        foreach (var p in pieces) result.Add(p.text);
        return result;
    }

    /// <summary>
    /// Recursively collect every visible AtkTextNode under <paramref name="node"/>,
    /// descending into ComponentNode children via their own UldManager (which
    /// is how FFXIV's HUD addons nest per-entry subtrees). Filters out empty
    /// or trivially-short text (≥3 chars). Robust against any addon's
    /// internal structure — works for flat addons (JournalAccept) AND nested
    /// ones (<c>_ToDoList</c>) without addon-specific tuning.
    /// </summary>
    private static unsafe void CollectVisibleTextNodes(AtkResNode* node, List<(uint id, string text)> pieces)
    {
        if (node == null) return;
        if (!node->IsVisible()) return;

        if (node->Type == NodeType.Text)
        {
            var text = ReadTextNode((AtkTextNode*)node);
            if (!string.IsNullOrWhiteSpace(text) && text.Length >= 3)
                pieces.Add((node->NodeId, text));
            return; // text nodes don't have meaningful children for our purposes
        }

        // ComponentNode types are >= 1000 in FCS' enum. Their actual children
        // (text, buttons, etc.) live in Component->UldManager.NodeList, NOT in
        // the parent addon's NodeList — that's the nesting that hid the
        // _ToDoList text on the first attempt.
        if ((int)node->Type >= 1000)
        {
            var componentNode = (AtkComponentNode*)node;
            var component = componentNode->Component;
            if (component != null)
            {
                var childNodes = component->UldManager.NodeList;
                var childCount = (int)component->UldManager.NodeListCount;
                for (var i = 0; i < childCount; i++)
                    CollectVisibleTextNodes(childNodes[i], pieces);
            }
        }
    }

    /// <summary>
    /// Resolve a questId to its display name via the Lumina Quest sheet.
    /// Falls back to "Quest#N" if the row is missing or the name is empty.
    /// </summary>
    private string ResolveQuestName(ushort questId)
    {
        var sheet = dataManager.GetExcelSheet<LSheets.Quest>();
        if (sheet == null) return $"Quest#{questId}";
        // Quest sheet uses RowId = (questId | 0x10000). Mask both ways so
        // either form resolves cleanly across game-internal-id conventions.
        if (sheet.TryGetRow((uint)questId | 0x10000u, out var row) ||
            sheet.TryGetRow(questId, out row))
        {
            var name = row.Name.ExtractText();
            return string.IsNullOrWhiteSpace(name) ? $"Quest#{questId}" : name;
        }
        return $"Quest#{questId}";
    }

    /// <summary>
    /// Snapshot of currently-accepted quests, for the <c>query what=quests</c>
    /// handler. Each entry is the live state: questId + resolved name +
    /// current sequence. Plus a <c>tracker</c> string carrying the raw text
    /// of the on-screen quest tracker (the right-side sidebar — the addon is
    /// <c>_ToDoList</c>). The tracker text is what a sighted player reads to
    /// know what to do next — "Speak with Baderon at the Drowning Wench" and
    /// so on. Returns empty list / empty tracker if the data isn't available.
    /// Safe to call from the framework thread; reads QuestManager + addon
    /// directly.
    /// </summary>
    public unsafe object QuerySnapshotActiveQuests()
    {
        var mgr = FFXIVClientStructs.FFXIV.Client.Game.QuestManager.Instance();
        var quests = new List<object>(16);
        if (mgr != null)
        {
            foreach (ref readonly var work in mgr->NormalQuests)
            {
                if (work.QuestId == 0) continue;
                quests.Add(new
                {
                    id = (uint)work.QuestId,
                    name = ResolveQuestName(work.QuestId),
                    sequence = (int)work.Sequence,
                });
            }
        }
        return new
        {
            quests,
            tracker = ReadToDoListText(),
        };
    }

    /// <summary>
    /// Read the on-screen quest tracker (<c>_ToDoList</c> addon) as plain
    /// text — what a sighted player reads in the HUD sidebar. Returns "" if
    /// the addon isn't visible (player hid the HUD element, or no quests are
    /// tracked). Delegates to <see cref="ReadToDoListLines"/> and joins with
    /// newlines for the raw query path.
    /// </summary>
    private unsafe string ReadToDoListText()
    {
        var lines = ReadToDoListLines();
        return lines.Count == 0 ? "" : string.Join('\n', lines);
    }

    /// <summary>SeString control payload: START (0x02) … END (0x03). Strip non-greedily.</summary>
    private static readonly Regex SeStringPayload = new((char)0x02 + ".*?" + (char)0x03, RegexOptions.Singleline | RegexOptions.Compiled);

    private static unsafe string ReadTextNode(AtkTextNode* node)
    {
        if (node == null) return "";
        var raw = node->NodeText.ToString();
        if (string.IsNullOrEmpty(raw)) return "";

        // Utf8String.ToString() leaks SeString control payloads (line breaks,
        // formatting) as raw 0x02…0x03 byte runs. The node text is already
        // rendered (names substituted in), so stripping the payloads and
        // normalizing whitespace yields the clean visible text.
        raw = SeStringPayload.Replace(raw, " ");
        raw = raw.Replace("\r", " ").Replace("\n", " ");
        return Regex.Replace(raw, " +", " ").Trim();
    }

    /// <summary>Rough token estimate (chars/4) for the cutscene chunk budget.</summary>
    private static int EstimateTokens(List<DialogueLine> lines)
    {
        var chars = 0;
        foreach (var line in lines)
            chars += (line.Speaker?.Length ?? 0) + line.Text.Length + 2;
        return chars / 4;
    }

    // --- danger reflex ---

    /// <summary>
    /// Emit a <c>danger</c> event, gated on a cooldown and on egi being both
    /// alone AND actually driving (solo mode + egi driver). Coop is a no-op (the
    /// human is driving any combat intentionally); a human at the wheel
    /// (driver = "human", even within a solo session) is likewise a no-op, since
    /// the "stuck and alone" assumption the reflex exists for is false. Response
    /// is always "alert" today — there's no auto-retreat yet, so the plugin can
    /// only warn; it becomes "fleeing" once vnavmesh lets it flee the body.
    /// </summary>
    private void EmitDanger(string reason, Threat? threat)
    {
        if (mode.Current != "solo" || !driver.EgiDriving) return;

        var now = DateTime.UtcNow;
        if ((now - lastDangerEmit) < DangerCooldown) return;
        lastDangerEmit = now;

        server.BroadcastEvent(new DangerEvent
        {
            Reason = reason,
            Threat = threat,
            Response = "alert",
        });
        log.Information("egi: danger ({Reason}) — response=alert", reason);
    }

    /// <summary>
    /// Scan for the nearest hostile to attach to a danger event. Used by the
    /// combat-start and low-HP triggers, which fire outside the entity_nearby
    /// tick; these are rare/throttled enough that a fresh scan is cheap.
    /// </summary>
    private Threat? FindNearestHostile()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) return null;

        var pos = player.Position;
        NearbyEntity? nearest = null;
        for (var i = 0; i < objectTable.Length; i++)
        {
            var obj = objectTable[i];
            if (obj == null || obj.EntityId == player.EntityId) continue;
            if (!IsHostile(obj)) continue;

            var distance = Vector3.Distance(pos, obj.Position);
            if (nearest is not null && distance >= nearest.Distance) continue;

            nearest = new NearbyEntity
            {
                Id = obj.EntityId.ToString(),
                Kind = MapObjectKind(obj) ?? "monster",
                Name = obj.Name.TextValue,
                Level = obj is ICharacter ch ? ch.Level : 0,
                Hostile = true,
                Distance = distance,
            };
        }

        return nearest is null ? null : ThreatFrom(nearest);
    }

    private static Threat ThreatFrom(NearbyEntity entity) => new()
    {
        Name = entity.Name,
        Kind = entity.Kind,
        Distance = entity.Distance,
        Hostile = entity.Hostile,
    };
}
