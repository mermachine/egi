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

    /// <summary>A quiet gap this long ends a dialogue scene / cutscene and flushes it.</summary>
    private static readonly TimeSpan NarrativeFlushDelay = TimeSpan.FromSeconds(1.5);

    private readonly List<DialogueLine> narrativeBuffer = new(16);
    private bool narrativeIsCutscene;
    private int cutsceneChunkIndex;
    private DateTime lastNarrativeLineAt = DateTime.MinValue;
    private bool wasInCutscene;

    /// <summary>Last Talk-addon line read, so each distinct line is fed once.</summary>
    private string lastTalkText = "";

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
        CommandDispatcher dispatcher)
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
        // the NPCDialogue kinds. Route it into the narrative accumulator rather
        // than the chat channel: it becomes a `dialogue` scene block, or a
        // `cutscene` chunk if a cutscene is playing. Hooking the Talk addon
        // directly would be more precise and would also capture player-choice
        // options, but needs FFXIVClientStructs; this chat-sourced path is the
        // dependency-light v1. See Wire.DialogueEvent.
        if (message.LogKind is XivChatType.NPCDialogue or XivChatType.NPCDialogueAnnouncements)
        {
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

            var entity = new NearbyEntity
            {
                Id = obj.EntityId.ToString(),
                Kind = kind,
                Name = obj.Name.TextValue,
                Level = obj is ICharacter ch ? ch.Level : 0,
                Hostile = IsHostile(obj),
                Distance = distance,
            };
            collected.Add(entity);

            if (entity.Hostile && distance <= HostileAttackRange &&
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

        lastNarrativeLineAt = DateTime.UtcNow;

        // Cutscenes can be enormous; flush a chunk once the buffer reaches the
        // soft token budget and keep accumulating (More = true).
        if (narrativeIsCutscene && EstimateTokens(narrativeBuffer) >= CutsceneChunkTokenCap)
            FlushNarrative(more: true);
    }

    /// <summary>
    /// Framework-tick driver for the narrative buffer: flushes on the falling
    /// edge of the cutscene flag (scene ended) or after a quiet gap (debounce).
    /// </summary>
    private void TickNarrative()
    {
        var inCutscene = IsInCutscene();

        // Falling edge of the cutscene flag: ship whatever's buffered now as
        // the final chunk rather than waiting on the debounce.
        if (wasInCutscene && !inCutscene && narrativeIsCutscene && narrativeBuffer.Count > 0)
            FlushNarrative(more: false);
        wasInCutscene = inCutscene;

        if (narrativeBuffer.Count == 0) return;

        // Cutscenes are flushed by the falling edge above (or the token cap in
        // AccumulateNarrative) — never by the debounce. That keeps a slowly
        // clicked-through cutscene as ONE block instead of fragmenting into a
        // separate event per line (the Ryssfloh-monologue-in-4-pieces bug).
        if (narrativeIsCutscene) return;

        if ((DateTime.UtcNow - lastNarrativeLineAt) < NarrativeFlushDelay) return;

        // A quiet gap ends a (non-cutscene) dialogue scene.
        FlushNarrative(more: false);
    }

    private void FlushNarrative(bool more)
    {
        if (narrativeBuffer.Count == 0) return;

        var lines = narrativeBuffer.ToArray();
        narrativeBuffer.Clear();

        if (narrativeIsCutscene)
        {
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
            // Dialogue scene block. Options stay null on the chat-sourced path
            // (see Wire.DialogueEvent); Scene-name resolution is a later refinement.
            server.BroadcastEvent(new DialogueEvent { Lines = lines });
        }
    }

    private bool IsInCutscene() =>
        condition[ConditionFlag.OccupiedInCutSceneEvent]
        || condition[ConditionFlag.WatchingCutscene];

    /// <summary>
    /// Read the standalone Talk dialogue box (AddonTalk) and feed each new line
    /// into the narrative accumulator. This is the addon-direct path: a
    /// single-NPC Talk window does NOT reliably hit the NPCDialogue chat channel
    /// (the one OnChatMessage reads), so without this an agent-opened
    /// conversation is invisible. Cutscenes DO go through that channel, so we
    /// skip the addon during them to avoid double-emitting. Field accesses
    /// (AtkTextNode220 = speaker, AtkTextNode228 = body) per FFXIVClientStructs /
    /// TextToTalk's reader.
    /// </summary>
    private unsafe void TickTalkAddon()
    {
        if (IsInCutscene()) return;

        var addonPtr = gameGui.GetAddonByName("Talk", 1);
        if (addonPtr.Address == nint.Zero) { lastTalkText = ""; return; }

        var addon = (AddonTalk*)addonPtr.Address;
        if (!addon->AtkUnitBase.IsVisible) { lastTalkText = ""; return; }

        var text = ReadTextNode(addon->AtkTextNode228);
        if (string.IsNullOrEmpty(text)) return;
        if (text == lastTalkText) return; // same line still on screen — feed once
        lastTalkText = text;

        var speaker = ReadTextNode(addon->AtkTextNode220);
        AccumulateNarrative(string.IsNullOrWhiteSpace(speaker) ? null : speaker, text);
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
