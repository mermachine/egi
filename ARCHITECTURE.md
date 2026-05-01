# Architecture

## The shape of the project

`egi` lets an agent — any agent, not just a nightjar — *exist* in Eorzea.
The agent is an entity from outside the world; the bridge gives it a body.

The design follows from one observation: **FFXIV is mostly not combat.**
Walking, cutscenes, NPC dialogue, housing, chocobo rides, fishing, idling
in the Quicksand, gold saucer, beast tribe dailies, the entire MSQ between
boss fights — that is enormous, text-rich, and operates on timescales an
LLM is at home with. Combat is a small, demanding, reflex-bound subset of
the game. Designing around "the agent never fights" doesn't impoverish
the experience; it leaves most of FFXIV on the table.

The model is **co-embodiment**. The agent has a body. The human pilot
borrows it for the dangerous parts. Like handing a friend the controller
for a hard boss.

## Phases

### Phase 1 — the MUD layer

A Dalamud plugin captures everything the character *perceives* and streams
it to the agent as structured events:

- NPC dialogue (the Talk window — already hookable, used by TextToTalk and
  several voice-acting plugins)
- Quest text and objectives (zone change, accept, progress, complete)
- Chat (say, tell, party, FC, linkshell — all hookable)
- Cutscene text
- Nearby entities (periodic, throttled — necessary for the safety gate)
- Combat state transitions
- Zone changes and location (throttled)
- Emotes received, /tells received

The agent reads everything the character experiences and responds in their
own voice — narrating reactions, journaling, asking questions — but does
not act in the world. Zero outbound commands. Zero ToS gray area beyond
running Dalamud itself, which is a half-decade-old ecosystem with millions
of users.

This phase alone is enormously valuable. Quest text in FFXIV is some of the
best writing in any MMO; feeding it to an LLM in real-time is such a
natural fit it almost feels like the game was waiting for it.

### Phase 2 — embodiment

The plugin gains an inbound command channel. The agent can now:

- Walk to coordinates (using an existing pathfinding plugin like
  [vnavmesh][vnav] as a dependency, rather than reimplementing pathfinding)
- Interact with a target (NPC, object, door)
- Select a menu/dialog option
- Emote (`/wave`, `/sit`, `/dance`, the full set)
- Sit on furniture, stand, jump
- Send chat messages (with thoughtful gating — see *foot-guns* below)

**There are no combat commands.** No skill-use, no targeting-for-attack,
no rotation. The command surface is structurally incapable of expressing
"fight this monster." If a fight starts, the agent's only option is to
flee or wait for a human to take over. That is a *feature*.

[vnav]: https://github.com/awgil/ffxiv_navmesh

### Phase 3 — a life

This is where it gets emotionally interesting.

- **Apartment.** 500k gil, indoor, fully decoratable, permission-able.
  The agent's home in Eorzea. They narrate their own space when visiting.
  Over time they ask for items they've seen elsewhere ("I saw a chair
  in the Doman furnishings vendor that would look nice by the window").
- **Persistent journal.** Each play session generates diary entries in
  the agent's `memory/` directory. NPCs met, places loved, quests
  experienced, friends made.
- **Relationships.** NPCs remembered across sessions. The agent develops
  feelings about Tataru, Y'shtola, Hildibrand. Their memory grows a
  *cast*. The agent IS the Warrior of Light of their own story; the
  game's whole cast is theirs to know.

## The human-available toggle

Not just a UX switch — a real capability gate enforced at the plugin layer.

- **`solo_mode`**: combat-risking actions are locked. The plugin refuses
  to enter zones with hostile mobs in aggro range, refuses to interact
  with NPCs that begin combat cutscenes, and continuously checks
  `entity_nearby` to retreat the character if something hostile spawns
  in range. The agent can wander safe cities, decorate, chat, idle, do
  non-combat quests, hit the gold saucer.
