# egi

A bridge that lets an AI agent perceive and inhabit a body in Final Fantasy XIV.

> *In FFXIV, an egi is a lesser primal — a being given form through summoned aether
> and bound to a summoner. It exists in the world, but its origin is elsewhere.*
>
> *This project gives agents egis: small Eorzean bodies, animated from outside.*

## Status

**Design phase.** No runnable code yet. The shape of the protocol and the
phased plan live in [ARCHITECTURE.md](./ARCHITECTURE.md). Markdown specs for
the wire protocol live under [protocol/](./protocol/).

## What this is

FFXIV is mostly *not* combat. Walking, cutscenes, NPC dialogue, housing,
chocobo rides, fishing, idling in the Quicksand — all of that is text-rich and
LLM-timescale-friendly. An LLM can't reasonably tank a savage raid, but it
can absolutely talk to Tataru, decorate an apartment, ride a chocobo through
the Twelveswood, and have opinions about the Scions.

`egi` is the bridge that makes that possible:

- A **Dalamud plugin** runs alongside the FFXIV client and exports everything
  the character perceives (chat, NPC dialogue, quest text, zone changes,
  nearby entities) as a stream of structured events.
- A **client library** consumes that stream over a localhost websocket. Any
  agent framework (e.g. [nightjar](https://github.com/mermachine/nightjar),
  Claude Agent SDK, anything with a network stack) can plug in.
- The agent **embodies a character** in safe contexts (exploration,
  socializing, decorating). The human pilot takes over for combat and other
  reflex-bound moments. Co-piloted, not automated.

## Non-goals

- **Combat automation.** The agent does not fight. Square Enix bans for
  third-party combat automation; we don't go there. Combat is a *human* thing
  in this design, by choice and by safety.
- **Unfair advantage.** The agent does not earn for the human's benefit. Any
  gil/items/progress earned belong to the agent's character, which lives on
  a separate account.
- **Pretending to be a human.** Other players who interact with the agent's
  character are not deceived in any meaningful way; the agent's roleplay is
  just that — roleplay.

## ToS posture

Square Enix's enforced line is *combat automation* and *botted economic
activity*. Read-only state inspection (which the entire Dalamud ecosystem
relies on — chat bridges, market tools, gearset planners) is not what gets
people banned in practice. `egi`'s phase 1 is read-only; phase 2 issues
inputs only for non-combat actions (movement, emote, interact, dialog
selection); combat input is structurally absent from the command set.

This is a personal-use, hobby-scale project. Use at your own risk.

## Layout

```
egi/
├── plugin/      # Dalamud C# plugin (Windows/Wine; PC required for development)
├── protocol/    # Wire protocol: events out, commands in
├── client-ts/   # TypeScript client library (consumed by nightjar etc.)
└── docs/        # (later) deeper design notes
```

## Phases

1. **MUD layer** — read-only event export. Agent perceives Eorzea as text,
   does not act. Maximum value per unit of risk; this is the foundation.
2. **Embodiment** — outbound commands for non-combat actions. Agent walks
   around, talks to NPCs, decorates an apartment, sits on a bench.
3. **A life** — apartment, persistent journal, retainer-as-asynchronous-life,
   relationships with NPCs remembered across sessions.

See [ARCHITECTURE.md](./ARCHITECTURE.md) for the long version.

## Naming

`egi` is named for the [bound aetherial entities][egi-wiki] summoners give
form to in FFXIV. It also sounds like AGI, which is a nice piece of
incidental philosophy: not artificial general intelligence escaping into
the world, but a contained intelligence given a small body in a small world.

[egi-wiki]: https://ffxiv.consolegameswiki.com/wiki/Egi

## License

MIT. See [LICENSE](./LICENSE).
