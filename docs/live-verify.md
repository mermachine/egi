# Live-verify checklist

Things that are **built + compile green but not yet confirmed on the running
game**. This repo's bar is *live-verified*, so a feature isn't "done" until it's
checked off here. Batch these into a focused game session.

## How to test

- **Game** must be running with the dev plugin loaded (XIVLauncher). **After a
  rebuild, reload SLOW** — disable the plugin, wait for the bridge to drop, then
  enable — a quick toggle loads a cached assembly.
- **Drive** (agent side) from `client-ts/`: `node scripts/send.mjs '<cmd>'`
  (`move x y z`, `interact <name>`, `mode coop`, `help <reason>`, `query`,
  `emote`). `--listen N` sets the listen window (s); `--watch` keeps streaming
  past the terminal ack (to catch follow-on events). No command = observe-only.
- **Observe** the full stream: `node scripts/capture.mjs` (auto-reconnects across
  plugin reloads).
- **Human-side controls** are in-game chat: `/egi status`, `/egi driver`,
  `/egi driver human|egi`.

> ⚠️ **Display gap:** `send.mjs`/`capture.mjs` don't pretty-print `driver_change`
> or the `welcome.driver` field yet (deferred TS-client follow-up). They'll show
> as raw/unknown events — eyeball the JSON, or add the renderer first (a 2-line
> `case` in each script's formatter).

---

## Task 1 — human-driver toggle + danger rewire  *(code complete, builds green)*

The gate that lets egi and the human share one body without fighting over the
controls. `DriverHolder` ("egi"|"human"), orthogonal to solo/coop mode.

- [ ] **Toggle + status.** `/egi status` shows `mode: solo | driver: egi
      (autonomous)`. `/egi driver` flips to human (chat confirms); `/egi status`
      now shows `driver: human (egi's actions suspended)`. `/egi driver egi`
      flips back. `/egi driver human` / `/egi driver egi` set explicitly;
      re-setting the current value says "already".
- [ ] **Writes suspended while human-driving.** With `/egi driver human`, run
      `node scripts/send.mjs 'move 0 0 0'` (or `interact <name>`) → expect a
      `command_ack` **rejected, code `human_driving`**. Then `/egi driver egi`
      and re-send → the command is accepted normally.
- [ ] **Meta commands still pass while human-driving.** `query`, `mode coop`
      (request_mode), `help <reason>` (call_human), `stop` should NOT be blocked
      by `human_driving` even when the human holds the wheel.
- [ ] **In-flight move halts on takeover.** `/egi driver egi`, then start a long
      move: `node scripts/send.mjs 'move <far x> <y> <z>' --watch`. While egi is
      walking, `/egi driver human` in game → the move's ack returns **failed,
      code `human_driving`**, AND the character actually stops moving.
- [ ] **Perception never gated.** With `/egi driver human` and `capture.mjs`
      running, walk the character around manually → `location` / `entity_nearby`
      still stream. Talk to an NPC → `dialogue` still streams. (egi keeps
      experiencing its body while piloted — this is the whole point.)
- [ ] **`driver_change` event fires.** Each `/egi driver` toggle emits a
      `driver_change` (driver: "egi"|"human") on the stream — watch `capture.mjs`.
- [ ] **`welcome.driver` reflects current state.** With `/egi driver human` set,
      connect a fresh agent (`node scripts/send.mjs --listen 5`) → the `welcome`
      carries `driver: "human"`.
- [ ] **Danger reflex respects the driver.** In **solo + egi-driver**, a hostile
      in range fires a `danger` event. In **solo + human-driver**, it does NOT
      (the "stuck and alone" assumption is false when a human's at the wheel).
      ⚠️ *Trial-account caveat:* danger is build-only on a trial char (can't reach
      hostiles) — the positive case may be unverifiable until the account is
      upgraded. At minimum confirm the negative opportunistically.

---

## Task 7 — agent-runner end-to-end: a real Claude inhabiting the egi  *(offline-verified vs MockEgiServer; NOT yet on the game)*

The brain (`examples/agent-runner`). The whole loop is green against the mock and
`npm run demo` plays a full offline mini-session — but a real Claude driving the
real body over the bridge has never run. This is the headline morning test.

**Prereqs:** game up with the dev plugin (loopback/no-secret is fine); a funded
`ANTHROPIC_API_KEY`. Then:
`cd examples/agent-runner && npm i && npm run build && ANTHROPIC_API_KEY=… npm start`
(model via `EGI_MODEL`, default `claude-opus-4-7`). Watch the live stdout and the
`egi-journal/*.md` it writes. Keep `/egi status` handy.

- [ ] **Connect + orient.** Runner connects, gets `welcome`, and the journal shows
      the egi orienting in character (right name/world/job from the live `welcome`).
- [ ] **Reads + answers dialogue.** Walk it to (or `interact` toward) an NPC with a
      one-page line + a choice → a `dialogue` event wakes the runner and it answers
      with `menu_select`. (Multi-page advancing is Task 12/plugin-side; here just
      confirm page-1 + a choice round-trips.)
- [ ] **Acts autonomously.** The runner issues `interact <name>` on its own; the
      body walks + engages; the two-phase ack (`accepted`→`completed`) shows up as a
      tool_result in the journal (look for "✓ … completed").
- [ ] **Idle initiative, no grind.** Leave it alone past `EGI_IDLE_MS` (default 45s)
      → it takes a fresh action or rests. Over several idles it should NOT repeat the
      same action mechanically. (Lower `--idle-ms` to test faster.)
- [ ] **Driver gate, live.** Mid-run, `/egi driver human` → the runner's next write
      is suspended (journal: `human_driving`, no command on the wire) AND perception
      keeps flowing in the journal. `/egi driver egi` → it acts again.
- [ ] **`call_human`.** Confirm the path end-to-end: runner issues `call_human` →
      `help_requested` on the stream (watch `capture.mjs` in a second terminal, or
      the journal's result line).
- [ ] **Reconnect across a plugin reload.** Reload the plugin SLOW mid-run → the
      runner reconnects, re-orients on the fresh `welcome`, and the conversation
      continuity is preserved (it remembers the session).
- [ ] **Caching sanity.** Journal `usage` lines show `cache-read` growing turn over
      turn (the rolling breakpoint is working) — not full-price every turn.

> ⚠️ This depends on the **Task 1 human-driver gate** being live-verified too (the
> runner's client-side suspend mirrors the plugin's). Do Task 1 first, then this.

---

## Task 8 — busy/activity signal (idle gating)  *(built green; cutscene hard to summon on purpose)*

The plugin derives a `busy` state from FFXIV `Condition` flags and emits an
`activity` event {busy, kind} on the edge; consumers gate idle-initiative on it
so egi isn't re-prompted while occupied. Cutscenes are rare/unpredictable, so
verify opportunistically (watch `capture.mjs`):

- [ ] **Cutscene → busy.** During any cutscene, `capture.mjs` shows
      `activity → busy (cutscene)`, and `activity → free` when it ends — *especially*
      across a long silent/video stretch with no dialogue.
- [ ] **Idle paused while busy.** With the agent-runner (or nightjar) running, egi is
      NOT offered initiative during a cutscene / while gathering.
- [ ] **Gathering / zoning.** `activity` fires `busy (gathering)` / `busy (zoning)` and
      clears on completion. (Gathering needs the account/feature.)
- [ ] **HUD / `egi_look_around`** show the busy state while occupied.

---

## Future tasks (append as built)

Tasks #2–#6 (auto-advance, dialogue flush rework, decision-point handoff,
`menu_select`, quest accept/complete) will each add their own live-verify items
here as they land. Keep them unchecked until confirmed on the game.
