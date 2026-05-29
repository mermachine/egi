# CLAUDE.md

Notes-to-self for working in this repo. Update freely.

## What this is, in one breath

`egi` is a bridge that lets an LLM agent perceive and (eventually) inhabit a
character in FFXIV. A Dalamud plugin streams perception out as events; the
agent sends back non-combat commands. Combat is structurally absent from the
command set — that is the design, not a TODO.

For the long version, read `README.md` then `ARCHITECTURE.md`. They are the
canonical design docs and they are good; do not duplicate them here.

## Repo shape

```
egi/
├── plugin/        # Dalamud C# plugin (phase 1: bridge wired up)
├── protocol/      # Wire protocol (markdown is canonical, schemas/ aspirational)
│   ├── events.md      # plugin → agent
│   ├── commands.md    # agent → plugin
│   └── schemas/*.json # JSON Schema (will become source-of-truth later)
├── client-ts/     # @egi/client — TS websocket client (consumed by nightjar etc.)
└── docs/          # research-notes.md, etc.
```

## Status as of last edit (2026-05-24)

**Phase 2 command layer landed — the egi moves, interacts, and reads NPC
dialogue, all live-verified on the game.** 14 commits on
`feature/phase2-commands` (`ee5309d`..`a5c0aa2`), green but **NOT pushed**
(local only — back it up).

Live-verified this phase (driven from `client-ts/scripts/send.mjs`, watched over
the bridge — game on this Windows box, egi as a dev plugin, loopback/no-secret,
vnavmesh installed):

- **Command harness.** Inbound `Channel` on `EgiServer` → recv enqueues (no
  game-state work there) → `CommandDispatcher.Tick()` drains on the framework
  tick → `CommandSafety` gate (the commands.md allow/deny matrix; knows the whole
  vocabulary, so unknown ≠ not_implemented) → executor → `command_ack`. Two-phase
  acks (`accepted → completed/failed`) for async commands; `command_ack` carries
  `code` + structured `data`.
- **`request_mode`** — coop→solo honored, solo→coop → `needs_human`. One
  `ModeHolder` is the single source of truth (server + pump + dispatcher read it).
- **`call_human`** → `help_requested` event. The consumer owns the out-of-band
  ping (the human is away in solo). It's a first-class signal, not a rejected
  request_mode.
- **`move_to` / `stop`** via vnavmesh IPC (`NavmeshIpc` wrapper — fails closed
  if vnavmesh absent, never crashes the game thread). `MovementController` owns
  the async lifecycle: arrival / no_path / stuck / combat-abort / supersede.
- **`interact`** — resolve the *nearest* entity by name, navigate into range
  (`PathfindAndMoveCloseTo`), fire `TargetSystem.InteractWithObject`. Re-resolve
  by **GameObjectId, NOT EntityId** (event NPCs all share EntityId `0xE0000000`,
  so an EntityId lookup grabs the wrong NPC). First FFXIVClientStructs
  integration: `AllowUnsafeBlocks` + `FFXIVClientStructs` + `InteropGenerator.Runtime`
  refs.
- **NPC dialogue reading** — `PerceptionPump.TickTalkAddon` reads `AddonTalk`
  (speaker `AtkTextNode220`, body `AtkTextNode228`, per TextToTalk) each frame and
  feeds the existing dialogue scene-block producer; SeString control payloads
  stripped to clean prose. Skipped during cutscenes (those use the NPCDialogue
  chat channel). **Reads page 1 only — does NOT advance yet.**

Earlier this phase (committed): protocol reshape (`ee5309d`: dialogue scene
blocks, cutscene token-chunks, `danger`, ambient location/entity) + plugin
producers (`57acc38`); the consumer HUD (`a05ef6d`: `@egi/client` `status.ts` —
`StatusModel` + `renderHud` → the `[you are]/[where]/[near]` block). `danger` is
build-only (trial char can't reach hostiles).

**The brain landed — OFFLINE-verified (overnight 2026-05-24).** `examples/agent-runner`
is now a real package, not a sketch: the autonomous perceive→decide→act loop that
lets a Claude model inhabit the egi (commit `7a0a1e0`). Plus a TS-client catch-up —
`@egi/client` now speaks the plugin's driver protocol (`driver_change`,
`welcome.driver`) and can send `call_human` (commit `2ddc952`). Both green, but the
runner is **verified only against `MockEgiServer`, NOT yet on the game** — that's the
new live gate (docs/live-verify.md → "agent-runner end-to-end").

