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

## Status as of last edit (2026-05-10)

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
  - Welcome carries **stub** character data (`Egi'ko Tia / Sargatanas /
    Aether / ACN / 1`). Real values from `IClientState` come with the
    perception commit. Inbound commands log + ack `not_implemented`
    today; the recv-loop boundary is structured so growing an
    `IFramework.Update`-fed inbound channel is additive, not a refactor.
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

## ToS posture — do not drift

- **No combat automation. Ever.** The command set is structurally
  incapable of expressing it; keep it that way. If anyone (me, future-me,
  a contributor) proposes a "small" combat helper, the answer is no.
- **No party/duty queue automation in solo_mode.** That door stays
  closed structurally — see ARCHITECTURE "Open questions".
- Phase 1 is read-only. Phase 2 adds non-combat inputs only.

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
