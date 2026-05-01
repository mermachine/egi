# @egi/client

TypeScript client for the [egi](../README.md) protocol. Lets an agent
framework connect to the egi Dalamud plugin (or its mock) over a localhost
websocket, receive events, and send commands.

## Install

(Not published yet. Until then, consume by relative path or local install.)

```bash
npm install
npm run build
```

## Quickstart — against the mock

```ts
import { EgiClient, MockEgiServer } from "@egi/client";

const server = new MockEgiServer({ port: 7654, secret: "dev-secret" });
await server.start();

const client = new EgiClient({
  url: "ws://127.0.0.1:7654",
  secret: "dev-secret",
});

client.on("dialogue", (e) => {
  console.log(`${e.speaker}: ${e.text}`);
});
client.on("zone_change", (e) => {
  console.log(`entered ${e.to}`);
});

await client.connect();

// emit some fake events from the mock side
server.simulateZoneChange("Limsa Lominsa Lower Decks", 129);
server.simulateNpcGreeting("Baderon", "Welcome to Limsa, friend.");

// send a command
await client.send({ type: "emote", emote: "wave" });
```

## API

### `EgiClient`

Connection lifecycle:

```ts
new EgiClient({ url, secret?, protocolVersion?, handshakeTimeoutMs? });

await client.connect();   // resolves with the WelcomeEvent
await client.send(cmd);   // returns the assigned command id
await client.close();
```

Listeners are typed per event type:

```ts
client.on("event", (e) => ...);          // any event
client.on("connected", (welcome) => ...);
client.on("disconnected", ({ code, reason }) => ...);
client.on("error", (err) => ...);

// Per-event-type listeners receive the narrowed type:
client.on("dialogue", (e) => e.speaker);   // typed as DialogueEvent
client.on("chat", (e) => e.channel);       // typed as ChatEvent
```

### `MockEgiServer`

In-process mock for development and testing. Uses an ephemeral port when
`port: 0` is passed (recommended for tests).

```ts
const server = new MockEgiServer({ port: 0, secret: "dev" });
const port = await server.start();   // resolves with the bound port

server.emitEvent({ type: "dialogue", speaker: "Tataru", text: "..." });
server.simulateNpcGreeting("Tataru", "Welcome back!");
server.simulateZoneChange("Ul'dah - Steps of Nald", 130);
server.simulateCombatStart();

server.on("command", (cmd) => console.log("agent did", cmd));

await server.stop();
```

The mock follows the same single-inhabitant rule as the real plugin:
a second connecting client kicks the prior connection.

## Tests

```bash
npm test
```

End-to-end tests in `test/integration.test.ts` spin up the mock and
exercise the full handshake + event/command round trip.

## Status

This client is part of the `egi` design phase. The protocol may shift
before the first real plugin implementation; treat the API as 0.x.
