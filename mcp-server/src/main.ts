/**
 * Standalone stdio entry — `egi-mcp`. A host (Claude Code) spawns this and
 * connects over stdio; it owns its own EgiClient connection to the bridge.
 *
 * Config: --url / EGI_BRIDGE_URL (default ws://127.0.0.1:7654), --secret /
 * EGI_SECRET. All logging goes to STDERR — stdout is the MCP transport.
 *
 * For the paired-with-nightjar topology, don't use this entry: import
 * createEgiMcpServer({ client }) with the channel's shared client and connect
 * an HTTP transport in-process instead. See src/server.ts.
 */

import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { EgiClient } from "@egi/client";
import { createEgiMcpServer } from "./server.js";
import { Notebook, fileNotebookPersistence } from "./notebook.js";

function arg(flag: string, env: string, fallback: string): string {
  const i = process.argv.indexOf(flag);
  if (i !== -1 && process.argv[i + 1]) return process.argv[i + 1];
  return process.env[env] ?? fallback;
}

const log = (m: string) => process.stderr.write(`[egi-mcp] ${m}\n`);

async function main(): Promise<void> {
  const url = arg("--url", "EGI_BRIDGE_URL", "ws://127.0.0.1:7654");
  const secret = arg("--secret", "EGI_SECRET", "");
  const client = new EgiClient({ url, secret: secret || undefined });

  // A file-backed notebook so the egi's objectives/progress/knowledge survive
  // across runs — the whole point of cognition that outlives a conversation.
  const notebookPath = arg("--notebook", "EGI_NOTEBOOK", "egi-notebook.json");
  const notebook = new Notebook(fileNotebookPersistence(notebookPath));
  log(`notebook: ${notebookPath}`);

  // Attach the perception cache + dispatcher listeners BEFORE connecting, so
  // we don't miss the `welcome` (it's emitted once, at connect).
  const { server } = createEgiMcpServer({ client, notebook });

  let retry: ReturnType<typeof setTimeout> | null = null;
  const scheduleReconnect = () => {
    if (retry) return;
    retry = setTimeout(async () => {
      retry = null;
      try {
        await client.connect();
        log("reconnected");
      } catch {
        scheduleReconnect();
      }
    }, 3_000);
  };
  client.on("disconnected", () => {
    log("disconnected from bridge; reconnecting…");
    scheduleReconnect();
  });

  try {
    await client.connect();
    log(`connected to ${url}`);
  } catch (err) {
    log(`could not reach ${url} (${(err as Error).message}) — serving anyway; will retry, tools report disconnected until then`);
    scheduleReconnect();
  }

  await server.connect(new StdioServerTransport());
  log("ready (stdio)");
}

main().catch((err) => {
  process.stderr.write(`[egi-mcp] fatal: ${err?.stack ?? err}\n`);
  process.exit(1);
});
