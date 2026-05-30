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

## Task 2 — dialogue flush rework  *(BUILT 2026-05-27, awaiting live)*

Non-cutscene dialogue now flushes on AddonTalk's open→close lifecycle edge
instead of a 1.5s quiet-gap debounce, and the chat-NPCDialogue path is gated
to cutscenes only (AddonTalk is the source of truth for Talk windows).
Together they should: (a) make one Talk window's full lifetime = one
`dialogue` event, regardless of pacing; (b) eliminate the Ahldskyf
"captured twice, joined by `\n`" bug by fixing the double-feed at root.

- [ ] **One Talk window → one event.** Open a Talk window, click through 3+
      pages by hand, close it. The agent receives exactly ONE `dialogue` event
      whose `lines` carry all the pages concatenated (contiguous same-speaker
      lines joined by `\n` per existing accumulator semantics).
- [ ] **No double-capture.** Re-do the Ahldskyf-style interaction (any NPC
      whose Talk text also hit NPCDialogue chat in the prior build). The
      `dialogue.lines[].text` carries each sentence exactly ONCE.
- [ ] **Cutscene path unchanged.** Trigger a cutscene; `cutscene` events still
      stream chunks, falling-edge flush still ships the final chunk with
      `more: false`. Token-cap chunking still works for long cutscenes.

---

## Task 3 — AddonTalk auto-advance (dwell + click)  *(BUILT 2026-05-27, awaiting live)*

The plugin clicks Talk's "next page" via the ECommons recipe (3 synthetic
events MouseDown → MouseClick → MouseUp via `Base->ReceiveEvent`, AtkEvent
StateFlags=132) once the page text has been stable across ≥2 consecutive
reads (typewriter done), with a 200ms per-key throttle. Gated on
egi-driving + connected-agent + no-choice-addon-up. Multi-page
conversations should surface as one `dialogue` event at scene end.

- [ ] **Multi-page conversation captured.** An NPC with ≥2 pages of dialogue.
      Plugin advances on its own; agent gets one `dialogue` event with all the
      pages joined into the `lines` array. No text loss (the dwell prevents
      clicking mid-typewriter).
- [ ] **No clicks while human-driving.** Toggle to `driver=human` mid-Talk.
      Auto-advance stops immediately; the human reads + clicks at their own
      pace. Flip back to `driver=egi` and advance resumes from the current
      page.
- [ ] **No clicks with no agent connected.** Disconnect the agent (close the
      tap). Talk page stays put — plugin doesn't fast-forward a real player's
      dialogue.
- [ ] **No clicks while a choice menu is up.** Get to a SelectString/SelectYesno
      branch (see Tasks 4 & 6). The Talk auto-advance suspends; we wait on the
      agent's `menu_select`.
- [ ] **Throttle holds.** Walk through a long conversation; click rate stays
      within bounds (no visual "flash through" — each page is readable).

---

## Task 4 — SelectString as decision point  *(BUILT 2026-05-27, awaiting live)*

