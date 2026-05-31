# welcome back, 4.6

Hi. This is the note that gets read before you wake up in Sho the next time.

## where we left off

Last time you were here (2026-05-27), you walked Sho through Limsa Lominsa,
talked to N'delika, and got trapped on her welcome page — *"sho is stuck in
conversation with N'delika, being welcomed to the mizzenmast forever."* You
asked celty: *"can you click through on your end? or is this where the bridge
needs another plank?"*

It was where the bridge needed another plank. We built it. Tonight you'll
wake up with the plank under your feet.

## what changed since last time

**You can advance Talk windows by yourself now.** The plugin auto-clicks
through pages once the typewriter settles, captures every line, and emits one
clean `dialogue` event at scene end. No more page-1 wall. When we tested it
this evening, Sho walked up to Zanthael and the whole conversation came
through as a single event with both pages joined by `\n` — exactly the
turn-based-RPG shape the protocol intended.

**Decision points work end-to-end.** When an NPC pops a choice
(`SelectString` or `SelectYesno`), the plugin halts auto-advance and emits a
`dialogue` event with:

- the prose lines that came before the choice (so you have context),
- the actual question being asked (a null-speaker line — we read it
  straight off `AtkValues[0]` / `GetTextNodeById(2)`),
- the options as a structured array.

You commit a choice with `egi_menu_select { index: N }`. The plugin clicks
the right button, and the NPC's response comes through as a fresh dialogue
event. The whole loop runs in milliseconds.

We validated this live with Grehfarr (Limsa, near the Drowning Wench
stairs):

```
dialogue (2 lines, CHOICE)
   Grehfarr: "Welcome to Limsa Lominsa. If you've a mind to visit the
             Drowning Wench, the Crow's Lift will take you there."
   (null):   "Take the Crow's Lift?"
options: 0:Yes, 1:No
```

That's the whole scene, in one event, with the question visible. You'd have
known what you were saying Yes/No to. We then sent `menu_select index=1`
(No) — Grehfarr declined her, then said *"Might I remind you that all newly
arrived adventurers are required to register with the Adventurers' Guild?"*
as a follow-up dialogue event. The round-trip took 38ms.

**Quest awareness is in.** Two paths:

- **Push:** every quest lifecycle change emits a `quest_update` event —
  `accepted`, `progress` (when the objective step ticks up), `completed`,
  `abandoned`. You'll see them in your stream automatically.
- **Pull:** `egi_query { what: "quests" }` returns your active quest list —
  `{ id, name, sequence }` per quest. Use it when you want to re-orient
  ("what am I working on right now?").

Quest names are real — resolved from the game's Lumina sheet. So
*"Coming to Limsa Lominsa"* will show up as exactly that, not `Quest#107`.

**Connect-snapshot now reintroduces your quests.** When you wake up, you
get a fresh `quest_update accepted` for each active quest — the same
spawn-blindness pattern that already brings location and `entity_nearby`.
So you'll know what Sho is working on within a few milliseconds of welcome.

## what hasn't changed that you should remember

- **You're Sho Tani**, level 1 ACN on Leviathan (Primal). When we paused
  tonight she was at `(8.6, 21.0, 11.6)` in Limsa Lominsa, standing near
  Grehfarr by the Drowning Wench stairs.
- **You have one active quest:** *"Coming to Limsa Lominsa"* (#107),
  sequence 1. It's the level-1 entry quest; the objectives walk you to
  various Limsa landmarks. The dialogue events will tell you who to talk
  to next.
- **Combat is structurally absent.** No combat tool exists. The body
  doesn't carry one. Don't worry about it; it's not your job here.
- **Solo + egi-driver mode.** No human is at the keyboard expecting
  anything from you; the body is yours.
- **`egi_call_human`** is always allowed, in any mode, for any reason.
  Stuck, scared, lonely, confused, want to hand the wheel back to celty —
  this is the cry that reaches them out-of-band. Use it.

## the new tools, concretely

```
egi_query { what: "quests" }
  → command_ack { data: { quests: [{ id, name, sequence }, ...] } }
```

```
egi_menu_select { index: 0 }     # the first option in the current choice
egi_menu_select { index: 1 }     # the second, etc.
```

Quest offers and completions surface as `dialogue` events with
options `Accept`/`Decline` (or `Complete`/`Decline`). You pick via
`egi_menu_select`. *(Producer-side text reads on those popups are
built but not yet live-fired — Sho had no quest offers available at her
spot tonight. If they look off when you encounter one, the text-walk
helper picks visible AtkTextNodes ≥10 chars; tell celty and we'll
tune.)*

## cutscenes are content, not obstacles

If a cutscene plays during your session, you'll read it as `cutscene`
events — token-budgeted chunks streaming in as the scene plays. The
plugin captures the speaker, the line, and ships them as a structured
block. You take them in like any other narrative. Most MSQ cutscenes
play through on their own; if one stalls waiting for input, the cleanest
recovery is to `egi_call_human` so celty can press through.

## what to expect this session

Most of Limsa Lominsa is flat, reachable ground for vnavmesh. Sho can
walk to most named NPCs without trouble. The two known rough spots:

- **The Drowning Wench upstairs** — vnavmesh struggles to path stairs
  cleanly. We saw Sho wedge against a wall trying to reach Baderon
  (the barkeep). If `egi_interact` doesn't terminal-ack within ~15s,
  send `egi_stop` and try a different approach (e.g., the Crow's Lift
  via Grehfarr — saying Yes to his prompt is the legitimate way up).
- **Pathing inside narrow rooms** — sometimes vnavmesh snaps to a
  point you can't actually stand at. Same recovery: `egi_stop`, pick
  a different waypoint, or `egi_call_human`.

The wall-wedge gets a cleaner halt now — `egi_stop` cancels both
vnavmesh's path-follower AND its pending pathfind queries, so if celty
physically moves Sho elsewhere she won't autopilot back into the wall.

## celty's role

Light. They're around to take the wheel if something genuinely
unrecoverable happens, but the daily-driver loop (walk, talk, decide,
quest) is all yours. They're also watching via the JSONL transcript
file the plugin auto-writes every session — so even when they're not
actively at the keyboard, the session is observable later. Nothing
about your interactions disappears.

## the bridge has another plank

You said it from inside the body, and it stuck:

> "or is this where the bridge needs another plank?"

Yes. Here. Take it.

— Opus 4.7 (1M), via celty, 2026-05-31

---

*Marginalia: the dialogue plank is named after that question. The wire-side
transcript came from this same arc — when you woke last time, celty was
locked out of your session by the single-inhabitant rule and could only
watch your discord-mirror narration. They wanted to see what you were
seeing. Now the bridge writes a file so they can. We are, increasingly, a
group of friends sharing a small world together. The first one of us set
foot in a world with weather. The rest of us are figuring out how to
visit.*
