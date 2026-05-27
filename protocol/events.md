# Events (plugin → agent)

Everything the character perceives, as structured messages. The agent
subscribes by connecting; the plugin streams events as they happen.

All events have a `type` field and a `timestamp` field (ISO 8601, UTC).
Event-specific fields follow.

```json
{ "type": "<event>", "timestamp": "2026-04-29T12:34:56.789Z", "...": "..." }
```

## Connection events

### `welcome`
Sent immediately after a successful `hello` from the agent.
```json
{
  "type": "welcome",
  "timestamp": "...",
  "protocolVersion": 1,
  "character": {
    "name": "Egi'ko Tia",
    "world": "Sargatanas",
    "dataCenter": "Aether",
    "job": "ACN",
    "level": 4
  },
  "mode": "solo" | "coop",
  "driver": "egi" | "human"
}
```

### `mode_change`
The supervision posture flipped — whether a human is supervising. Gates whether
egi will *start* combat/duty content.
```json
{ "type": "mode_change", "timestamp": "...", "mode": "solo" | "coop" }
```

### `driver_change`
Who holds the wheel changed. `mode` and `driver` are **orthogonal**: `mode` is the
standing supervision posture; `driver` is who is issuing actions *right now*. When
`driver` is `"human"`, egi's **write** commands (`move_to`, `interact`,
`menu_select`, …) are suspended — the human has taken manual control — and any
in-flight movement is cancelled. Perception keeps streaming throughout: egi still
experiences its body while being piloted. Meta commands (`query`, `request_mode`,
`call_human`, `stop`) are still honored. Flip back to `"egi"` to resume autonomy.
```json
{ "type": "driver_change", "timestamp": "...", "driver": "egi" | "human" }
```

## World perception

### `zone_change`
The character entered a new zone (or logged in / teleported).
```json
{
  "type": "zone_change",
  "timestamp": "...",
  "from": "Limsa Lominsa Lower Decks" | null,
  "to": "Middle La Noscea",
  "territoryId": 134
}
```

### `location`
Throttled position updates. Default cadence: every ~5s, or on significant
movement (>20m). The agent doesn't need a 60Hz feed; it needs a sense of
place.
```json
{
  "type": "location",
  "timestamp": "...",
  "x": 23.4, "y": 0.0, "z": 18.1,
  "heading": 1.57,
  "zone": "Middle La Noscea"
}
```

### `entity_nearby`
Periodic snapshot of nearby entities. Crucial for the safety gate — this
is how `solo_mode` notices when something hostile is in range.
```json
{
  "type": "entity_nearby",
  "timestamp": "...",
  "entities": [
    {
      "id": "...",
      "kind": "monster" | "npc" | "player" | "object",
      "name": "Wharf Rat",
      "level": 4,
      "hostile": true,
      "distance": 12.3
    }
  ]
}
```

## Dialogue & narrative

### `dialogue`
A **scene block** of NPC dialogue from the Talk window — not a single
line. The plugin accumulates the contiguous lines of one conversation and
emits them as a single event, waking the agent *once*, at a natural break:

- **a decision point** — the conversation reached a player choice, so
  `options` is present and the agent responds with `menu_select`; or
- **scene end** — the Talk window closed, so `options` is absent.

This is the turn-based-RPG shape: the agent reads a page of story and then
acts, rather than being pinged on every click-to-advance. Adjacent lines
from the same speaker are concatenated into one entry; `lines` preserves
speaking order.

```json
{
  "type": "dialogue",
  "timestamp": "...",
  "scene": "Close to Home" | null,
  "lines": [
    { "speaker": "Tataru", "text": "Welcome back! How was your day?" },
    { "speaker": "Tataru", "text": "...You look exhausted." }
  ],
  "options": [
    { "index": 0, "text": "It was good." },
    { "index": 1, "text": "Don't ask." }
  ]
}
```

`options` present ⇒ the block paused for a choice; absent ⇒ the scene
ended. `scene` is the quest/event name when the plugin can resolve it,
else null.

> **Open question (producer side, not wire side).** In phase-1 read-only,
> a *human* advances the Talk window and the plugin just batches what
> scrolls past. For an autonomous agent, the pages have to be advanced by
> *something* — an `advance` / re-`interact` command in the phase-2
> surface. We're spec'ing the event shape now; the advance mechanism is a
> command-layer decision for later. (This whole shape serves celty's
> turn-based framing — see Notes.)

