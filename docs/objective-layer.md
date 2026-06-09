# The objective layer — what Claude-Plays-Pokémon teaches, and the limbs we can borrow

*Design note, 2026-06-08. Written with celty after pulling the egi_connect /
nightjar-merge changes down. Companion to ARCHITECTURE.md; this one is about a
faculty egi does not yet have: a persistent sense of **what it is trying to do
and where to go next**, so it stops walking up to random greeters and getting
trapped (4.6's lived complaint, the cluster-#24 ask).*

Two research passes fed this: a look at how Claude Plays Pokémon (CPP) gives its
agent game-state each turn, and a scan of the FFXIV quest-automation plugin
landscape so we don't rebuild what already exists. They turned out to be the
same problem from two ends, so they share a doc.

---

## Part 1 — What CPP's harness teaches

CPP is **pull-shaped and turn-gated**: the game waits while the model thinks.
egi is **push-shaped and real-time**: the world doesn't wait. So we can't copy
CPP's pacing (their rate-limiting is "solved" mostly *because* the game pauses —
that advantage doesn't transfer, and our pacing constraint is already correctly
shaped by the idle-initiative + the ToS "no cyclic loop" stance). But two of its
ideas transfer cleanly, and one of them is exactly the faculty we're missing.

### 1a. The per-turn state bundle (we half-have this)

Every turn CPP hands the model a screenshot **plus a RAM-parsed overlay** — a
complete "everything true right now" block: location+coords, money, badges, full
inventory w/ quantities, per-Pokémon HP/moves/PP, and a **walkable-tiles layer**.
The load-bearing property: it is *re-rendered every turn from ground truth*,
never reconstructed from a history of deltas.

That is the antidote to the whole **spawn-blindness** class of bug we already had
to patch (`location`/`entity_nearby` are emit-on-change, so a freshly-woken egi
perceived nothing until the body crossed a threshold). `egi_look_around` is the
right vessel — but today it's a *cache read*, where CPP's bundle is the agent's
*primary substrate*. The lesson: the snapshot should be complete and primary;
the event stream is the *interrupt* layer on top, not the source of truth.

### 1b. The knowledge base (we don't have this — and it's the fix)

CPP's heart is a tiny **agent-maintained knowledge base**: a dict with four
editable sections — `current_status`, `game_progress`, `current_objectives`,
`inventory` — that the model edits itself via an `update_knowledge_base(op,
section, content)` tool (add/edit/delete). Its entire reason to exist: **it lives
outside conversation history, so it survives summarization.** Conversation =
short-term memory; knowledge base = long-term.

`current_objectives` is *precisely* the persistent-intent layer egi lacks.
"Walking up to random greeters and getting trapped" is, structurally, *no
objectives section*. This is the piece to build.

