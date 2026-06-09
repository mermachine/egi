/**
 * Build the egi MCP server around an EgiClient. Transport-agnostic: the caller
 * connects whatever transport fits —
 *   - stdio (standalone; Claude Code spawns it) — see main.ts
 *   - HTTP/SSE (hosted in another process, e.g. nightjar's daemon, sharing the
 *     channel's EgiClient so perception + action ride one socket)
 *
 * The client is injected, never constructed here — that's what lets the same
 * socket be shared with a perception consumer (single-inhabitant).
 */

import { Server } from "@modelcontextprotocol/sdk/server/index.js";
import { CallToolRequestSchema, ListToolsRequestSchema } from "@modelcontextprotocol/sdk/types.js";
import type { EgiClient } from "@egi/client";
import { CommandDispatcher, CONNECT, EGI_TOOLS, LIFECYCLE_TOOLS, LOOK_AROUND, STATUS, describeAck, toolToCommand } from "./egi.js";
import { PerceptionCache } from "./perception.js";

export interface EgiMcpServerOptions {
  /** The egi client (injected; shared with the perception consumer when paired). */
  client: EgiClient;
  name?: string;
  version?: string;
  commandTimeoutMs?: number;
  /**
   * Optional observer fired for each tool call the agent makes. Lets a host
   * (e.g. nightjar's daemon) surface in-game actions to a presence/console
   * stream — the agent's actions are otherwise invisible to it, since they
   * happen inside the agent harness's own tool loop. `ack` is the terminal
   * command acknowledgement for action tools; absent for cache-served reads
   * like `egi_look_around`. Never throws into the request path.
   */
  onToolCall?: (info: { name: string; args: Record<string, unknown>; ack?: unknown }) => void;
}

export interface EgiMcpServerHandle {
  server: Server;
  dispatcher: CommandDispatcher;
  perception: PerceptionCache;
}

export function createEgiMcpServer(opts: EgiMcpServerOptions): EgiMcpServerHandle {
  const { client } = opts;
  const dispatcher = new CommandDispatcher(client, opts.commandTimeoutMs ?? 120_000);
  const perception = new PerceptionCache(client);

  // Terminal acks resolve in-flight dispatches; a dropped socket fails them closed.
  client.on("command_ack", (ack) => dispatcher.handleAck(ack));
  client.on("disconnected", () => dispatcher.cancelAll("disconnected", "the egi bridge dropped"));

  const server = new Server(
    { name: opts.name ?? "egi", version: opts.version ?? "0.1.0" },
    { capabilities: { tools: {} } },
  );

  server.setRequestHandler(ListToolsRequestSchema, async () => ({
    tools: [...EGI_TOOLS, ...LIFECYCLE_TOOLS],
  }));

  server.setRequestHandler(CallToolRequestSchema, async (req) => {
    const name = req.params.name;
    const args = (req.params.arguments ?? {}) as Record<string, unknown>;

    // Connection lifecycle, served locally — these manage the socket itself, so
    // they must work while disconnected (egi_connect especially).
    if (name === STATUS) {
      notifyToolCall({ name, args });
      return { content: [{ type: "text" as const, text: describeStatus(client) }] };
    }
    if (name === CONNECT) {
      const text = await connectBody(client);
      notifyToolCall({ name, args });
      return { content: [{ type: "text" as const, text }] };
    }

    // Spatial perception, served locally from the cache — the spawn-blindness fix.
    if (name === LOOK_AROUND) {
      notifyToolCall({ name, args });
      return { content: [{ type: "text" as const, text: perception.summary() }] };
    }

    const draft = toolToCommand(name, args);
    if (!draft) {
      return { content: [{ type: "text" as const, text: `Unknown tool: ${name}` }], isError: true };
    }
    if (!client.isConnected) {
      return {
        content: [{ type: "text" as const, text: "No body to act through right now — the egi bridge is unreachable." }],
        isError: true,
      };
    }

    const ack = await dispatcher.dispatch(draft);
    notifyToolCall({ name, args, ack });
    return {
      content: [{ type: "text" as const, text: describeAck(ack) }],
      isError: ack.status === "rejected" || ack.status === "failed",
    };
  });

  // Fire the observer without ever letting it disturb the request path.
  function notifyToolCall(info: { name: string; args: Record<string, unknown>; ack?: unknown }): void {
    if (!opts.onToolCall) return;
    try {
      opts.onToolCall(info);
    } catch {
      // an observer must not break the agent's action
    }
  }

  return { server, dispatcher, perception };
}

/**
 * Render the agent's embodiment state as tool-result text — "do I have a body,
 * and who am I?" Surroundings (zone, who's nearby) are egi_look_around's job.
 */
function describeStatus(client: EgiClient): string {
  if (!client.isConnected) {
    return "You don't have a body right now — not connected to the egi bridge. Call egi_connect to try to enter the game (it needs the game running with the plugin loaded).";
  }
  const c = client.character;
  if (!c) return "Connected to the egi bridge, but no character has arrived yet.";
  return `You're in-game as ${c.name} — ${c.job} Lv${c.level}, ${c.world} · ${c.dataCenter}. Use egi_look_around to see where you are and who's nearby.`;
}

/**
 * Open a body on the agent's own initiative. Reports plainly if already
 * connected, attempts a connect otherwise, and never throws — success or the
 * reason-why-not comes back as readable text the model can act on. (The client's
 * handshake-failure cleanup is what lets this be retried after a miss.)
 */
async function connectBody(client: EgiClient): Promise<string> {
  if (client.isConnected) {
    const c = client.character;
    return c
      ? `Already connected — you're ${c.name} on ${c.world}. (egi_look_around to orient.)`
      : "Already connected to the egi bridge.";
  }
  try {
    const c = (await client.connect()).character;
    return `Connected. You're ${c.name} — ${c.job} Lv${c.level}, ${c.world} · ${c.dataCenter}. Use egi_look_around to take in your surroundings.`;
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err);
    return `Couldn't reach your body — the egi bridge isn't answering (${msg}). The game or plugin may be offline; try again once it's up.`;
  }
}
