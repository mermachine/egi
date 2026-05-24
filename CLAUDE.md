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

## Status as of last edit (2026-05-23)

**Narrative core landed, validated live, and committed.** Two commits on
`feature/phase2-commands` (build/test green: TS `tsc` + 11 vitest; plugin
0/0; **not yet pushed**):
- `ee5309d` — Phase 2 protocol: the wire reshape (`events.md`) + the TS
  types/mock/tests, agent-runner `formatter.ts`, and the `capture.mjs` tap.
- `57acc38` — Phase 2 plugin: the producers (`Wire.cs` records,
  `PerceptionPump` accumulator + danger reflex, `Plugin.cs` modeProvider)
  + the `EnsureBootstrapped` crash fix.

**Consumer-side HUD (the next commit after those two).** `@egi/client` gained
`status.ts`: `StatusModel` folds the ambient events (welcome / mode_change /
zone_change / location / entity_nearby / combat_state / hp_changed) into a
`Status` snapshot, and `renderHud` stamps the compact block
(`[you are]` / `[where]` / `[near]`, + `[combat]` only in combat) that the
runner staples to the top of each agent turn. 10 vitest cases; wired into the
agent-runner sketch. This is the consumer half of the "semi-ephemeral status"
design in `events.md` — the producer half (change-only ambient emission) shipped
in `57acc38`. Default `maxNamed` is 3; pass `{ maxNamed: 1 }` for the terse look.

**Phase-2 direction decided this session: HUD first, commands next.**
- The `chat` command is **cut from the first command slice** — the agent's
  private thoughts belong to the mind (the runner), not routed through the
  body's bridge just to hit a log. `chat` returns later as the genuinely
  dangerous coop feature (`/say` reaching a real player) it actually is.
- Ambient state (current zone, position, who's nearby) lives in the **HUD**,
  not as `query` calls; `query` is reserved for bulky pulls (inventory,
  equipped).
- Agreed `command_ack` protocol changes, **queued for the command harness**
  (NOT yet written — premature ahead of the commands): add a `code` field +
  a structured `data` field, and lock in the two-phase
  `accepted → completed/failed` ack model.

What landed:

- **New perception producers** (`Perception/PerceptionPump.cs`, `Bridge/Wire.cs`):
  - `dialogue` + `cutscene`: sourced from the `NPCDialogue` chat channel, routed
    cutscene-vs-dialogue by the cutscene `ConditionFlag`, accumulated into **scene
    blocks** (one event per conversation; cutscenes flushed in ~500-token chunks,
    never per-line). **Confirmed working on the live game** — so the
    FFXIVClientStructs Talk-addon rewrite is NOT urgent; it's only needed for
    dialogue *options* and `quest_update`.
  - `danger`: the "RUN AWAY" reflex, solo-mode only — fires on `combat_started`,
    `hostile_in_range`, `low_hp`. `response:"alert"` today; `"fleeing"` (+ a flee
    destination) arrives with the movement layer. **Untested** — the trial char
    can't reach hostiles yet.
  - `location` / `entity_nearby`: now **ambient status, emitted on-change only**
    (location on movement, entity on set-change), suppressed during cutscenes.
    Idle = silence (was ~32 events/min). The consumer-side semi-ephemeral status
    assembly (snapshot stapled to the turn, retained on significant change) is
    *designed* in `events.md` but not built in the runner yet.
  - Fixed a **"not on main thread" crash** on reload-while-logged-in: initial
    game-state reads deferred to the first framework tick (`EnsureBootstrapped`).
- **Live-test tap**: `client-ts/scripts/capture.mjs` pretty-prints the event
  stream and auto-reconnects across plugin reloads. This is how the above was
  validated (game on this Windows box, plugin as a dev plugin, loopback/no-secret).
- **Deferred (need FFXIVClientStructs)**: `quest_update` producer, dialogue
  `options`, `emote_received` — records + seams exist in `Wire.cs`, producers don't.
- **`examples/agent-runner/`** still a draft; `formatter.ts` updated to the new shapes.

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