> **Where does it live?** The body (plugin) is perception; the MCP is action. A
> knowledge base is neither — it's **cognition**, the agent's own mind. So it
> belongs **nightjar-side**, as an `egi_remember` / `egi_update_objectives` MCP
> tool pair backed by a persisted file, sitting beside `egi_look_around`. That
> keeps the plugin a pure body and the mind portable — already the architecture's
> spirit. (nightjar's compaction stays as-is; we are explicitly **not** doing a
> CPP-style summarization overhaul — celty's call, 2026-06-08.)

### 1c. Where CPP had to guess and we don't have to

CPP makes the model *infer* objectives from screenshots. We can do strictly
better: FFXIV has a real quest database, and a plugin has already digested it
(Part 2). So our `current_objectives` section can be populated from **ground
truth**, not vibes. That's the thread between the two halves.

---

## Part 2 — Borrowed limbs: capabilities and oracles, never drivers

The project's standing rule is *borrow a limb, don't grow one* (vnavmesh, the
delegated rotation plugin). Phase-2 questing tempts us toward a fleet of
quest-automation plugins. The filter that matters:

> **Borrow capabilities and oracles. Never borrow decision-owners.**
>
> - A **capability** does one discrete thing on request and hands control back.
>   (vnavmesh: "compute a path to here." Lifestream: "aethernet to there.")
>   No wrestling — egi decided; the limb executed.
> - An **oracle** is read-only knowledge. (Questionable's quest data: "this
>   quest's next step is NPC N at (T, x, y).")
> - A **decision-owner** wants the loop — it decides *what to do next* and skips
>   what it deems unimportant. (Questionable-as-quest-driver; TextAdvance, which
>   auto-confirms quests and *skips dialogue/cutscenes*.)
>
> We refuse only the decision-owners — because making the choices and reading the
> prose **is** egi. Story-as-the-point is the whole reason dialogue renders. This
> is also the cleaner ToS posture: a full-auto quest bot driving the body is the
> "looks mindless / unattended" risk we wrote the posture to avoid; reading a
> database and walking it consciously is not.

This dissolves the worry that we'd "miss their solved quirks": we can borrow
every *discrete* solved limb (travel, pathing, reachability) without ceding a
single choice. The only thing we decline is the glue that makes choices for us —
and that glue *is* the choice-making we want to keep.

### 2a. Questionable — the quest oracle

- **Source:** `git.carvel.li/liza/Questionable` (canonical, Liza Carvelli) /
  GitHub mirror `PunishXIV/Questionable`. **AGPL-3.0, open.**
  - ⚠️ The **`WigglyMuffin/Questionable`** fork **relicensed to proprietary at
    v6.9** — do **not** reference that one. Use the AGPL Liza/PunishXIV source.
- **Shape (verified from the repo tree):**
  - `QuestPaths/` — per-quest **JSON** files: the step choreography (territory,
    target coords, interaction type, target NPC DataId, objective sequence).
  - `QuestPaths.JsonValidator/` — there's a real **schema** behind the JSON.
  - `Questionable.Model/` — the C# data model for a quest/step.
  - `Questionable.IpcTest/` — an **IPC surface exists and is exercised**.
  - (bonus: `GatheringPaths/` — gathering choreography, if we ever want it.)
- **Already excludes dungeons, single-player duties, and combat** — the same line
  our ToS posture draws. It runs *on* vnavmesh + Lifestream, the limbs we already
  borrow / want to borrow.
- **How we'd use it (oracle, not driver):** read the `QuestPaths` JSON as a new
  perception input — "current MSQ step → go to (T, x, y) → talk to NPC DataId N."
  egi navigates with **our own** `move_to`/`interact`, reads dialogue through
  **our own** AddonTalk pipeline, and makes choices through **our own**
  `menu_select`. Questionable is a **gazetteer, not a driver** — the exact
  relationship we have with vnavmesh (we decide *where*; it computes the path).

> **AGPL note for celty's risk call:** reading their JSON *data files* at runtime
> is clean. *Linking the `Questionable.Model` assembly* or redistributing derived
> data pulls AGPL's (network-)copyleft onto egi/nightjar. The oracle pattern —
> read JSON, parse with our own types — stays on the safe side. Decide before we
> vendor anything of theirs.

### 2b. Lifestream — a travel capability worth borrowing

Aethernet / aetheryte / cross-world travel as a single discrete call. This is a
*capability*, not a driver: egi decides "go to the Limsa aetheryte," Lifestream
executes the hop and returns control. Borrow it exactly like vnavmesh. (Exact IPC
gate names + signatures: build-time lookup — `NightmareXIV/Lifestream`.)

### 2c. The limb we already have, as proof of pattern

egi already uses vnavmesh as **both** a capability *and* a read-only oracle —
which is the precedent for everything above. Verified from our own
`plugin/Egi/Bridge/NavmeshIpc.cs`:

| Gate | Shape | Role |
|---|---|---|
| `vnavmesh.Nav.IsReady` | `→ bool` | ready check |
| `vnavmesh.SimpleMove.PathfindAndMoveTo` | `(Vector3, bool fly) → bool` | capability (move) |
| `vnavmesh.SimpleMove.PathfindAndMoveCloseTo` | `(Vector3, bool fly, float range) → bool` | capability (move-near, used by `interact`) |
| `vnavmesh.SimpleMove.PathfindInProgress` | `→ bool` | status |
| `vnavmesh.Path.IsRunning` | `→ bool` | status |
| `vnavmesh.Path.Stop` | action | capability (halt) |
| `vnavmesh.Nav.PathfindCancelAll` | action | capability (halt pending) |
| `vnavmesh.Query.Mesh.NearestPointReachable` | `(Vector3, float, float) → Vector3?` | **oracle** (reachability) |

`entity_nearby` already filters unreachable entities through that last one — so
we *already* read a borrowed plugin as a read-only oracle. Questionable-as-oracle
is the same move, one level up (quest map instead of walk mesh).

**Solved navigation quirks we've already paid for** (so a naive "move_to +
interact" wrapper is not enough — also the answer to "what hard problems are
already solved"):

1. **Stale-path re-issue.** `Path.Stop` alone is insufficient — an in-flight
   `SimpleMove` pathfind completes *after* the stop and re-issues a fresh path
   ("I move her away from the wall and she walks right back," 2026-05-31). Fix:
   call `Nav.PathfindCancelAll` **first**, then `Path.Stop`.
2. **Reachability across navmesh components.** `NearestPointReachable` can return
   a point that's reachable but on a *different navmesh island* (target floats
   above geometry; nearest ground is the floor below). We treat a point more than
   ~half the Y-extent from the target as unreachable (e.g. Baderon upstairs at the
   Drowning Wench while the body is in Bulwark Hall).
3. **Fail-closed vs fail-open.** Movement fails *closed* (return false, log once)
   if vnavmesh is absent; reachability fails *open* (show the entity rather than
   hide it). The defensive posture for wrapping any borrowed limb.

---

## Part 3 — The synthesis: how egi knows where to go

Three layers, each from its right source:

| Layer | Source | Gives |
|---|---|---|
| *Which* quests are active, objective index, completion flags | **QuestManager via FCS** (our Task 13) | ground truth from the game itself |
| The *spatial choreography* per quest (coords, NPC DataId, interaction type) | **Questionable `QuestPaths` JSON** (oracle) | the "where / who" that turns a vague objective string into a navigable target |
| Persistent *intent* (current goal, what I've learned, plan) | **nightjar knowledge base** (CPP's lesson) | survives compaction; the agent's own mind |
| Navigate / read / choose | **egi's own** `move_to` · `interact` · AddonTalk · `menu_select` | the body and the choices stay egi's |

Together: *"MSQ objective 2 of 4: speak with N'delika → NPC DataId 1006, territory
129 (x, y)"* → egi walks there itself, reads her out, picks the option. No
greeter-trap, full story preserved. CPP had to infer that target from a
screenshot; we read it from ground truth and still make every move consciously.

---

## Part 4 — Open research items (build-time lookups, not architecture blockers)

celty's call (2026-06-08): the direction (Model B — oracle, not driver) is
settled; these are "read the source when we build," not decisions.

- [ ] **Questionable IPC surface** — does `Questionable.IpcTest` expose a
  read-only "current step / next objective / target coords / target NPC"? If yes,
  IPC may beat parsing the JSON ourselves for *live* state (JSON still wins for
  the *whole-MSQ map*). Gate-name strings live in that project.
- [ ] **`QuestPaths` JSON schema** — exact field names. `QuestPaths.JsonValidator`
  + `Questionable.Model` define it. Confirm it's readable post any future
  relicense of the *original* (PunishXIV is AGPL today).
- [ ] **Lifestream IPC** — gate names + signatures for aethernet/teleport +
  completion signal. `NightmareXIV/Lifestream`.
- [ ] **AGPL-3.0 boundary** — celty's risk decision on data-read vs assembly-link
  vs network-copyleft reach (see 2a note).
- [ ] **TextAdvance** — almost certainly *not* needed under Model B (it's a
  decision-owner). Note its IPC only if we ever want a narrow, egi-gated assist.

*Next concrete steps when we build: (1) the nightjar knowledge-base tool pair
(`egi_update_objectives`), (2) a `QuestPaths` JSON reader as a perception input,
(3) wire it to Task 13's QuestManager read. Borrow Lifestream as a travel
capability when cross-zone questing starts.*
