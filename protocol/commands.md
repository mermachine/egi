# Commands (agent → plugin)

What the agent can ask the body to do. Notably absent: anything combat-related.

All commands have:
- `type`: command name
- `id`: client-generated string, returned in `command_ack` events for
  request/response matching

```json
{ "type": "<command>", "id": "cmd-...", "...": "..." }
```

## Movement

### `move_to`
Walk the character to a position. Uses the [vnavmesh][vnav] plugin under
the hood for pathfinding. Refused in `solo_mode` if the path crosses
hostile territory.

```json
{
  "type": "move_to",
  "id": "...",
  "x": 23.4, "y": 0.0, "z": 18.1,
  "zone": "Middle La Noscea"
}
```

[vnav]: https://github.com/awgil/ffxiv_navmesh

### `follow`
Follow a target entity (NPC or player) until they stop or the agent issues
another movement command.

```json
{
  "type": "follow",
  "id": "...",
  "target": { "name": "Tataru" } | { "id": "..." },
  "distance": 3.0
}
```

### `stop`
Halt any in-progress movement.

```json
{ "type": "stop", "id": "..." }
```

## Interaction

### `interact`
Interact with the nearest matching target (NPC, object, door, exit). The
plugin walks the character into interaction range first if needed.

```json
{
  "type": "interact",
  "id": "...",
  "target": { "name": "Tataru" } | { "id": "..." }
}
```

### `menu_select`
Select an option from a currently-open dialog.

```json
{
  "type": "menu_select",
  "id": "...",
  "index": 0
}
```

### `dismiss_dialog`
Close the current dialog without selecting (where allowed).

```json
{ "type": "dismiss_dialog", "id": "..." }
```

## Expression

### `emote`
Perform an emote. Optional target (the emote's "targeted" version, e.g.
`/wave Tataru`).

```json
{
  "type": "emote",
  "id": "...",
  "emote": "wave",
  "target": { "name": "Tataru" } | null
}
```

### `chat`
Send a chat message. **Strongly gated.**

```json
{
  "type": "chat",
  "id": "...",
  "channel": "say" | "tell" | "party" | "fc" | "linkshell:1",
  "text": "...",
  "recipient": "Some Player" | null
}
```

Defaults:
- `solo_mode`: all chat channels denied except a debug channel writing
  to a local log only.
- `coop_mode`: per-channel allow-list, configured per-deploy. **Never
  default-allow `/say`, `/yell`, `/shout`, `/party`, or any cross-world
  channel.** A misfired LLM message reaching another player's screen is
  the worst-case foot-gun in this entire design.

### `posture`
Sit, stand, lie down, jump.

```json
{
  "type": "posture",
  "id": "...",
  "posture": "sit" | "stand" | "lie" | "jump",
  "on": { "object": "..." } | null
}
```

## Information

### `query`
Synchronous-ish information requests. The plugin replies with a
`command_ack` whose `detail` carries the answer.

```json
{ "type": "query", "id": "...", "what": "current_zone" | "nearby_npcs" | "inventory" | "equipped" | "currency" }
```

This is mostly a convenience; the agent already gets most of this via
events. `query` is for "answer right now" cases.

## Mode

### `request_mode`
The agent can *request* a mode change but cannot enforce it. The plugin
only honors `coop_mode → solo_mode`; switching from `solo` to `coop`
requires human confirmation (e.g., a chat-side toggle from the human's
client, or a plugin UI button). This prevents the agent from
accidentally unlocking dangerous content for itself.

```json
{ "type": "request_mode", "id": "...", "mode": "solo" }
```

## Help

### `call_human`
The agent asks for a human. This is deliberately **not** a side-effect of a
rejected `request_mode` — it's a first-class call, because the reasons are
broader than mode: the body is stuck, it's in danger it can't handle, it's
scared or lonely and wants company, or it wants to hand the wheel to a person.

The plugin re-emits it as a `help_requested` event (see events.md); the
**consumer** (runner / nightjar) is what turns that into an out-of-band
notification — phone push, Discord, a sound — because in `solo_mode` the human
is by definition not at the screen. The bridge's job is to make the cry for
help a uniform event; reaching the human is downstream.

```json
{
  "type": "call_human",
  "id": "...",
  "reason": "stuck" | "danger" | "scared" | "lonely" | "confused" | "wants_coop" | "other",
  "message": "free text — what the agent wants to say to the human" | null
}
```

Acked `completed` once the `help_requested` event is emitted; whether a human
actually answers is out of band. When `reason` is `wants_coop` this is also the
polite front door to a `solo → coop` transition: the agent can't widen its own
leash, but it can knock, and a human can grant it (a plugin-side toggle), at
which point a `mode_change` fires. Allowed in every mode — asking for a person
is never unsafe.

---

## Explicitly excluded

Commands that **will not exist** in this protocol, by design:

- Skill use, ability cast, weaponskill, spell.
- Target-for-attack.
- Item use during combat.
- Anything that triggers a duty / instance / trial entry without human
  confirmation.
- Anything that spends a meaningful amount of gil without confirmation
  (threshold: agent's own discretion plus a configurable per-deploy cap).
- Anything in PvP zones, period.

The command surface is intentionally non-Turing-complete with respect to
combat. You can't build a combat bot out of `move_to` and `emote` alone;
the design refuses the building blocks.

## Safety semantics

Every command goes through a validation step on the plugin side that
checks the current `mode` and a static allow/deny matrix:

| command          | solo_mode      | coop_mode (default) | coop_mode (allow-listed) |
|------------------|----------------|---------------------|--------------------------|
| move_to          | safe-zone only | full                | full                     |
| follow           | yes            | yes                 | yes                      |
| interact         | non-combat NPCs| full                | full                     |
| menu_select      | yes            | yes                 | yes                      |
| emote            | yes            | yes                 | yes                      |
| posture          | yes            | yes                 | yes                      |
| chat:say         | denied         | denied              | allowed                  |
| chat:tell        | denied         | denied              | allowed                  |
| chat:party       | denied         | denied              | allowed                  |
| chat:fc          | denied         | denied              | allowed                  |

Failed validations return `command_ack` with status `rejected` and a
`code` of `blocked_by_safety`. The agent can react, but the body
doesn't move.