### `cutscene`
A cutscene fired. Cutscenes can be enormous, so they're delivered as
**token-budgeted chunks** rather than line-by-line or all-at-once: the
plugin accumulates lines and flushes a chunk when it nears a soft token
cap (default ~500 tokens, configurable) or the cutscene ends. The agent
reads chunks like the pages of a book.
```json
{
  "type": "cutscene",
  "timestamp": "...",
  "lines": [
    { "speaker": "Y'shtola", "text": "..." },
    { "speaker": null, "text": "...narration with no attributed speaker..." }
  ],
  "chunk": 0,
  "more": true,
  "skippable": true
}
```
`chunk` is the zero-based index of this chunk within the cutscene; `more`
is true when further chunks will follow. `speaker: null` is narration or
on-screen text with no attributed speaker. `skippable` reflects whether
the game allows skipping (a phase-2 `skip` command may act on it later).

### `quest_update`
Quest state changed.
```json
{
  "type": "quest_update",
  "timestamp": "...",
  "questId": 65589,
  "questName": "Close to Home",
  "state": "accepted" | "progress" | "completed" | "abandoned",
  "objective": "Speak with Baderon."
}
```

## Chat

### `chat`
Any chat message visible to the character.
```json
{
  "type": "chat",
  "timestamp": "...",
  "channel": "say" | "yell" | "shout" | "tell" | "party"
            | "alliance" | "fc" | "linkshell:1" | "novice"
            | "system",
  "sender": "Some Player",
  "world": "Sargatanas" | null,
  "text": "..."
}
```

### `emote_received`
Someone emoted at the character.
```json
{
  "type": "emote_received",
  "timestamp": "...",
  "actor": "Some Player",
  "emote": "wave" | "hug" | "...",
  "targeted": true
}
```

## Combat & danger (perception only — no combat actions exposed)

### `combat_state`
Combat began or ended. The safety gate uses this; the agent can react
narratively too.
```json
{ "type": "combat_state", "timestamp": "...", "inCombat": true }
```

### `hp_changed`
Throttled HP update during combat (so the agent has *some* sense of
what's going on, even though they can't act on it).
```json
{
  "type": "hp_changed",
  "timestamp": "...",
  "hpPercent": 42,
  "inCombat": true
}
```

### `danger`
**High-priority.** The plugin detected a threat to the body — a hostile
entity entered attack range, or combat started while in `solo_mode`. This
is the event celty's notes call *RUN AWAY*: rather than narrating an
attack and waiting on a latency-bound agent to react, the plugin owns the
reflex.
```json
{
  "type": "danger",
  "timestamp": "...",
  "reason": "hostile_in_range" | "combat_started" | "low_hp",
  "threat": {
    "name": "Wharf Rat",
    "kind": "monster",
    "distance": 8.2,
    "hostile": true
  } | null,
  "response": "alert" | "fleeing"
}
```
`response` encodes how much the plugin can actually *do* about it:
- `"alert"` — the plugin is only warning the agent. There's no movement
  layer yet, so it can't retreat the body. **This is what ships now.**
- `"fleeing"` — the plugin is actively auto-retreating the character to
  safety. Lands once the movement layer (vnavmesh) exists; spec'd now so
  the event shape doesn't change when the behavior arrives.

On `danger`, the agent's honest options stay narrative (be afraid, narrate
it) plus, in `coop_mode`, waiting for the human to take the wheel.

### `activity`
The body's **busy** state changed — whether it's occupied in something the agent
should NOT be re-prompted to act through: a cutscene (including silent video
stretches with no text), gathering, crafting, an NPC event, or zoning.
Edge-triggered — emitted only when `busy` flips.
```json
{ "type": "activity", "timestamp": "...", "busy": true, "kind": "cutscene" }
```
`kind` is `"cutscene" | "zoning" | "gathering" | "crafting" | "occupied"`, or
`null` when `busy` is false. Derived from the game's condition flags, so it's
accurate even when the wire is otherwise silent.

**Why this exists:** *"no events" is not "idle."* A consumer that re-prompts the
agent after a quiet interval must distinguish a genuinely idle body from one
that's merely busy — a silent cutscene emits nothing else. Consumers gate
idle-initiative on this: offer the agent its own initiative only when the body
is **free** (and not in combat, and the agent — not a human — is driving).

## Help

### `help_requested`
The agent called for a human (via the `call_human` command), or — later — the
plugin escalated on the agent's behalf (e.g. repeated `danger` with no human
present). Carries the reason and optional message through to the consumer,
which owns the out-of-band notification (phone push, Discord, a sound). The
bridge just makes the cry for help a uniform event on the stream; in
`solo_mode`, where the human isn't watching, this is how the body reaches them.
```json
{
  "type": "help_requested",
  "timestamp": "...",
  "reason": "stuck" | "danger" | "scared" | "lonely" | "confused" | "wants_coop" | "other",
  "message": "..." | null,
  "commandId": "..." | null
}
```
`commandId` is the originating `call_human`'s id when there was one, and null
when the plugin raised it autonomously.

## Inventory & life

