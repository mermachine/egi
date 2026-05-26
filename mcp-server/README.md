# @egi/mcp-server

The **action half** of egi, as a portable MCP server. It exposes egi's command
surface (`egi_move_to`, `egi_interact`, `egi_stop`, `egi_menu_select`,
`egi_emote`, `egi_request_mode`, `egi_call_human`, …) as MCP tools, plus
`egi_look_around` — a perception query that answers "where am I, who's nearby,
what was just said" on demand.

It's the pair to a **perception** consumer (e.g. nightjar's `FfxivChannel`):
the channel reads the world into the agent's context; this server lets the agent
*act*. Both ride **one shared `EgiClient` socket** — egi is single-inhabitant,
so we never open a second connection.

Combat is structurally absent — there is no attack/cast/target tool, by design.
Gating (mode / driver / safety matrix) is the plugin's job; this server just
dispatches and reports the ack (`human_driving`, `blocked_by_safety`,
`not_implemented`, `completed`) back to the model.

## Two ways to run it

**Standalone (stdio).** A host like Claude Code spawns it and it owns its own
connection to the bridge:

```bash
npm install && npm run build
```

```jsonc
// .claude/settings.json
{
  "mcpServers": {
    "egi": {
      "command": "node",
      "args": ["/abs/path/to/egi/mcp-server/dist/main.js"],
      "env": { "EGI_BRIDGE_URL": "ws://127.0.0.1:7654" }
    }
  }
}
```

**Paired / in-process (shared socket).** When a perception consumer already
holds the `EgiClient`, hand the *same* client to the server and connect an HTTP
transport in your process — so perception and action share one socket:

```ts
import { createEgiMcpServer } from "@egi/mcp-server";
const { server } = createEgiMcpServer({ client }); // the channel's EgiClient
// attach BEFORE client.connect() so the perception cache catches `welcome`,
// then connect an HTTP/SSE transport and point the host's MCP config at it.
```

This is the shape that slots into nightjar's "channel ⇄ MCP toolset" switching:
activate the ffxiv channel → make the egi toolset available.

## Verified

`npm test` runs the loop offline against `MockEgiServer` (no game, no host):
tool listing, `egi_look_around` returning cached perception, `egi_interact`
dispatch→terminal-ack, and a `human_driving` rejection surfacing as an error.
