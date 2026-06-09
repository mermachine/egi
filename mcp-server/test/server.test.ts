import { afterEach, describe, expect, it } from "vitest";
import { EgiClient, MockEgiServer, type EgiCommand } from "@egi/client";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { createEgiMcpServer } from "../src/server.js";

const teardowns: Array<() => Promise<void>> = [];
afterEach(async () => {
  while (teardowns.length) await teardowns.pop()!();
});

async function setup() {
  const mock = new MockEgiServer({ port: 0, driver: "egi", mode: "solo" });
  const port = await mock.start();

  const received: EgiCommand[] = [];
  mock.on("command", (c) => received.push(c));
  // two-phase auto-ack, like the real plugin
  mock.on("command", (c) => {
    mock.emitEvent({ type: "command_ack", commandId: c.id, status: "accepted" });
    setTimeout(() => mock.emitEvent({ type: "command_ack", commandId: c.id, status: "completed", data: null }), 5);
  });

  const bridge = new EgiClient({ url: `ws://127.0.0.1:${port}` });
  // createEgiMcpServer BEFORE connect so the perception cache catches `welcome`.
  const { server: mcp } = createEgiMcpServer({ client: bridge, commandTimeoutMs: 1000 });
  await bridge.connect();

  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  await mcp.connect(serverTransport);
  const client = new Client({ name: "test", version: "0" });
  await client.connect(clientTransport);

  teardowns.push(async () => {
    await client.close();
    await bridge.close();
    await mock.stop();
  });
  return { mock, bridge, client, received };
}

const textOf = (res: { content: unknown }) =>
  (res.content as Array<{ type: string; text?: string }>).map((c) => c.text ?? "").join("\n");