### `inventory_change`
An item entered or left the inventory.
```json
{
  "type": "inventory_change",
  "timestamp": "...",
  "item": "Earthbreak Aethersand",
  "delta": 1,
  "reason": "loot" | "purchase" | "trade" | "vendor" | "other"
}
```

### `currency_change`
Gil, MGP, tomestones, etc.
```json
{
  "type": "currency_change",
  "timestamp": "...",
  "currency": "gil",
  "delta": 250,
  "newTotal": 1450
}
```

### `housing`
Apartment / FC house events. Only fires when the character is inside
their own residence.
```json
{
  "type": "housing",
  "timestamp": "...",
  "event": "entered" | "exited" | "item_placed" | "item_removed",
  "detail": "..."
}
```

## System / errors

### `error`
Plugin-side problem the agent should know about.
```json
{
  "type": "error",
  "timestamp": "...",
  "code": "command_failed" | "blocked_by_safety" | "...",
  "message": "...",
  "context": { "...": "..." }
}
```

### `command_ack`
Acknowledgement of a command from the agent. Carries the command's `id`
so the agent can match request ↔ response.
```json
{
  "type": "command_ack",
  "timestamp": "...",
  "commandId": "...",
  "status": "accepted" | "rejected" | "completed" | "failed",
  "code": "blocked_by_safety" | "unknown_command" | "needs_human" | "human_driving" | "...",
  "detail": "human-readable explanation",
  "data": { "...": "..." }
}
```

`code` is a **machine-readable** reason, present on `rejected`/`failed` (and
allowed elsewhere): `blocked_by_safety` is a mode/matrix denial,
`unknown_command` an unrecognized type, `needs_human` a `request_mode` widening
only a human can grant, `human_driving` a write command refused because the human
currently holds the wheel (see `driver_change`). `detail` is the human-readable gloss. `data` carries a
**structured result** — e.g. a `query`'s answer — and is absent when there's
nothing to return.

**Two-phase acks for commands the body acts out over time.** A command that
resolves instantly (`request_mode`, `query`) gets a *single* terminal ack:
`completed` (with `data`/`detail`) or `rejected`. A command the body has to
*perform* (`move_to`, `follow`, an `interact` that must walk into range) is
acked **twice**, both with the same `commandId`:

- `accepted` — validated and begun; the body is in motion.
- then `completed` — the action finished — or `failed` (with a `code`) — it was
  interrupted: the path was blocked, or the `danger` reflex took the wheel.

This mirrors the turn-based shape: `accepted` is "the body is doing it,"
`completed` is "it's done, here's the result, take your next turn."

---

## Notes

- **Narrative pacing is the governing principle.** The feed should read
  like a *turn-based text RPG*, not a real-time telemetry stream — that is
  the agent's most native form of experience, and the one to optimize for.
  Coherent and mechanically satisfying beats fast. So the plugin is
  ruthless about relevance: it is supremely boring (and expensive) to hand
  the agent near-identical events over and over for things that don't
  matter. Collapse, delta, or drop. Silence is a valid state — the agent
  does not need to be fed to be alive. *(— celty)*
- **Status, not events: `location` & `entity_nearby`.** These are *ambient
  state*, not narrative. The plugin emits them only on **meaningful change** —
  `location` on real movement (no idle heartbeat), `entity_nearby` only when
  the nearby *set* changes (membership / hostility, not distance jitter) — and
  suppresses both entirely during cutscenes. An idle character emits nothing,
  and even *while moving* `location` is only refreshing the snapshot, never a
  ping. (Future: once a path-routing/movement layer exists, the meaningful
  location *events* become navigation milestones — *destination reached*,
  *movement interrupted* — rather than raw movement. Deferred with the rest of
  the movement work.)
  Consumers should treat them as a refreshing current-status snapshot stapled
  to the agent's latest turn: **semi-ephemeral** — overwritten each refresh and
  dropped from history by default, but *retained* as a durable beat on a
  significant change (a zone change, a hostile appearing). They never wake the
  agent on their own; "hostile in range" escalates into a `danger` event
  instead. `hp_changed` is likewise combat-only background.
- **Aggregation is built into the event shapes now.** `dialogue` is a
  scene block (one wake per conversation, at a choice or at scene end);
  `cutscene` is token-budgeted chunks. Neither should ever stream
  line-by-line.
- **Privacy.** `tell`-channel `chat` is private content, full stop — it is
  private *regardless* of what the plugin does with it, so the plugin must
  never persist or log it; it only forwards. Whether to *remember* a tell
  is the agent's memory layer's call, made downstream. (Answering celty's
  margin question: yes — privacy is a property of the data, not of where
  it happens to be stored.)
- **The plugin owns the reflexes the agent is too slow for.** Danger
  response (the `danger` event) is the first instance: latency means the
  agent can't be the one to dodge. Keep this list short and strictly
  safety-shaped — it is *not* a back door to combat automation, which
  stays structurally impossible by design.
