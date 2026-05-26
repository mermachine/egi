import { afterEach, describe, expect, it } from "vitest";
import { EgiClient, MockEgiServer, type EgiCommand } from "@egi/client";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import { startHttpMcpServer } from "../src/http.js";

const teardowns: Array<() => Promise<void>> = [];
afterEach(async () => {
  while (teardowns.length) await teardowns.pop()!();
});

// The real shape of the nightjar pairing: one EgiClient, perception consumer
// would hold it too; here we just host the MCP over HTTP and drive it with a
// real MCP client over the wire — proving the transport plumbing end to end.
async function setup() {
  const mock = new MockEgiServer({ port: 0, driver: "egi", mode: "solo" });
  const egiPort = await mock.start();
  const received: EgiCommand[] = [];
  mock.on("command", (c) => received.push(c));
  mock.on("command", (c) => {
    mock.emitEvent({ type: "command_ack", commandId: c.id, status: "accepted" });
    setTimeout(() => mock.emitEvent({ type: "command_ack", commandId: c.id, status: "completed", data: null }), 5);
  });

  const bridge = new EgiClient({ url: `ws://127.0.0.1:${egiPort}` });
  const handle = await startHttpMcpServer({ client: bridge, port: 0 });
  await bridge.connect();

  const transport = new StreamableHTTPClientTransport(new URL(handle.url));
  const client = new Client({ name: "test", version: "0" });
  await client.connect(transport);

  teardowns.push(async () => {
    await client.close();
    await handle.close();
    await bridge.close();
    await mock.stop();
  });
  return { mock, client, received, handle };
}

const textOf = (res: { content: unknown }) =>
  (res.content as Array<{ type: string; text?: string }>).map((c) => c.text ?? "").join("\n");

describe("egi MCP server over HTTP", () => {
  it("serves the tool list over the wire", async () => {
    const { client } = await setup();
    const { tools } = await client.listTools();
    expect(tools.map((t) => t.name)).toContain("egi_interact");
    expect(tools.map((t) => t.name)).toContain("egi_look_around");
  });

  it("dispatches a command over HTTP and returns the terminal ack", async () => {
    const { client, received } = await setup();
    const res = await client.callTool({ name: "egi_interact", arguments: { target_name: "Zanthael" } });
    expect(received.some((c) => c.type === "interact")).toBe(true);
    expect(textOf(res)).toMatch(/Done/);
  });
});
