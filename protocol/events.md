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
  "mode": "solo" | "coop"
}
```

### `mode_change`
The human-available toggle flipped.
```json
{ "type": "mode_change", "timestamp": "...", "mode": "solo" | "coop" }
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
NPC dialogue line shown in the Talk window.
```json
{
  "type": "dialogue",
  "timestamp": "...",
  "speaker": "Tataru",
  "text": "Welcome back! How was your day?",
  "options": [
    { "index": 0, "text": "It was good." },
    { "index": 1, "text": "Don't ask." }
  ]
}
```
`options` is present only when the player must select a response; absent
otherwise. The agent acts on options via the `menu_select` command.

### `cutscene`
A cutscene fired. Text chunks arrive as they appear on screen.
```json
{
  "type": "cutscene",
  "timestamp": "...",
  "speaker": "Y'shtola" | null,
  "text": "...",
  "skippable": true
}
```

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

## Combat (perception only — no combat actions exposed)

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
  "detail": "..."
}
```

---

## Notes

- **Throttling.** `location`, `entity_nearby`, and `hp_changed` are
  high-frequency in principle; we throttle aggressively at the plugin
  layer (default ~1 event per 2-5 seconds, plus deltas). The agent
  doesn't need a high-rate feed; the agent needs a *narrative-rate* feed.
- **Aggregation.** Long cutscenes can produce a flood of `cutscene`
  events. The plugin should batch contiguous lines from the same
  speaker into one event when possible, with the full text concatenated.
- **Privacy.** `chat` events for `tell` channel may contain
  user-private content. The plugin should never persist these; it
  only forwards them. The agent's memory layer chooses what to
  remember.
