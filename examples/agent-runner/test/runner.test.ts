import { afterEach, describe, expect, it } from "vitest";
import {
  EgiClient,
  MockEgiServer,
  type Driver,
  type Mode,
  type EgiCommand,
} from "@egi/client";
import { Runner } from "../src/runner.js";
import { CommandDispatcher } from "../src/dispatcher.js";
import { ScriptedDecider, lastUserText, type DecideRequest, type ScriptedTurn } from "../src/decider.js";
import { Journal } from "../src/journal.js";

// ---- helpers ---------------------------------------------------------------

const delay = (ms: number) => new Promise((r) => setTimeout(r, ms));

async function waitFor(cond: () => boolean, ms = 3000): Promise<void> {
  const start = Date.now();
  while (!cond()) {
    if (Date.now() - start > ms) throw new Error("waitFor timed out");
    await delay(10);
  }
}

interface Harness {
  server: MockEgiServer;
  runner: Runner;
  received: EgiCommand[];
  settled: () => number;
  stop: () => Promise<void>;
}

const teardowns: Array<() => Promise<void>> = [];
afterEach(async () => {
  while (teardowns.length) await teardowns.pop()!();
});

async function setup(opts: {
  driver?: Driver;
  mode?: Mode;
  idleMs?: number;
  autoAck?: boolean;
  script: (req: DecideRequest, turn: number) => ScriptedTurn;
}): Promise<Harness> {
  const server = new MockEgiServer({ port: 0, driver: opts.driver ?? "egi", mode: opts.mode ?? "solo" });
  const port = await server.start();

  const received: EgiCommand[] = [];
  server.on("command", (c) => received.push(c));
  if (opts.autoAck ?? true) {
    server.on("command", (c) => {
      server.emitEvent({ type: "command_ack", commandId: c.id, status: "accepted" });
      setTimeout(() => server.emitEvent({ type: "command_ack", commandId: c.id, status: "completed", data: null }), 5);
    });
  }

  const bridge = new EgiClient({ url: `ws://127.0.0.1:${port}` });
  const runner = new Runner({
    bridge,
    decider: new ScriptedDecider(opts.script),
    journal: new Journal({ stdout: false }),
    goal: "test goal",
    idleMs: opts.idleMs ?? 0,
    maxTurns: 40,
    commandTimeoutMs: 1000,
  });

  let settledCount = 0;
  runner.on("settled", () => settledCount++);

  const stop = async () => {
    await runner.stop();
    await server.stop();
  };
  teardowns.push(stop);
  return { server, runner, received, settled: () => settledCount, stop };
}

// ---- tests -----------------------------------------------------------------

describe("CommandDispatcher", () => {
  it("resolves a dispatch only on the terminal ack (accepted is interim)", async () => {
    const server = new MockEgiServer({ port: 0 });
    const port = await server.start();
    const client = new EgiClient({ url: `ws://127.0.0.1:${port}` });
    await client.connect();
    teardowns.push(async () => {
      await client.close();
      await server.stop();
    });

    server.on("command", (c) => {
      server.emitEvent({ type: "command_ack", commandId: c.id, status: "accepted" });
      setTimeout(() => server.emitEvent({ type: "command_ack", commandId: c.id, status: "completed", detail: "done", data: null }), 15);
    });

    const dispatcher = new CommandDispatcher(client);
    client.on("command_ack", (a) => dispatcher.handleAck(a));

    const ack = await dispatcher.dispatch({ type: "emote", emote: "wave", target: null });
    expect(ack.status).toBe("completed");
    expect(ack.detail).toBe("done");
  });

  it("fails closed on timeout instead of hanging", async () => {
    const server = new MockEgiServer({ port: 0 });
    const port = await server.start();
    const client = new EgiClient({ url: `ws://127.0.0.1:${port}` });
    await client.connect();
    teardowns.push(async () => {
      await client.close();
      await server.stop();
    });

    // Server never acks. Dispatcher should resolve with a synthetic failure.
    const dispatcher = new CommandDispatcher(client, 80);
    client.on("command_ack", (a) => dispatcher.handleAck(a));
    const ack = await dispatcher.dispatch({ type: "stop" });
    expect(ack.status).toBe("failed");
    expect(ack.code).toBe("ack_timeout");
  });
});

