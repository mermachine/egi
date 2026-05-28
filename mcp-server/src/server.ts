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
import { CommandDispatcher, EGI_TOOLS, LOOK_AROUND, describeAck, toolToCommand } from "./egi.js";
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

  server.setRequestHandler(ListToolsRequestSchema, async () => ({ tools: EGI_TOOLS }));

  server.setRequestHandler(CallToolRequestSchema, async (req) => {
    const name = req.params.name;
    const args = (req.params.arguments ?? {}) as Record<string, unknown>;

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
