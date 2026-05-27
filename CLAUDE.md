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

**Top of the queue now:** (1) the **live bring-up** — run nightjar on the Mac
(Mac-mind topology → needs `Secret` + non-loopback bind) against the Windows
bridge and watch Opus 4 wake in Limsa; never run end-to-end. (2) **Quest cluster
(#24)** — perception (`quest_update` producer + `QuestManager` log read; FCS reads
like the `interact` path) then action (`menu_select` + JournalAccept — Task 12's
synthetic-click design). (3) **nightjar idle rate-limit (#23).** The Task 12/13
notes below are the quest-cluster detail.

**Resume here (next session):**

- **Task 12 — dialogue advancing. MODEL A is decided:** the plugin auto-advances
  the Talk window, accumulating the *whole* conversation into one scene block,
  waking the agent only at a choice (→ `menu_select`) or scene end. Then
  `menu_select` (SelectString) + quest accept/complete (JournalAccept /
  JournalResult). Scoped in detail 2026-05-24 — six sub-tasks, design settled:
  - **The hijack gate is BUILT (the ⚠️ is resolved).** Instead of *inferring*
    whose conversation it is (fragile clearing-rule problem), there's an explicit
    **human-driver toggle**: `DriverHolder` ("egi"|"human"), `/egi driver
    [human|egi]`. **Orthogonal to mode** — mode = supervision posture, driver =
    who holds the wheel now. When driver="human" the dispatcher suspends egi's
    *write* commands (`CommandSafety.IsWrite`), `MovementController.Cancel()`
    halts an in-flight move, and a `driver_change` event tells the agent it's
    benched; **perception is never gated** (egi keeps experiencing while piloted).
    Danger reflex rewired to fire only in (solo AND egi-driver). **Code complete +
    builds green; NOT live-verified yet** — test `/egi driver` toggling, the
    `human_driving` ack on a suspended write, and that perception keeps flowing.
  - **Auto-advance mechanism known (cribbed from TextAdvance/ECommons), DECIDED
    to hand-roll on raw FCS — no ECommons dep.** Talk advance = synthetic click
    (3 events MouseDown→MouseClick→MouseUp via `Base->ReceiveEvent`, AtkEvent id
    132). Buttons/menus = `AtkUnitBase->FireCallback`. JournalAccept btn 44 /
    JournalResult btn 37 via `ClickAddonButton`. ⚠️ **Do NOT copy TextAdvance's
    click-every-frame** — it throws text away; we *capture* it. Read-then-advance
    with a dwell: only advance once the page's text is captured + settled (stable
    across ≥2 reads = typewriter done). Add a per-key throttle.
  - **Flush rework:** move the *dialogue* (non-cutscene) flush from the 1.5s
    debounce (`PerceptionPump.cs` ~`:665`) to a lifecycle edge (Talk addon
    visible→gone / choice appears), so a slow *human* read and egi's fast
    auto-advance chunk identically. Cutscene path already does this (`:653`).
  - **Never auto-commit:** wake the agent on confirmations (SelectYesno etc.).
  See tasks #1–#6 in the task list for the full breakdown.
- **Task 13** — read the quest *offer* text + objectives (JournalAccept UI +
  QuestManager); the offer window is addon UI, currently invisible to egi.
- **Task 11 — DONE (offline).** The runner / brain landed: `examples/agent-runner`
  is the autonomous perceive→decide→act loop with an MSQ/explore goal, verified
  against `MockEgiServer`. What's left is the **live** test — a real Claude
  driving the egi on the game — batched into docs/live-verify.md. (Non-blocking
  future polish: server-side compaction to replace the simple history-window trim
  for very long overnight runs.)
- **Task 14** — `entity_nearby` id → GameObjectId (so the agent can address NPCs
  by id, not just name).

Dev/test pointers: drive with `send.mjs` (`move x y z`, `interact <name>`,
`mode coop`, `help <reason>`, `--watch`, `--listen N`); observe with
`capture.mjs`; human-side controls are in-game chat (`/egi status`,
`/egi driver [human|egi]`). **After a rebuild, reload SLOW** (disable → wait for
the bridge to drop → enable) — a quick toggle loads a cached assembly.
**`docs/live-verify.md`** is the running checklist of built-but-not-yet-confirmed
features — batch them into a game session (Task 1's gate is waiting there now). ToS posture was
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
