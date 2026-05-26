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
});
