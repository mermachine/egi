# egi wire protocol

The contract between the Dalamud plugin (game side) and the agent client.

## Transport

- **Localhost websocket**, TCP. Default port `7654`.
- **JSON** message frames, one logical message per frame.
- **Plugin acts as server** (it owns the game process; the agent reconnects).
- **Single client per session** — the plugin accepts one agent connection at
  a time. If a second agent connects, the older connection is closed (with
  a `replaced` close reason). This keeps the model simple: one body, one
  inhabitant.

## Auth

A shared secret string, configured on both sides. The agent presents it as
the first message after connect:

```json
{ "type": "hello", "secret": "...", "protocolVersion": 1 }
```

The plugin replies with a `welcome` event (see events.md) on accept, or
closes with reason `unauthorized` on reject.

For purely-localhost usage the secret can be empty and auth disabled, but
the option is there for setups where the websocket gets exposed beyond
loopback (Tailscale, SSH tunnel, etc.).

## Versioning

Protocol version is an integer that bumps on breaking changes. The plugin
and client negotiate the highest mutually-supported version in the
`hello`/`welcome` exchange. Major redesigns get a new version; additive
fields (new optional event fields, new event types the client can ignore)
do not.

## Message shape

All messages are JSON objects with at least a `type` field:

```json
{ "type": "<message-type>", "...": "..." }
```

See [events.md](./events.md) for events (plugin → agent) and
[commands.md](./commands.md) for commands (agent → plugin).

## Schemas

Once the markdown specs stabilize, JSON Schema files in `schemas/` become
the canonical machine-readable definition; TypeScript and (eventually)
Python types are generated from them.

Until then, the markdown is canonical and the schemas are aspirational.
