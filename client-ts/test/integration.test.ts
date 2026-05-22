import { afterEach, beforeEach, describe, expect, it } from "vitest";
import WebSocket from "ws";
import {
  ChatEvent,
  DialogueEvent,
  EgiClient,
  EgiCommand,
  MockEgiServer,
  ZoneChangeEvent,
} from "../src/index.js";

describe("EgiClient + MockEgiServer end-to-end", () => {
  let server: MockEgiServer;
  let client: EgiClient;
  let port: number;

  beforeEach(async () => {
    server = new MockEgiServer({ port: 0, secret: "test-secret" });
    port = await server.start();
    client = new EgiClient({
      url: `ws://127.0.0.1:${port}`,
      secret: "test-secret",
    });
  });

  afterEach(async () => {
    await client.close().catch(() => undefined);
    await server.stop().catch(() => undefined);
  });

  it("completes the hello/welcome handshake and exposes character info", async () => {
    const welcome = await client.connect();
    expect(welcome.type).toBe("welcome");
    expect(welcome.character.name).toBe("Egi'ko Tia");
    expect(welcome.protocolVersion).toBe(1);
    expect(client.isConnected).toBe(true);
    expect(client.character?.name).toBe("Egi'ko Tia");
  });

  it("rejects with an authorization error on wrong secret", async () => {
    const badClient = new EgiClient({
      url: `ws://127.0.0.1:${port}`,
      secret: "wrong",
      handshakeTimeoutMs: 1000,
    });
    await expect(badClient.connect()).rejects.toThrow();
  });

  it("forwards events from server to client, both generic and per-type", async () => {
    await client.connect();

    const allEvents: string[] = [];
    const dialogueEvents: DialogueEvent[] = [];
    const zoneEvents: ZoneChangeEvent[] = [];

    client.on("event", (e) => allEvents.push(e.type));
    client.on("dialogue", (e) => dialogueEvents.push(e));
    client.on("zone_change", (e) => zoneEvents.push(e));

    server.simulateZoneChange("Limsa Lominsa Lower Decks", 129);
    server.simulateNpcGreeting("Baderon", "Welcome to Limsa, friend.");
    server.simulateNpcGreeting("Tataru", "How was your trip?");

    await waitUntil(() => dialogueEvents.length === 2 && zoneEvents.length === 1);

    expect(zoneEvents[0]?.to).toBe("Limsa Lominsa Lower Decks");
    expect(dialogueEvents[0]?.lines[0]?.speaker).toBe("Baderon");
    expect(dialogueEvents[1]?.lines[0]?.text).toBe("How was your trip?");
    expect(allEvents).toContain("dialogue");
    expect(allEvents).toContain("zone_change");
  });

  it("forwards commands from client to server with auto-generated id", async () => {
    await client.connect();

    const received: EgiCommand[] = [];
    server.on("command", (cmd) => received.push(cmd));

    const id = await client.send({ type: "emote", emote: "wave" });
    await waitUntil(() => received.length === 1);

    expect(received[0]?.type).toBe("emote");
    expect(received[0]?.id).toBe(id);
    expect(id).toMatch(/^[0-9a-f-]{36}$/);
  });

  it("preserves an explicitly-provided command id", async () => {
    await client.connect();

    const received: EgiCommand[] = [];
    server.on("command", (cmd) => received.push(cmd));

    const id = await client.send({ type: "stop", id: "cmd-stop-1" });
    await waitUntil(() => received.length === 1);

    expect(id).toBe("cmd-stop-1");
    expect(received[0]?.id).toBe("cmd-stop-1");
  });

  it("emits disconnected on server stop", async () => {
    await client.connect();

    let disconnectedCode: number | null = null;
    client.on("disconnected", ({ code }) => {
      disconnectedCode = code;
    });

    await server.stop();
    await waitUntil(() => disconnectedCode !== null);
    expect(disconnectedCode).not.toBeNull();
    expect(client.isConnected).toBe(false);
  });

  it("filters chat by channel via per-event listener", async () => {
    await client.connect();

    const says: ChatEvent[] = [];
    client.on("chat", (e) => {
      if (e.channel === "say") says.push(e);
    });

    server.simulateChat("Random Adventurer", "Hello there!", "say");
    server.simulateChat("Spammer McGee", "BUY GIL CHEAP", "shout");

    await waitUntil(() => says.length === 1, 500);
    expect(says).toHaveLength(1);
    expect(says[0]?.text).toBe("Hello there!");
  });
});

