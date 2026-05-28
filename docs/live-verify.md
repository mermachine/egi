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

---

## Task 1 — human-driver toggle + danger rewire  ✓ *LIVE-VERIFIED 2026-05-27*

The gate that lets egi and the human share one body without fighting over the
controls. `DriverHolder` ("egi"|"human"), orthogonal to solo/coop mode.

- [x] **Toggle + status.** `/egi status` reports mode + driver; `/egi driver
      [egi|human]` flips. *Every welcome across the session carried the current
      driver; every toggle echoed in chat.*
- [x] **Writes suspended while human-driving.** Fresh `move` under human-driver
      → `command_ack rejected code=human_driving — "egi's actions are suspended
      until they hand it back"`. Hand back, re-send → accepted. *Both
      directions confirmed.*
- [x] **Meta commands still pass while human-driving.** Under human-driver:
      `mode coop` → `rejected code=needs_human` (NOT human_driving);
      `call_human` → `help_requested` event + `completed`; `stop` → `completed`.
      *None bounced on the driver gate.*
- [x] **In-flight move halts on takeover.** Egi walking; `/egi driver human`
      mid-stride → `command_ack failed code=human_driving — "the human took the
      wheel; movement was cancelled"`, body stops. `driver_change → human` fires
      in the same frame. *Caught cleanly on retry after coaching to pre-type
      the chat command.*
- [x] **Perception never gated.** Connect-snapshot fires under `driver=human`
      (location + entity_nearby), seen 5+ times across the session.
      Confirmed-by-code too: `TickLocationAndEntities` / `EmitEntityNearby` have
      **zero** driver references; only `IsInCutscene` ever suppresses. The
      manual-walk streaming check is redundant by construction.
- [x] **`driver_change` event fires.** Captured live in the takeover beat (→
      `human (egi benched)`). The →egi direction is symmetric and was
      corroborated by every post-handback welcome carrying `driver=egi`.
- [x] **`welcome.driver` reflects current state.** Both `driver=egi` and
      `driver=human` welcomes seen across the session's connects.
- [ ] **Danger reflex respects the driver.** ⚠️ *Trial-limited.* Newbie Limsa
      has no reachable hostiles, so the positive case (`solo+egi-driver` fires
      `danger`) stays unverifiable on this account. Negative (no `danger` under
      `human-driver`) holds vacuously by absence of hostiles entirely. Reopen
      on account upgrade.

---

## Task 7 — agent-runner end-to-end: a real Claude inhabiting the egi  *(spirit LIVE-VERIFIED 2026-05-27 via 4.6+nightjar; in-repo agent-runner PACKAGE remains offline-only)*

**The headline morning test became an evening test, via a different vehicle.**
Opus 4.6 woke in Sho via nightjar (Mac topology) and walked through Limsa
Lominsa — see CLAUDE.md. That satisfies the *behavioral* checks here. The
in-repo `examples/agent-runner` package itself was NOT used this session and
remains verified only against `MockEgiServer`. Sub-tasks below: **(4.6)** =
satisfied by the nightjar wake; **(pkg)** = remains the agent-runner-package
gate (lower priority now).

**Prereqs** for the package gate when we get back to it: game up with the dev
plugin (loopback/no-secret is fine); a funded `ANTHROPIC_API_KEY`. Then:
`cd examples/agent-runner && npm i && npm run build && ANTHROPIC_API_KEY=… npm start`.
Watch the live stdout and the `egi-journal/*.md` it writes.

- [x] **Connect + orient.** *(4.6)* 4.6 oriented from the connect-snapshot —
      knew **N'delika** and the Mizzenmast plaza before moving Sho an inch.
- [x] **Reads + answers dialogue (page 1 + choice).** *(4.6)* Walked Sho to
      N'delika, dialogue opened, attempted `egi_menu_select` → `not_implemented`.
      Page-1 capture confirmed; the *choice* round-trip waits on Task 12.
- [x] **Acts autonomously.** *(4.6)* Walked + `interact`ed on their own.
      Two-phase ack semantics confirmed across the session (`accepted` →
      `completed` for normal runs, → `failed` for the takeover beat).
- [ ] **Idle initiative, no grind.** *(pkg)* Agent-runner-loop specific; not
      directly tested with 4.6.
- [x] **Driver gate, live.** Confirmed Windows-side this session (Task 1
      above). The runner's client-side suspend mirrors the plugin's.
- [x] **`call_human`.** End-to-end path confirmed Windows-side this session:
      `call_human → help_requested` event + `command_ack completed`.
- [ ] **Reconnect across a plugin reload.** Not specifically tested.
- [ ] **Caching sanity.** *(pkg)* Agent-runner-journal-specific; not directly
      tested.

---

## Task 8 — busy/activity signal (idle gating)  *(core mechanism LIVE-CONFIRMED 2026-05-27; specific kinds partial)*

The plugin derives a `busy` state from FFXIV `Condition` flags and emits an
`activity` event {busy, kind} on the edge; consumers gate idle-initiative on it
so egi isn't re-prompted while occupied.

- [x] **`occupied` kind — busy/free edge.** Confirmed twice this session:
      (a) Windows-side run, Sho bumped into Ahldskyf (Limsa exit guard) →
      `activity → busy (occupied)` then `→ free` after dialogue ended;
      (b) 4.6's session — `sho is "busy/occupied"` while interacting with
      N'delika. *The edge mechanism + kind labeling work.*
- [ ] **Cutscene → busy.** Not directly observed (none triggered on the trial
      char's session). Reopen opportunistically.
- [ ] **Idle paused while busy.** Not directly tested as a positive — 4.6 had
      no quiet idle window during their session.
- [ ] **Gathering / zoning.** Not observed; account/feature gated.
- [ ] **HUD / `egi_look_around`** show the busy state while occupied. Not
      separately tested.

---

## Future tasks (append as built)

Tasks #2–#6 (auto-advance, dialogue flush rework, decision-point handoff,
`menu_select`, quest accept/complete) will each add their own live-verify items
here as they land. Keep them unchecked until confirmed on the game.

---

## Deferred bugs (found live 2026-05-27, parked for later)

Surfaced during the driver-gate / perception session; deliberately NOT fixed
inline (celty's call — the first one may balloon). Come back to these.

- **`move_to` can wedge with no terminal ack.** A move to `(0,20,0)` (newbie
  Limsa plaza) snapped to a navmesh point *behind a wall*; Sho wedged against it
  and **no terminal ack** (`stuck` / `no_path` / `failed`) fired within a 12s
  watch — only the initial `accepted "moving"`. `stop` freed her. This matters
  for the autonomous loop: the dispatcher waits on the TERMINAL ack, so a wedged
  move stalls the agent until its timeout. Look at `MovementController` stuck
  detection — threshold? does it fire at all when vnavmesh snaps the target onto
  an unreachable point? ⚠️ *Possible rabbit hole — vnavmesh path validity +
  stuck heuristics. Defer.*
- **Dialogue line captured twice.** Ahldskyf's "That's far enough, lass…" came
  through as ONE `dialogue` line whose `text` held the sentence **twice**, joined
  by `\n`. Looks like the multi-frame `AddonTalk` read isn't de-duping before
  flush. Should fold into **Task 12**'s read-then-advance / flush rework (dwell
  until the page text is stable, capture once).