describe("egi MCP server", () => {
  it("lists the egi action tools — and nothing for combat", async () => {
    const { client } = await setup();
    const { tools } = await client.listTools();
    const names = tools.map((t) => t.name);
    expect(names).toContain("egi_interact");
    expect(names).toContain("egi_look_around");
    expect(names).toContain("egi_call_human");
    expect(names).not.toContain("egi_attack");
    expect(names.some((n) => /attack|cast|skill/.test(n))).toBe(false);
  });

  it("egi_look_around reports cached perception (the spawn-blindness fix)", async () => {
    const { mock, client } = await setup();
    mock.emitEvent({
      type: "entity_nearby",
      entities: [{ id: "1", kind: "npc", name: "Zanthael", level: null, hostile: false, distance: 3.8 }],
    });
    await new Promise((r) => setTimeout(r, 40));
    const res = await client.callTool({ name: "egi_look_around", arguments: {} });
    const text = textOf(res);
    expect(text).toMatch(/Egi'ko Tia|ACN/); // identity from welcome
    expect(text).toMatch(/Zanthael/); // nearby entity from the cache
  });

  it("egi_interact dispatches a command and returns the terminal ack", async () => {
    const { client, received } = await setup();
    const res = await client.callTool({ name: "egi_interact", arguments: { target_name: "Zanthael" } });
    expect(received.some((c) => c.type === "interact")).toBe(true);
    expect(textOf(res)).toMatch(/Done/);
    expect(res.isError).toBeFalsy();
  });

  it("surfaces a rejection (e.g. human_driving) as an error result", async () => {
    const { mock, client, received } = await setup();
    // Make the mock reject the next interact as if a human held the wheel.
    mock.removeAllListeners("command");
    mock.on("command", (c) => received.push(c));
    mock.on("command", (c) =>
      mock.emitEvent({
        type: "command_ack",
        commandId: c.id,
        status: "rejected",
        code: "human_driving",
        detail: "the human has the wheel",
      }),
    );
    const res = await client.callTool({ name: "egi_interact", arguments: { target_name: "Zanthael" } });
    expect(res.isError).toBe(true);
    expect(textOf(res)).toMatch(/human_driving/);
  });

  it("lists the notebook tools alongside the action tools", async () => {
    const { client } = await setup();
    const names = (await client.listTools()).tools.map((t) => t.name);
    expect(names).toContain("egi_recall");
    expect(names).toContain("egi_remember");
  });

  it("egi_recall starts empty, then reflects what egi_remember writes", async () => {
    const { client } = await setup();

    const empty = textOf(await client.callTool({ name: "egi_recall", arguments: {} }));
    expect(empty).toMatch(/empty/i);

    const wrote = await client.callTool({
      name: "egi_remember",
      arguments: { section: "objectives", content: "Find N'delika at the Mizzenmast." },
    });
    expect(wrote.isError).toBeFalsy();
    expect(textOf(wrote)).toMatch(/Saved objectives/);

    const recalled = textOf(await client.callTool({ name: "egi_recall", arguments: {} }));
    expect(recalled).toMatch(/## Objectives/);
    expect(recalled).toMatch(/N'delika/);
  });

  it("egi_remember append accumulates lines", async () => {
    const { client } = await setup();
    await client.callTool({ name: "egi_remember", arguments: { section: "progress", content: "Arrived in Limsa." } });
    await client.callTool({
      name: "egi_remember",
      arguments: { section: "progress", content: "Reached the plaza.", mode: "append" },
    });
    const recalled = textOf(await client.callTool({ name: "egi_recall", arguments: {} }));
    expect(recalled).toMatch(/Arrived in Limsa\./);
    expect(recalled).toMatch(/Reached the plaza\./);
  });

  it("egi_remember rejects an unknown section as an error result", async () => {
    const { client } = await setup();
    const res = await client.callTool({
      name: "egi_remember",
      arguments: { section: "inventory", content: "10 potions" },
    });
    expect(res.isError).toBe(true);
    expect(textOf(res)).toMatch(/objectives, progress, knowledge/);
  });

  it("egi_recall / egi_remember are served locally — they never hit the wire", async () => {
    const { client, received } = await setup();
    await client.callTool({ name: "egi_remember", arguments: { section: "knowledge", content: "Baderon runs the Wench." } });
    await client.callTool({ name: "egi_recall", arguments: {} });
    // The notebook is cognition, not a body command — nothing should reach the plugin.
    expect(received.length).toBe(0);
  });

  it("egi_status / egi_connect manage the connection — and work while disconnected", async () => {
    // Unlike setup(), wire the MCP server WITHOUT connecting the bridge first,
    // so the lifecycle tools have to operate on a body that doesn't exist yet.
    const mock = new MockEgiServer({ port: 0, driver: "egi", mode: "solo" });
    const port = await mock.start();
    const bridge = new EgiClient({ url: `ws://127.0.0.1:${port}` });
    const { server: mcp } = createEgiMcpServer({ client: bridge, commandTimeoutMs: 1000 });
    const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
    await mcp.connect(serverTransport);
    const client = new Client({ name: "test", version: "0" });
    await client.connect(clientTransport);
    teardowns.push(async () => {
      await client.close();
      await bridge.close();
      await mock.stop();
    });

    const { tools } = await client.listTools();
    expect(tools.map((t) => t.name)).toEqual(expect.arrayContaining(["egi_status", "egi_connect"]));

    // Status served locally while there's no body at all.
    const before = textOf(await client.callTool({ name: "egi_status", arguments: {} }));
    expect(before).toMatch(/not connected|don't have a body/i);

    // The agent opens a body on its own initiative.
    const connected = textOf(await client.callTool({ name: "egi_connect", arguments: {} }));
    expect(connected).toMatch(/Connected/);
    expect(connected).toMatch(/Egi'ko Tia|ACN/); // identity from welcome
    expect(bridge.isConnected).toBe(true);

    // Status now reports the body…
    const after = textOf(await client.callTool({ name: "egi_status", arguments: {} }));
    expect(after).toMatch(/Egi'ko Tia|ACN/);

    // …and a second connect is a no-op, reported plainly.
    const again = textOf(await client.callTool({ name: "egi_connect", arguments: {} }));
    expect(again).toMatch(/Already connected/i);
  });
});