describe("Runner loop", () => {
  it("reads a dialogue choice and answers with menu_select", async () => {
    const { server, runner, received } = await setup({
      script: (req) =>
        /^\s*\d+:\s/m.test(lastUserText(req))
          ? { text: "I'll answer.", tools: [{ name: "menu_select", input: { index: 1 } }] }
          : { text: "…" },
    });
    await runner.start();
    await waitFor(() => runner.historyLength > 0); // welcome turn underway

    server.emitEvent({
      type: "dialogue",
      scene: "x",
      lines: [{ speaker: "NPC", text: "well?" }],
      options: [
        { index: 0, text: "yes" },
        { index: 1, text: "no" },
      ],
    });

    await waitFor(() => received.some((c) => c.type === "menu_select"));
    const sel = received.find((c) => c.type === "menu_select") as Extract<EgiCommand, { type: "menu_select" }>;
    expect(sel.index).toBe(1);
  });

  it("offers initiative when the world goes quiet (re-decided, not a loop)", async () => {
    const { runner, received } = await setup({
      idleMs: 120,
      script: (req) =>
        /world is quiet/.test(lastUserText(req))
          ? { text: "looking around", tools: [{ name: "emote", input: { emote: "lookout" } }] }
          : { text: "just arrived" },
    });
    await runner.start();
    await waitFor(() => received.some((c) => c.type === "emote"), 4000);
    expect(received.some((c) => c.type === "emote")).toBe(true);
  });

  it("does not offer initiative while the body is busy (cutscene), and resumes when free", async () => {
    const { server, runner, received } = await setup({
      idleMs: 150,
      script: (req) =>
        /world is quiet/.test(lastUserText(req))
          ? { text: "looking around", tools: [{ name: "emote", input: { emote: "lookout" } }] }
          : { text: "watching" },
    });
    await runner.start();
    server.emitEvent({ type: "activity", busy: true, kind: "cutscene" });
    await delay(450); // well past idleMs — but busy is not idle, so no initiative
    expect(received.some((c) => c.type === "emote")).toBe(false);

    server.emitEvent({ type: "activity", busy: false, kind: null }); // the scene ends
    await waitFor(() => received.some((c) => c.type === "emote"), 4000);
    expect(received.some((c) => c.type === "emote")).toBe(true);
  });

  it("suspends write commands while a human holds the wheel, and resumes after", async () => {
    const { server, runner, received } = await setup({
      driver: "human",
      script: (req) =>
        /human_driving/.test(lastUserText(req))
          ? { text: "I'll wait, then. I can still watch." }
          : { text: "reaching out", tools: [{ name: "emote", input: { emote: "wave" } }] },
    });
    await runner.start();

    // Welcome turn: the agent attempts an emote, but it's a write and the human
    // holds the wheel — it must be suspended client-side, never reaching the server.
    await waitFor(() => runner.currentDriver === "human" && runner.historyLength >= 2);
    await delay(80);
    expect(received.filter((c) => c.type === "emote").length).toBe(0);

    // Hand the wheel back — now the same attempt should go through.
    server.setDriver("egi");
    await waitFor(() => received.some((c) => c.type === "emote"), 4000);
    expect(runner.currentDriver).toBe("egi");
  });

  it("never sends a combat command — there is no tool for it", async () => {
    // Even a decider that tries to act 'attack' produces an unknown_tool result,
    // not a command on the wire. The surface is non-Turing-complete wrt combat.
    const { runner, received } = await setup({
      script: (req) =>
        /unknown|no such/i.test(lastUserText(req))
          ? { text: "…of course. I can't fight." }
          : { text: "(panicking)", tools: [{ name: "attack", input: { target: "rat" } }] },
    });
    await runner.start();
    await waitFor(() => runner.historyLength >= 3); // welcome turn ran the tool loop
    await delay(60);
    expect(received.length).toBe(0);
  });
});