describe("MockEgiServer single-inhabitant rule (issue #1)", () => {
  let server: MockEgiServer;
  let client: EgiClient;
  let port: number;

  beforeEach(async () => {
    server = new MockEgiServer({
      port: 0,
      secret: "test-secret",
      handshakeTimeoutMs: 200,
    });
    port = await server.start();
    client = new EgiClient({
      url: `ws://127.0.0.1:${port}`,
      secret: "test-secret",
    });
    await client.connect();
  });

  afterEach(async () => {
    await client.close().catch(() => undefined);
    await server.stop().catch(() => undefined);
  });

  it("does not kick the active client when a new socket connects and disconnects without hello", async () => {
    let disconnected = false;
    client.on("disconnected", () => {
      disconnected = true;
    });

    // Open a raw socket and immediately close it. Old (buggy) behavior:
    // this would kick `client` the moment the connection event fired.
    const intruder = new WebSocket(`ws://127.0.0.1:${port}`);
    await new Promise<void>((resolve) => intruder.once("open", () => resolve()));
    intruder.close();

    // Give the server time to (incorrectly) react.
    await new Promise((r) => setTimeout(r, 100));

    expect(disconnected).toBe(false);
    expect(client.isConnected).toBe(true);

    // And the active client is still actually receiving events.
    const seen: ZoneChangeEvent[] = [];
    client.on("zone_change", (e) => seen.push(e));
    server.simulateZoneChange("Limsa Lominsa Lower Decks", 129);
    await waitUntil(() => seen.length === 1);
    expect(seen[0]?.to).toBe("Limsa Lominsa Lower Decks");
  });

  it("does not kick the active client when a new socket presents a bad secret", async () => {
    let disconnected = false;
    client.on("disconnected", () => {
      disconnected = true;
    });

    const intruder = new WebSocket(`ws://127.0.0.1:${port}`);
    await new Promise<void>((resolve) => intruder.once("open", () => resolve()));
    intruder.send(JSON.stringify({ type: "hello", secret: "wrong", protocolVersion: 1 }));
    await new Promise<void>((resolve) => intruder.once("close", () => resolve()));

    await new Promise((r) => setTimeout(r, 50));
    expect(disconnected).toBe(false);
    expect(client.isConnected).toBe(true);
  });

  it("does not kick the active client when a new socket times out without sending hello", async () => {
    let disconnected = false;
    client.on("disconnected", () => {
      disconnected = true;
    });

    const intruder = new WebSocket(`ws://127.0.0.1:${port}`);
    await new Promise<void>((resolve) => intruder.once("open", () => resolve()));
    // Sit silently. handshakeTimeoutMs is 200ms in this suite.
    await new Promise<void>((resolve) => intruder.once("close", () => resolve()));

    expect(disconnected).toBe(false);
    expect(client.isConnected).toBe(true);
    intruder.close();
  });

  it("DOES kick the active client when a new socket presents a valid hello (single inhabitant preserved)", async () => {
    let disconnected = false;
    client.on("disconnected", () => {
      disconnected = true;
    });

    const usurper = new EgiClient({
      url: `ws://127.0.0.1:${port}`,
      secret: "test-secret",
    });
    await usurper.connect();

    await waitUntil(() => disconnected);
    expect(disconnected).toBe(true);
    expect(usurper.isConnected).toBe(true);

    await usurper.close();
  });
});

async function waitUntil(predicate: () => boolean, timeoutMs = 2000): Promise<void> {
  const start = Date.now();
  while (!predicate()) {
    if (Date.now() - start > timeoutMs) {
      throw new Error(`waitUntil timed out after ${timeoutMs}ms`);
    }
    await new Promise((r) => setTimeout(r, 10));
  }
}
