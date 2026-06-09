// Public surface of @egi/mcp-server. Import createEgiMcpServer to host the egi
// action tools in your own process (e.g. nightjar's daemon, sharing the
// FfxivChannel's EgiClient over one socket). The stdio entry is main.ts.

export { createEgiMcpServer } from "./server.js";
export type { EgiMcpServerOptions, EgiMcpServerHandle } from "./server.js";

export { startHttpMcpServer } from "./http.js";
export type { HttpMcpOptions, HttpMcpHandle } from "./http.js";

export {
  CommandDispatcher,
  EGI_TOOLS,
  LOOK_AROUND,
  describeAck,
  toolToCommand,
} from "./egi.js";
export type { CommandDraft, McpTool } from "./egi.js";

export { PerceptionCache } from "./perception.js";

export {
  Notebook,
  NOTEBOOK_TOOLS,
  NOTEBOOK_SECTIONS,
  fileNotebookPersistence,
  renderNotebook,
} from "./notebook.js";
export type {
  NotebookSection,
  NotebookState,
  NotebookPersistence,
  RememberMode,
} from "./notebook.js";
