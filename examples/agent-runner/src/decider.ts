/**
 * The Decider — the seam between the runner's loop and the thing that actually
 * makes choices.
 *
 * --- Why this abstraction exists ---
 *
 * The hard, valuable part of this runner is the *loop*: turning push-shaped
 * perception into pull-shaped decisions, correlating async command acks,
 * gating on the driver, pacing with idle nudges. That loop should be provable
 * without spending a token or needing the game running.
 *
 * So the loop talks to a `Decider`, not to Anthropic directly. In production
 * the Decider is `AnthropicDecider` (a real Claude call, with prompt caching
 * and adaptive thinking). In tests and `--demo` it's `ScriptedDecider` — a
 * deterministic function of the conversation. Same loop, swappable brain.
 */

import Anthropic from "@anthropic-ai/sdk";

export interface DecideRequest {
  /** Cacheable system blocks (persona + goal). */
  system: Anthropic.TextBlockParam[];
  /** The tool surface. */
  tools: Anthropic.Tool[];
  /** Full conversation so far. */
  messages: Anthropic.MessageParam[];
}

export interface DecideUsage {
  input?: number;
  output?: number;
  cacheRead?: number;
  cacheCreation?: number;
}

export interface DecideResult {
  /**
   * The assistant's content blocks for this turn (text + any tool_use). Pushed
   * verbatim onto the conversation as the assistant message, and scanned for
   * tool_use blocks by the runner.
   */
  content: Anthropic.ContentBlock[];
  stopReason: string | null;
  usage?: DecideUsage;
  /** Summarized thinking, if any — surfaced to the journal, never the wire. */
  thinkingText?: string;
}

export interface Decider {
  /** Short human-readable label for logs/journal (e.g. the model id). */
  readonly label: string;
  decide(req: DecideRequest): Promise<DecideResult>;
}

export type Effort = "low" | "medium" | "high" | "xhigh" | "max";

export interface AnthropicDeciderOptions {
  apiKey: string;
  model: string;
  maxTokens: number;
  /** "adaptive" turns on adaptive thinking + effort; "off" disables thinking. */
  thinking: "adaptive" | "off";
  effort: Effort;
  /** Optional pre-built client (tests/injection). */
  client?: Anthropic;
}

/**
 * The real brain. Wraps a single `messages.create` call.
 *
 * - Adaptive thinking (`{type:"adaptive"}`) — the only thinking mode on Opus
 *   4.7; `display:"summarized"` so the journal can capture the egi's reasoning.
 * - `output_config.effort` — the cost/quality dial (default medium for an
 *   always-on inhabitant; bump for richer deliberation).
 * - Prompt caching is set up by the *caller* (cache_control on the system block
 *   and on the rolling conversation tail) — this class just forwards system,
 *   tools, and messages unchanged so the cached prefix stays byte-stable.
 *
 * Deliberately NOT set: temperature / top_p / top_k. They 400 on Opus 4.7, and
 * prompting is the right way to shape an inhabitant's behavior anyway.
 */
export class AnthropicDecider implements Decider {
  readonly label: string;
  private readonly client: Anthropic;
  private readonly model: string;
  private readonly maxTokens: number;
  private readonly thinking: "adaptive" | "off";
  private readonly effort: Effort;

  constructor(opts: AnthropicDeciderOptions) {
    this.client = opts.client ?? new Anthropic({ apiKey: opts.apiKey });
    this.model = opts.model;
    this.maxTokens = opts.maxTokens;
    this.thinking = opts.thinking;
    this.effort = opts.effort;
    this.label = opts.model;
  }

  async decide(req: DecideRequest): Promise<DecideResult> {
    const params: Anthropic.MessageCreateParamsNonStreaming = {
      model: this.model,
      max_tokens: this.maxTokens,
      system: req.system,
      tools: req.tools,
      messages: req.messages,
    };
    if (this.thinking === "adaptive") {
      params.thinking = { type: "adaptive", display: "summarized" };
      params.output_config = { effort: this.effort };
    } else {
      params.thinking = { type: "disabled" };
    }

    const resp = await this.client.messages.create(params);

    const thinkingText =
      resp.content
        .filter((b): b is Anthropic.ThinkingBlock => b.type === "thinking")
        .map((b) => b.thinking)
        .join("\n")
        .trim() || undefined;

    return {
      content: resp.content,
      stopReason: resp.stop_reason,
      thinkingText,
      usage: {
        input: resp.usage.input_tokens,
        output: resp.usage.output_tokens,
        cacheRead: resp.usage.cache_read_input_tokens ?? undefined,
        cacheCreation: resp.usage.cache_creation_input_tokens ?? undefined,
      },
    };
  }
}

/** One scripted assistant turn: optional narration plus zero or more tool calls. */
export interface ScriptedTurn {
  text?: string;
  tools?: { name: string; input: Record<string, unknown> }[];
  thinking?: string;
}

/**
 * A deterministic Decider for tests and demos. The script is a function of the
 * request (so it can react to the last user message) and a turn counter. It
 * never touches the network — this is what lets the whole loop be verified
 * offline against MockEgiServer.
 */
export class ScriptedDecider implements Decider {
  readonly label = "scripted";
  private turn = 0;

  constructor(private readonly script: (req: DecideRequest, turn: number) => ScriptedTurn) {}

  async decide(req: DecideRequest): Promise<DecideResult> {
    const out = this.script(req, this.turn++);
    const content: Anthropic.ContentBlock[] = [];
    if (out.text) {
      content.push({ type: "text", text: out.text, citations: null } as Anthropic.ContentBlock);
    }
    for (const tu of out.tools ?? []) {
      content.push({
        type: "tool_use",
        id: `toolu_scripted_${this.turn}_${Math.random().toString(36).slice(2, 8)}`,
        name: tu.name,
        input: tu.input,
      } as Anthropic.ContentBlock);
    }
    return {
      content,
      stopReason: (out.tools?.length ?? 0) > 0 ? "tool_use" : "end_turn",
      thinkingText: out.thinking,
    };
  }
}

/** Pull the last user message's text (for ScriptedDecider scripts to react to). */
export function lastUserText(req: DecideRequest): string {
  for (let i = req.messages.length - 1; i >= 0; i--) {
    const m = req.messages[i];
    if (m.role !== "user") continue;
    if (typeof m.content === "string") return m.content;
    return m.content
      .map((b) => (b.type === "text" ? b.text : b.type === "tool_result" ? textOfToolResult(b) : ""))
      .join("\n");
  }
  return "";
}

function textOfToolResult(b: Anthropic.ToolResultBlockParam): string {
  if (typeof b.content === "string") return b.content;
  if (!b.content) return "";
  return b.content.map((c) => (c.type === "text" ? c.text : "")).join("\n");
}