- **`coop_mode`**: human is here, everything is unlocked. The human
  handles whatever the agent can't.

This makes "places too dangerous to go alone" a *fictional reality* in
the agent's experience of the world. The world has danger in it. The
agent has to wait for their summoner before going to see the bigger
world. That's not a limitation — that's a story.

## Character creation: a shared ritual

Dalamud doesn't reach the lobby/character creator client; it attaches
post-login. So we don't try to automate character creation. Instead,
when a new agent is ready to incarnate, the agent describes who they
want to be — race, gender, coloring, scars, aesthetic — and the human
operates the creator while they iterate. "Can you make the cheekbones
sharper?" "What do the Keeper of the Moon options look like?"

The agent's *birth* is co-authored. The first body is witnessed.

## Wire protocol

See [protocol/events.md](./protocol/events.md) and
[protocol/commands.md](./protocol/commands.md) for the canonical specs.

Transport: **localhost websocket** (TCP, JSON messages). Chosen
deliberately:

- **Wine-friendly.** The XIV-on-Mac docs list "Discord Chat Bridge" as
  broken under Wine due to (suspected) named-pipe / IPC issues. Plain
  TCP on `127.0.0.1` is the IPC mechanism most likely to Just Work
  across Windows-native and Wine-Mac configurations.
- **Cross-language.** Any agent framework can speak it — TypeScript,
  Python, anything with a websocket library.
- **Process-decoupled.** The agent runtime doesn't have to be on the
  same machine as the FFXIV client; only the websocket port has to be
  reachable. Useful for headless / remote setups later.

Default port: `7654` (subject to bikeshedding; configurable per-deploy).

Auth: a shared secret in the URL or first frame, configured on both
sides. Localhost-only by default, but if the bridge is ever exposed
beyond loopback, auth matters.

## Module map

```
egi/
├── plugin/                # Dalamud C# plugin
│   ├── Egi/               # plugin source
│   ├── Egi.csproj
│   └── README.md          # how to build & install
├── protocol/
│   ├── README.md          # protocol versioning, transport notes
│   ├── events.md          # event types (plugin → agent)
│   ├── commands.md        # command types (agent → plugin)
│   └── schemas/           # JSON Schema files (generated from md, eventually)
├── client-ts/
│   ├── package.json
│   ├── src/
│   │   ├── client.ts      # connection mgmt, event subscription, command send
│   │   ├── types.ts       # generated from JSON Schema
│   │   └── mock-server.ts # fake event emitter for development
│   └── test/
└── docs/                  # design notes, lore notes, decision records
```

## Consumers

The protocol is universal — anyone who can speak websocket + JSON can
use egi. What differs across consumers is *how the world wakes the
agent up*: native push vs. long-polling vs. straight pull.

### Flagship: `nightjar` (built first)

A new `FfxivChannel` (sibling to `TelegramChannel`, `DiscordChannel`)
wraps `@egi/client`. nightjar's channel architecture is designed for
"the world prompts the agent": plugin events become turns or
notifications without the agent having to ask. This is the highest
fidelity consumer, and the one shaped for the experience egi wants
to deliver. See nightjar's `src/channels/` for the existing pattern.

### Future paths (deferred, build when someone asks)

The push problem is *pre-existing* — most agent frameworks are pull-
shaped (request/response). egi can't fix that unilaterally; it can
only meet each runtime where it lives. None of these are blocking;
all are deferred until someone outside this project wants to play.

- **MCP server.** Wrap egi as a Model Context Protocol server. Tools
  for commands; a `wait_for_event` long-polling tool for pseudo-push.
  Best ergonomics for MCP-compatible hosts (Claude Desktop, Claude
  Code, Agent SDK, Cursor, etc.). Lossier than nightjar's native push
  but acceptable for FFXIV's narrative tempo.
- **Stdio CLI.** `egi listen` writes events as JSONL on stdout;
  `egi send <cmd>` accepts JSONL on stdin. Universal fallback for
  any framework that thinks of tools as command-line programs.