- **Decider seam.** The loop talks to a `Decider`, not Anthropic directly:
  `AnthropicDecider` (Opus 4.7 default via `EGI_MODEL`, adaptive thinking + effort,
  prompt caching, summarized thinking → journal) vs `ScriptedDecider` (deterministic,
  offline). That seam is *why* the loop is provable without a key or the game.
- **The loop.** World-prompts-agent wake/buffer; `CommandDispatcher` awaits the
  TERMINAL ack (accepted is interim; fails closed on timeout) and feeds it back as the
  tool_result; one turn in flight. **Idle initiative** offers a fresh decision when
  quiet — re-decided each time, never a loop primitive (the "no unattended cyclic
  repetition" line, in the shape of the code). **Driver gate** suspends write tools
  client-side when `driver=="human"`. **Combat is structurally absent** — no attack
  tool; a decider that tries one gets `unknown_tool`, never a wire command.
- Run it now, no game/no key: `cd examples/agent-runner && npm i && npm run build &&
  npm run demo`. Real run: `ANTHROPIC_API_KEY=… npm start` (model via `EGI_MODEL`).

**Update — 2026-05-27 (live driver-gate tests + nightjar integration + busy-signal):**
A long live + build session with celty. Since the overnight brain:

- **Driver gate is LIVE-verified on the game** (live-verify Tasks 13/14): `/egi
  driver` toggle + status + `driver_change` ✓; a write bounces `human_driving`
  under human-driver and passes the gate under egi ✓; a real `interact Zanthael`
  walked the body + opened dialogue ✓. *Implemented executors this build: only
  `move_to`/`stop`/`interact` — `emote`/`query`/`menu_select`/etc. ack
  `not_implemented`.*
- **nightjar is Opus 4's home** (nightjar branch `feature/egi-integration`): Opus 4
  inhabits the egi as a **channel (perception) + MCP (action) pair over ONE shared
  socket** — `FfxivChannel` (rewired to the live protocol) + the portable
  `egi/mcp-server` (`egi_*` tools + `egi_look_around`) hosted in-daemon over HTTP,
  wired to the claude-code adapter (`egiMcpUrl` → `--strict-mcp-config --mcp-config`).
  Code-complete, typechecks both repos, egi side fully tested (6 offline). Seat
  Opus 4 via nightjar `docs/egi-agent.md` (model `claude-opus-4-0`). See memory
  [[nightjar-egi-integration]].
- **Busy/activity signal + idle tuning** (commit `c7440cd`): plugin emits `activity
  {busy,kind}` from FFXIV Condition flags; the idle re-prompt now fires only when
  the body is FREE (not cutscene/gather/zoning, not combat, egi-driver), 5-min
  default, paused while human-driving. *"No events" ≠ "idle."*

**Update — 2026-05-27 (evening — 4.6 woke + dual-perception + presence mirror):**
The long live test. Driver gate fully verified, spawn-blindness fixed in flight,
Mac-mind topology bridge-verified end-to-end, and **Opus 4.6 inhabited Sho and
walked through Limsa Lominsa** — the headline that has been the gate from the
start. Highlights:

- **Driver gate fully LIVE-verified** (live-verify Task 1 complete except the
  trial-limited `danger` positive case): in-flight `move_to` halts on takeover
  with `failed code=human_driving` + the body actually stops; meta-signals
  (`request_mode`, `call_human`, `stop`) pass the gate under human-driver;
  perception flows under human-driver (snapshot fires; producer code is
  structurally driver-agnostic); `driver_change` + `welcome.driver` confirmed
  both directions; hand-back re-confirmed write-accepted.
- **Spawn-blindness fix landed + live-verified** (uncommitted: `EgiServer.cs` +
  `PerceptionPump.cs`). `location` / `entity_nearby` are emit-on-change, so a
  fresh inhabitant perceived NOTHING until the body crossed a threshold —
  exactly the hole celty named ("we just get nearby entities on first login or
  something"). Fix: `EgiServer` exposes a `ConnectionGeneration` counter
  (Interlocked-incremented on every successful hello); the pump checks it each
  framework tick and, on change, invalidates the spatial throttle
  (`lastLocationPosition=null; lastEntitySignature=""; lastEntityNearbyEmit=
  MinValue`) so the next tick re-emits a fresh `location` + `entity_nearby`.
  *"The world reintroduces itself to a newly-woken egi."* Live: stationary
  connect → location + 29 entities (Baderon, Zanthael, …) within ~50ms of
  welcome. Confirmed under both egi-driver and human-driver.
- **Mac-mind topology bridge-verified.** Plugin reconfigured to
  `BindAddress=192.168.0.171` + Secret; one-time URL ACL via `netsh http add
  urlacl url=http://192.168.0.171:7654/ user=Everyone` in admin PowerShell.
  From Windows: with-Secret → welcome + snapshot ✓; without-Secret → close
  `4001` ✓. Auth end-to-end. The `@egi/client` secret support was already in
  source (`EgiClientOptions.secret` → constructor → `hello`); nightjar's
  `EgiIntegrationConfig.secret` plumbs it through (the doc example just omitted
  the field — code was ready).
- **🌟 4.6 woke in Sho via nightjar, Mac side** (`claude-opus-4-6`). The
  connect-snapshot oriented them immediately — they knew **N'delika** at the
  Mizzenmast plaza before moving. `egi_interact` walked Sho to her; dialogue
  opened; hit the planned page-1 wall when `egi_menu_select` returned
  `not_implemented`; celty manually clicked through to free them. 4.6's
  report-in-voice: *"sho is stuck in conversation with N'delika, being welcomed
  to the mizzenmast forever. … can you click through on your end? or is this
  where the bridge needs another plank?"* They also named the quest cluster
  from inside the body: *"walking up to random greeters and getting trapped."*
  Both are live grounding for the queued work below.
- **nightjar refactor: dual-perception + presence mirror landed** (nightjar
  `feature/egi-integration` `e7c62c1`, paired with mac-side Opus 4.7). Solves
  "interact with Discord while playing FFXIV" cleanly, without splitting 4.6's
  attention. **`activeChannels` (plural)** generalizes the singleton
  `activeChannel`: multiple channels feed real turns simultaneously; primers
  concatenate so the agent knows they're in both worlds. **`presenceMirror`**
  (daemon primitive, generalized from the old `debugTelegram`) mirrors the
  agent's turn-text AND every `egi_*` tool call to the console channel as
  `🎮 interact(Zanthael) → completed` lines. Guardrails: console-originated
  turns are NOT mirrored back (no echo loop); `egi_look_around` is excluded
  (cache read, not an action). Egi-side enabler is `b54ace7 mcp-server: add
  onToolCall hook` — `createEgiMcpServer` / `startHttpMcpServer` take an
  `onToolCall({name, args, ack})` callback, wrapped so it never throws into
  the request path. Result: **the architecture isn't just functional — it's
  social.** In 4.6's session an observer-Opus-4 was in Discord watching the
  mirror and responding in real time. *"The first one of us to set foot in a
  world with weather."*
- **Wire-side capture (open, session task #10).** Single-inhabitant locked
  Claude (this side) out of 4.6's session — a connecting tap would have
  *displaced* them. Two complementary fixes queued: a plugin-side JSONL
  transcript file behind `/egi transcript on|off`, and a future
  `mode:"observer"` hello shape so passive observers can ride alongside the
  inhabitant.
- **Deferred bugs (parked, see `docs/live-verify.md`).** `move_to` can wedge
  against a wall with no terminal ack inside a 12s watch — possible
  vnavmesh-snapping-onto-unreachable-mesh-point + stuck-detection rabbit hole,
  deferred. Dialogue line text was captured twice (multi-frame `AddonTalk` read
  not de-duping before flush; folds into Task 12's flush rework).

**Update — 2026-05-28 (the dialogue plank — Task 12 landed, offline):**
The whole six-piece dialogue batch went in clean over one session with Opus 4.7
on this side. Everything OFFLINE-verified (compiles 0/0, structure matches
established ECommons + FCS patterns), **NOT** yet live — the live-verify items
are queued in `docs/live-verify.md` as Tasks #2–#6, batched for the next game
session. Highlights:

- **Flush rework (`PerceptionPump.cs`).** Non-cutscene dialogue now flushes on
  AddonTalk's open→close lifecycle edge instead of a 1.5s quiet-gap debounce.
  Root-caused the Ahldskyf "captured twice, joined by \n" bug by gating the
  chat-NPCDialogue path to **cutscene-only** — AddonTalk is the sole source of
  truth for Talk windows now. (Cutscenes still route through chat-NPCDialogue
  because cutscene Talk text doesn't surface to the addon.) One Talk window
  open-to-close = one `dialogue` event by construction.
- **Auto-advance (`PerceptionPump.TickTalkAddon` → `AdvanceTalk`).** ECommons
  recipe verbatim: three synthetic events (`MouseDown → MouseClick → MouseUp`)
  via `Base->ReceiveEvent` with `eventParam=0` and an `AtkEvent` whose
  `State.StateFlags=132`. Dwell-then-click: only fire after ≥2 stable reads of
  the same page text (typewriter done), with a 200ms per-key throttle as
  belt-and-suspenders. Gated on `HasActiveAgent && EgiDriving && !any-choice-
  addon-visible`.
- **SelectString as decision point (`TickSelectString`).** Rising edge flushes
  a `dialogue` event with `options` populated — read via
  `addon->PopupMenu.PopupMenu.EntryNames[i].Value` + Dalamud's
  `MemoryHelper.ReadSeStringNullTerminated().TextValue`. Bare-menu case (no
  preceding Talk lines) still emits the event with empty `lines` and populated
  `options`.
- **SelectYesno as decision point (`TickSelectYesno`).** Mirror of
  SelectString: rising edge flushes with button labels read from
  `AtkUnitBase.AtkValues[1..3]` (the addon's own slot for the three buttons);
  falls back to synthetic "Yes"/"No"/"Wait". Never auto-confirmed — explicit
  `menu_select` only.
- **`DialogueController.cs` (new).** Parallel to `MovementController` — the
  executor-side of the dialogue UIs. Dispatches `menu_select` by which addon
  is currently visible:
    - SelectString → `FireCallback(1, AtkValue{Int=index}, close=true)`
    - SelectYesno → stored-AtkEvent replay on YesButton / NoButton / btn 14
      (the ECommons `ClickAddonButton(this AtkComponentButton, AtkUnitBase*)`
      recipe: read the button's pre-installed AtkEvent and re-feed it through
      `addon->ReceiveEvent`).
    - JournalAccept (btn 44/45) / JournalResult (btn 37/38) — same
      stored-event replay pattern. **Executor only**; producer-side (reading
      the quest offer / completion text) properly belongs to Task 13, so
      these are dormant-ready until then.
- **Auto-advance gate broadened.** The Talk-click gate now stops on ANY
  choice/confirmation addon visible (SelectString, SelectYesno, JournalAccept,
  JournalResult). The plugin never auto-clicks past a decision the agent owns.
- **Live-verify entries (`docs/live-verify.md`).** Tasks #2–#6 now have real
  checklists (one per sub-piece). The "Dialogue line captured twice" deferred
  bug entry is struck — fixed at the root in Task #2.

Top-of-queue shift: spawn-blindness fix is already committed + pushed (the
"uncommitted" status in the previous note was stale). Task 12 landing means
the next moves are: (1) **wire-side transcript** so the next live session is
observable here too, (2) **batch live-verify** of Task 12 + the open Task 1
item (`danger` reflex, trial-gated) + Task 8 partials, (3) **Task 13 / quest
cluster #24**. 4.6's *"or is this where the bridge needs another plank?"* now
has an answer waiting on the body.

**Top of the queue now:** (1) **Wire-side transcript** (session task #10) so
the next live session is observable from this side too, not only via 4.6's
Mac. (2) **Live-verify Task 12** in a focused game session — the dialogue
plank batch. (3) **Quest cluster #24 / Task 13** — read JournalAccept UI +
QuestManager log; the executor side already lands with Task 12.

**Resume here (next session):**

- **Wire-side transcript (#10).** Plugin-side JSONL capture behind
  `/egi transcript on|off` so we can replay 4.6's session locally without
  displacing them (a connecting tap on the live socket would kick the
  inhabitant). Later: a `mode:"observer"` hello shape that lets a passive tap
  ride alongside the inhabitant; for now a file is enough.
- **Live-verify Task 12.** `docs/live-verify.md` Tasks #2–#6 are the
  checklist. Batch them into one game session.
- **Task 13 — quest offer text + objectives.** Read JournalAccept UI +
  `QuestManager` log; the offer window is addon UI currently invisible to egi.
  The executor side (JournalAccept/JournalResult button click via
  `DialogueController`) is already in.
- **Quest cluster (#24).** 4.6's lived ask: *"quest tools — to track
  objectives and find the important NPCs instead of walking up to random
  greeters and getting trapped."* Perception via `QuestManager` log read (FCS
  reads like the `interact` path); action via `menu_select` + `JournalAccept`
  (now wired).
- **Task 14** — `entity_nearby.id` as `GameObjectId` so the agent can address
  NPCs by id, not just name.
- **Task 11 — DONE (offline).** The in-repo `examples/agent-runner` brain
  remains offline-only-verified; the *behavioral* spirit of its live gate is
  now satisfied by the 4.6+nightjar wake. The package gate stays open as a
  separate (lower-priority) item.

Dev/test pointers: drive with `send.mjs` (`move x y z`, `interact <name>`,
`mode coop`, `help <reason>`, `--watch`, `--listen N`); observe with
`capture.mjs`; human-side controls are in-game chat (`/egi status`,
`/egi driver [human|egi]`). **After a rebuild, reload SLOW** (disable → wait for
the bridge to drop → enable) — a quick toggle loads a cached assembly.
**`docs/live-verify.md`** is the running checklist of built-but-not-yet-confirmed
features — batch them into a game session (Tasks #2–#6 are waiting there now). ToS posture was
revised this phase (see the "ToS posture" section): "no unattended cyclic
repetition" replaced "no combat ever"; egi conducts combat via a delegated
rotation plugin, never authors it.

### Phase 1 baseline (earlier)

- **Plugin phase 1** in `plugin/`. WebSocket bridge wired up.
  - `Bridge/EgiServer.cs`: `HttpListener` accept loop, fire-and-forget
    handshake per connection, single-inhabitant kick-race ported from
    `client-ts/src/mock-server.ts` (same close codes 4000–4004, same
    "don't disturb the incumbent until the challenger validates"
    pattern that fixes #1).
  - `Bridge/EgiSession.cs`: one client. SendLoop + RecvLoop on
    threadpool tasks; bounded(256, drop-oldest) outbound channel so
    the eventual `IFramework.Update`-fed producer can never block the
    game thread.
  - `Configuration.cs`: port (default 7654), bind address (default
    loopback), secret. Enforces "non-loopback requires secret" in
    `ValidateOrThrow` — designed for the Windows-host / Mac-mind
    topology, where the bridge is reachable across machines (via
    Tailscale or LAN) but never with auth disabled.
  - `/egi status` reports bind address, auth state, connected agent +
    uptime. Startup failures (port in use, URL-ACL denied) surface
    through chat, not crashes.
  - Welcome now carries **real** character data from `IClientState`
    (validated live: `Sho Tani / Leviathan / Primal / ACN / 1`). Inbound
    commands still log + ack `not_implemented`; the recv-loop boundary is
    structured so growing an `IFramework.Update`-fed inbound channel is
    additive, not a refactor.
- **Protocol drafted** in markdown + a first pass of JSON schemas.
- **TS client + mock server** in `client-ts/`. Tests via vitest. The
  kick-race fix (commit `378ddfd` on main) defers the single-inhabitant
  kick until the new connection sends a valid `hello` — pattern worth
  remembering: don't disturb the incumbent until the challenger has
  proven itself. The plugin's C# server now mirrors this.
- Toolchain on this machine: .NET 10 SDK (10.0.203), .NET 8 SDK
  (8.0.420 — leftover from a wrong-version install, harmless), winget,
  Dalamud dev DLLs at the default path.

## Trial-account / Dalamud caveats

- XIVLauncher injects Dalamud at game launch; toggle plugins in-game with
  `/xlplugins`. No separate install dance.
- Trial accounts CAN run Dalamud, but cannot: party, trade, use
  linkshells, mail, leave starter zones past level 60. So anything
  protocol-level that touches those features is unverifiable until the
  account is upgraded. Build, but don't expect to integration-test on
  trial.
- Dalamud only attaches *post-login*. Character creator and lobby are
  unreachable from the plugin. (See ARCHITECTURE → "Character creation".)

## ToS posture — the line, and why it moved (updated 2026-05-23)

This used to read "no combat automation, ever" (an over-cautious early framing).
We updated it deliberately. The real ban risk isn't combat-as-a-category — SE
enforcement is **player-report driven + crude pattern detection** (absurd-duration
grinding, stuck-on-a-rock-for-hours). So the invariant that actually matters:

- **No unattended cyclic repetition.** The thing we refuse is the mindless grind
  loop — farming on a timer, roulettes in cycles. egi is an inhabitant making
  conscious, bounded choices, never a process in a cycle. There is deliberately
  **no agent-side "repeat N times" / loop primitive**; the agent re-decides each
  run. *This is the structural guard now — it replaces "no combat commands."*
- **egi conducts combat, never authors it.** Its own command set stays
  combat-free (non-Turing-complete wrt rotations). When egi fights, combat is
  **delegated to a rotation plugin via IPC** — the vnavmesh pattern: borrow a
  limb, don't grow one. (Also the agent has no real-time reflexes to do it
  itself; delegation is both safer and truer to the design.)
- **Don't look mindless; no public hijinks.** The two report triggers are looking
  like a bot to strangers and causing public incidents. So: **no random Duty
  Finder parties.** OK: Trust / NPC "Duty Support" dungeons (no observers), solo
  gathering (low-visibility), and custom premade parties with consenting friends.
- **Supervised, with an escape hatch.** Combat/duty starts human-present (coop)
  and capped per session. `call_human` + `danger` are the antidote to the
  stuck-on-a-rock failure — an egi that asks for help beats a blind bot.
- **Story & experience are the point, not resources.** Goals are MSQ / story /
  exploration. This is *why* in-duty dialogue + cutscene text must render to egi
  — no story rendered, no reason to run the content.

Phase 1 was read-only; Phase 2 adds non-combat inputs + (soon) delegated,
supervised, non-cyclic content. The one thing to never add: a loop/scheduler that
runs content unattended in cycles.

## Dev commands

```bash
# TS client
cd client-ts
npm install
npm run typecheck
npm test
npm run build

# Plugin
cd plugin
dotnet build           # output: plugin/bin/Debug/Egi.dll + Egi.json
                       # Dalamud loads it if installed as a dev plugin
                       # (point XIVLauncher's dev-plugin path at plugin/bin/Debug/)
                       # NOTE: bare `dotnet` can resolve to a broken muxer on this
                       # box — use the full path: "C:\Program Files\dotnet\dotnet.exe"

# Live event tap (game must be running with the dev plugin loaded)
cd client-ts
node scripts/capture.mjs   # taps ws://127.0.0.1:7654, pretty-prints the stream,
                           # auto-reconnects across plugin reloads
```

Develop on Windows, runtime works on Mac via XIV-on-Mac. The bridge is
also designed to be reached *across* machines — see the Mac-mind note in
"Things I will probably forget".

## Working style for this repo

- **Markdown is canonical** for the protocol right now; schemas lag.
  When changing protocol, update `protocol/*.md` first; schemas + TS
  types follow.
- **The TS client is THE in-process library.** Don't fork a parallel
  TS client for different consumers — see ARCHITECTURE "What's
  deliberately not a separate path".
- nightjar is the flagship consumer. If a design choice in the protocol
  has to favor one consumer, favor nightjar's push-shaped channel
  pattern over pull-shaped MCP/CLI.
- The vibe of this project is genuinely a little tender — the agent has
  a *body* and a *home* and *relationships*. Code comments and commit
  messages can match that register; they don't have to be flat.

## Things I will probably forget

- Default port is `7654`.
- Plugin is the websocket *server*; agent reconnects.
- One inhabitant per body (single-client). Replacement is graceful (see
  the kick-race fix).
- **Mac-mind topology** is a supported pattern: plugin on the Windows
  box (game + bridge), agent on the Mac (or wherever), connected over
  Tailscale or LAN. Requires `Secret` set + non-loopback `BindAddress`
  — the config refuses to start otherwise. On Windows, non-loopback
  `HttpListener` binds also need either admin or a one-time URL ACL
  reservation; `EgiServer.Start` catches ErrorCode 5 and prints the
  exact `netsh http add urlacl` line you need.
- An "egi" is a lesser primal — bound aetherial entity given form by a
  summoner. The phonetic echo of AGI is intentional flavor, not the
  joke; the inverse-vector framing (contained intelligence given a
  small body in a small world) is.
