// Public surface of @egi/agent-runner. Import these to embed the runner, write
// tests against it, or build a different consumer on the same loop.

export { Runner } from "./runner.js";
export type { RunnerOptions } from "./runner.js";

export { CommandDispatcher } from "./dispatcher.js";

export {
  AnthropicDecider,
  ScriptedDecider,
  lastUserText,
} from "./decider.js";
export type {
  Decider,
  DecideRequest,
  DecideResult,
  DecideUsage,
  ScriptedTurn,
  Effort,
  AnthropicDeciderOptions,
} from "./decider.js";

export { Journal } from "./journal.js";
export type { JournalOptions, JournalKind } from "./journal.js";

export { ALL_TOOLS, WRITE_TOOLS, isWriteTool, toolUseToCommand } from "./tools.js";
export type { CommandDraft } from "./tools.js";

export { formatEvent } from "./formatter.js";
export type { FormattedTurn } from "./formatter.js";

export { buildSystemBlocks, DEFAULT_GOAL, IDLE_NUDGE } from "./prompts.js";

export { configFromEnv } from "./config.js";
export type { RunnerConfig } from "./config.js";
