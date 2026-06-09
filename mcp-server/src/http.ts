/**
 * HTTP hosting for the egi MCP server — the transport the in-process pairing
 * uses. When nightjar's daemon holds the shared EgiClient (perception via the
 * FfxivChannel), it calls this to expose the egi action tools over localhost
 * HTTP so the Claude Code adapter can reach them — perception + action over one
 * socket, no second egi connection.
 *
 * Uses MCP's Streamable HTTP transport. Single persistent server (so the
 * perception cache + dispatcher keep their state across requests).
 */

import { createServer, type Server as HttpServer, type ServerResponse } from "node:http";
import { randomUUID } from "node:crypto";
import { StreamableHTTPServerTransport } from "@modelcontextprotocol/sdk/server/streamableHttp.js";
import type { EgiClient } from "@egi/client";
import { createEgiMcpServer } from "./server.js";
import type { Notebook } from "./notebook.js";

export interface HttpMcpOptions {
  /** The shared egi client (perception consumer holds the same instance). */
  client: EgiClient;
  /** Port to bind. 0 = ephemeral (the handle reports the real port). Default 7766. */
  port?: number;
  /** Bind host. Default 127.0.0.1 (localhost-only — never expose this). */
  host?: string;
  /** HTTP path the MCP endpoint lives at. Default /mcp. */
  path?: string;
  /** Optional observer fired for each tool call — see EgiMcpServerOptions.onToolCall.
   *  Lets the hosting process mirror the agent's in-game actions to a console stream. */
  onToolCall?: (info: { name: string; args: Record<string, unknown>; ack?: unknown }) => void;
  /** The agent's persistent notebook — see EgiMcpServerOptions.notebook. Inject a
   *  file-backed one to make objectives/progress/knowledge survive restarts. */
  notebook?: Notebook;
}

export interface HttpMcpHandle {
  /** The URL to put in the host's MCP config (e.g. .claude/settings.json). */
  url: string;
  port: number;
  close(): Promise<void>;
}

export async function startHttpMcpServer(opts: HttpMcpOptions): Promise<HttpMcpHandle> {
  const host = opts.host ?? "127.0.0.1";
  const path = opts.path ?? "/mcp";

  const { server } = createEgiMcpServer({ client: opts.client, onToolCall: opts.onToolCall, notebook: opts.notebook });
  const transport = new StreamableHTTPServerTransport({ sessionIdGenerator: () => randomUUID() });
  await server.connect(transport);

  const httpServer: HttpServer = createServer((req, res) => {
    const url = new URL(req.url ?? "/", `http://${host}`);
    if (url.pathname !== path) {
      res.writeHead(404, { "content-type": "application/json" });
      res.end(JSON.stringify({ jsonrpc: "2.0", error: { code: -32601, message: "not found" }, id: null }));
      return;
    }
    if (req.method === "POST") {
      let body = "";
      req.on("data", (c) => (body += c));
      req.on("end", () => {
        let parsed: unknown;
        try {
          parsed = body ? JSON.parse(body) : undefined;
        } catch {
          parsed = undefined;
        }
        transport.handleRequest(req, res, parsed).catch(() => safeError(res));
      });
      req.on("error", () => safeError(res));
    } else {
      // GET opens the SSE notification stream; DELETE ends the session.
      transport.handleRequest(req, res).catch(() => safeError(res));
    }
  });

  const port = await new Promise<number>((resolve) => {
    httpServer.listen(opts.port ?? 7766, host, () => {
      const addr = httpServer.address();
      resolve(typeof addr === "object" && addr ? addr.port : (opts.port ?? 7766));
    });
  });

  return {
    url: `http://${host}:${port}${path}`,
    port,
    close: async () => {
      await transport.close().catch(() => {});
      await new Promise<void>((r) => httpServer.close(() => r()));
    },
  };
}

function safeError(res: ServerResponse): void {
  if (!res.headersSent) {
    res.writeHead(500, { "content-type": "application/json" });
    res.end(JSON.stringify({ jsonrpc: "2.0", error: { code: -32603, message: "internal error" }, id: null }));
  }
}