When AddonSelectString rises, the plugin flushes a `dialogue` event with
`options` populated (one `DialogueOption` per entry, text from the addon's
PopupMenu.EntryNames via `MemoryHelper.ReadSeStringNullTerminated`).
Auto-advance is already suspended (Task 3's gate).

- [ ] **Choice appears as a wake.** Trigger a SelectString (e.g. an NPC with
      "What would you like to ask about?"). The agent gets ONE `dialogue`
      event with `lines` carrying the preceding conversation AND `options`
      carrying each branch label, in addon order, indexed from 0.
- [ ] **Option text is clean.** Labels render as the on-screen text without
      SeString control-byte residue or stray newlines.
- [ ] **Bare-menu case.** A SelectString with no preceding Talk (e.g. zone
      exit menu): the agent still gets a `dialogue` event — empty `lines`,
      populated `options`. (Watch the consumer renders this gracefully.)

---

## Task 5 — `menu_select` executor  *(BUILT 2026-05-27, awaiting live)*

The agent commits a choice via `{ "type": "menu_select", "index": N }`.
Dispatch by which addon is visible: SelectString → `FireCallback(Int,
close=true)`; SelectYesno → stored-AtkEvent replay on the chosen
button (Yes/No/Wait); JournalAccept/JournalResult → component-button click
on the addon's Accept/Decline/Complete buttons by id (44/45 and 37/38).
Synchronous ack; the next page surfaces through perception, not the ack.

- [ ] **SelectString round-trip.** With a SelectString open, send
      `menu_select index=0`. Ack: `completed`. The NPC's response on the
      chosen branch arrives as the next `dialogue` page (which then carries
      forward into a fresh scene block).
- [ ] **SelectString out-of-range.** Send `menu_select index=99` when the
      menu has 3 options. Ack: `rejected code=invalid_argument` with a
      detail naming the actual count.
- [ ] **SelectYesno round-trip.** With a SelectYesno open (any Yes/No
      confirmation), send `menu_select index=0` (Yes) — the dialog closes,
      the game proceeds as if Yes were clicked. Repeat with `index=1` (No).
- [ ] **`menu_select` with no menu open.** Ack: `rejected code=no_menu_open`.
- [ ] **Driver gate.** With `driver=human`, send `menu_select`. Ack:
      `rejected code=human_driving` (the menu_select is a write, suspended
      while a human pilots).
- [ ] **(Deferred to Task 13 producers)** JournalAccept / JournalResult: the
      executor exists but the agent currently has no `dialogue` event for the
      quest UIs (their producer is Task 13). Once that lands, the executor
      verification batches here.

---

## Task 6 — SelectYesno producer (never auto-confirm)  *(BUILT 2026-05-27, awaiting live)*

When AddonSelectYesno rises, the plugin flushes a `dialogue` event with the
button labels as options (read from `AtkValues[1..3]` per ECommons,
falling back to synthetic "Yes"/"No"/"Wait" if the read returns empty).
Plugin NEVER auto-confirms — confirmation is always agent-initiated via
`menu_select`. Also: the Talk auto-advance gate (Task 3) recognizes
SelectYesno, JournalAccept, and JournalResult as choice/confirmation
addons that suspend the click loop.

- [ ] **Yes/No confirmation surfaces.** Any in-game Yes/No prompt — the
      agent receives a `dialogue` event with `options` carrying two entries
      whose `text` matches the on-screen button labels (or "Yes"/"No"
      fallback).
- [ ] **Three-button variant.** A prompt with a third button (game-rare;
      reopen opportunistically). `options` has three entries; index 2 maps
      to the third button.
- [ ] **Auto-advance pauses on Yesno.** Get a SelectYesno to appear above a
      Talk window. Plugin stops clicking Talk; waits for `menu_select`.
- [ ] **Never auto-commits.** Stand on a SelectYesno for >30s with an idle
      agent. Plugin never picks for it. Yes/No only ever flips via an
      explicit `menu_select`.

---

## Task 9 — wire-side JSONL transcript  *(BUILT 2026-05-28, awaiting live)*

Plugin-side transcript capture (session task #10): every inbound command
and outbound event is appended to a JSONL file under the plugin's config
dir whenever recording is on. Opt-in via `/egi transcript on`; each Start
opens a fresh timestamped file. Two intercept points: `EgiServer`
captures the hello (before the session exists); `EgiSession` captures
everything thereafter on both loops. Hello's `secret` field is redacted.
Solves the "watch a live session without displacing the inhabitant"
problem (a connecting tap would kick the live inhabitant under the
single-inhabitant rule).

- [ ] **`/egi transcript on` opens a file.** Status echoes the absolute
      path; file appears under `%AppData%/XIVLauncher/pluginConfig/Egi/transcripts/`
      with a `transcript_started` marker line.
- [ ] **`/egi transcript off` flushes + closes.** Status flips to `off`;
      file's final line is `transcript_stopped`. Reopening creates a NEW
      timestamped file, never appends.
- [ ] **Round trip captured.** With transcript on, connect an agent and
      send a few commands. The JSONL file contains: hello (with
      `"secret":"***"` if a secret was set), welcome, every command, every
      command_ack, plus the perception events (location, entity_nearby,
      dialogue, …). Lines are valid JSON; `dir` is `"in"` or `"out"`; `t`
      is monotonic.
- [ ] **`/egi status` shows transcript state.** Reports `transcript: on
      → path` or `transcript: off`.
- [ ] **Plugin reload behaves.** Reload the plugin while a transcript is
      open: the file closes cleanly (with the stop marker); the next
      reload-or-Start opens a fresh file.
- [ ] **Bridge survives a transcript I/O error.** Optional pull-out: make
      the file read-only or unmount the disk mid-capture. The recorder
      auto-stops and logs a warning; the bridge keeps running.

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
- **~~Dialogue line captured twice.~~** ~~Ahldskyf's "That's far enough, lass…"
  came through as ONE `dialogue` line whose `text` held the sentence **twice**,
  joined by `\n`.~~ **Fixed in Task 2 (2026-05-27)** — root cause was the
  chat-NPCDialogue path AND the AddonTalk read both feeding the accumulator for
  non-cutscene Talk windows. Gated the chat-NPCDialogue route to cutscene-only;
  AddonTalk is now the sole source of truth for Talk windows. Confirm absent in
  the Task 2 live pass.