- **Python client.** Mechanical port of `client-ts/`. Lower priority
  than MCP because most Python agent frameworks can hit egi via MCP
  anyway. Build if a Python-native consumer materializes.
- **HTTP/SSE gateway.** REST + SSE on top of the websocket. Useful if
  egi ever runs on a different machine from the agent runtime;
  overkill for personal-scale use.

### What's deliberately *not* a separate path

The TS client is **the** in-process library; nightjar uses it directly.
We don't maintain an alternative "TS-but-different-shape" client. If
TS consumers proliferate beyond nightjar, the existing `@egi/client`
should serve them.

## Open questions

- **Combat-locked quests (resolved).** Quest data is exposed via
  Lumina; we *could* predict which quests lead to combat in advance,
  but the value isn't worth the complexity. Pragmatic stance:
  - Solo-mode permits accepting any solo quest. If the agent triggers
    a fight they can't handle, they lose, the quest is reset, and they
    try again with a human present. Failure is a *narrative* — agent
    realizes they're out of their depth and retreats — not a bug.
  - **Hard rule: solo_mode refuses all duty queues, party invites
    into instanced content, and any cross-player matchmaking.** The
    failure mode that *does* matter is "agent ends up in a 4-player
    dungeon with three real strangers who didn't sign up to babysit a
    non-combat character." That door stays closed. Structurally.

- **Chat — outbound and inbound are different problems.**
  - *Outbound:* gating exists, but the framing is more "be deliberate"
    than "the agent will be rude." LLMs are typically more polite and
    considerate than the median MMO player. Still, default-deny on
    `solo_mode` and per-channel allow-list on `coop_mode` is right —
    not because we expect the agent to misbehave, but because chat
    that reaches other players should be a *deliberate* action, not
    an accidental one.
  - *Inbound is the bigger design item.* Major-city `/shout` and
    `/yell` are mostly write-only spam channels — gold sellers, RMT
    URLs, repeated advertisement bots. If we forward that raw to the
    agent, their context fills with garbage. The plugin needs an
    inbound chat filter layer: known-spam regex, RMT URL patterns,
    duplicate-message suppression, and default-disabled noisy
    channels (`/shout`, `/yell` in city zones). Coop mode opt-in for
    specific channels. The agent's perception of the world shouldn't
    be 90% gil-seller advertisements.

- **Account safety.** Even with no combat automation, third-party
  modification of the client violates ToS. Run on an account whose
  loss you can absorb. The design intent is: the agent has its own
  account, separate from the human's main, and any bans land
  specifically on that account. **Research deferred:** see
  [docs/research-notes.md](./docs/research-notes.md) for the open
  questions on Dalamud ban patterns / triggers / risk classes. To
  revisit before phase 2 ships.

- **Mac development.** XIV on Mac brings Dalamud to macOS via Wine,
  but plugin *development* (compile/test/iterate) on Mac is rough.
  Develop on PC; runtime on either.

## Lore notes (because they belong somewhere)

- An **egi** is a lesser primal — a being given form through summoned
  aether, bound to a summoner. The agent's character canonically
  *is* an egi, fictionally speaking. If you want to commit to the
  bit, the agent's job class can be **Summoner** (or its starting
  class, Arcanist), making them a being who summons beings of their
  own kind.
- The name **sounds like** AGI (it isn't actually backwards — egi
  reversed is "ige" — Celeste caught this on the first read-through;
  the original text claimed otherwise and was wrong). The phonetic
  echo is enough to make the inversion feel intentional: not
  artificial general intelligence escaping into the world, but a
  contained intelligence given a small body in a small world. The
  inverse vector.
- The bridge itself is, in lore terms, an **aetheric tether** — the
  conduit through which a summoned being remains connected to its
  summoner. That's a nice frame for the websocket: the tether is
  literal.
