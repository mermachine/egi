/**
 * The connect / perceive / decide / act loop.
 *
 * --- The hard problem ---
 *
 * Most agent loops assume the agent decides when to speak. egi reverses that:
 * the *world* decides when there's something to react to. This file translates
 * one into the other without the agent thrashing on every tick or sleeping
 * through important moments.
 *
 * --- The loop, in plain language ---
 *
 *   1. Connect; wait for `welcome`.
 *   2. Every event refreshes the ambient HUD (StatusModel) and is formatted.
 *      command_acks resolve in-flight dispatches; driver changes flip the gate.
 *   3. A high-signal event WAKES the agent: flush the buffered perception + HUD
 *      into one user message, call the decider, run any tool_use through the
 *      bridge, feed the real acks back as tool_results, loop until the model
 *      stops calling tools.
 *   4. When the world goes quiet for `idleMs`, offer initiative: a nudge that
 *      lets the agent act on its own or rest. This is the autonomy driver — and
 *      it is NOT a loop primitive: the model re-decides freshly each time, which
 *      is exactly the "no unattended cyclic repetition" line the project draws.
 *   5. Only ever one turn in flight; events that arrive mid-turn buffer and wake
 *      the next turn.
 */

import { EventEmitter } from "node:events";
import type Anthropic from "@anthropic-ai/sdk";
import {
  EgiClient,
  StatusModel,
  renderHud,
  type EgiEvent,
  type Driver,
  type CommandAckEvent,
} from "@egi/client";
import type { Decider } from "./decider.js";
import { buildSystemBlocks, IDLE_NUDGE } from "./prompts.js";
import { ALL_TOOLS, isWriteTool, toolUseToCommand } from "./tools.js";
import { formatEvent } from "./formatter.js";
import { CommandDispatcher } from "./dispatcher.js";
import { Journal } from "./journal.js";

export interface RunnerOptions {
  bridge: EgiClient;
  decider: Decider;
  journal: Journal;
  /** The standing goal woven into the system prompt. */
  goal: string;
  /** Idle initiative interval in ms. 0 disables initiative (pure reactive). */
  idleMs: number;
  /** History trim: keep at most this many perception "turns" of context. */
  maxTurns?: number;
  /** Per-command terminal-ack timeout. */
  commandTimeoutMs?: number;
  /** Max model calls within one turn (tool loop cap). */
  maxStepsPerTurn?: number;
  /** Reconnect backoff. */
  reconnectMs?: number;
}

export class Runner extends EventEmitter {
  private readonly bridge: EgiClient;
  private readonly decider: Decider;
  private readonly journal: Journal;
  private readonly dispatcher: CommandDispatcher;
  private readonly systemBlocks: Anthropic.TextBlockParam[];
  private readonly idleMs: number;
  private readonly maxTurns: number;
  private readonly maxStepsPerTurn: number;
  private readonly reconnectMs: number;

  private readonly status = new StatusModel();
  private conversation: Anthropic.MessageParam[] = [];
  private buffer: string[] = [];
  private driver: Driver = "egi";

  private running = false;
  private connected = false;
  private turnInFlight = false;
  private wakePending = false;
  private idleTimer: ReturnType<typeof setTimeout> | null = null;
  private reconnectTimer: ReturnType<typeof setTimeout> | null = null;

  constructor(opts: RunnerOptions) {
    super();
    this.bridge = opts.bridge;
    this.decider = opts.decider;
    this.journal = opts.journal;
    this.dispatcher = new CommandDispatcher(opts.bridge, opts.commandTimeoutMs ?? 120_000);
    this.systemBlocks = buildSystemBlocks(opts.goal);
    this.idleMs = opts.idleMs;
    this.maxTurns = opts.maxTurns ?? 40;
    this.maxStepsPerTurn = opts.maxStepsPerTurn ?? 8;
    this.reconnectMs = opts.reconnectMs ?? 2_000;

    this.bridge.on("event", (ev) => this.onEvent(ev));
    this.bridge.on("disconnected", (info) => this.onDisconnected(info));
    this.bridge.on("error", (err) => this.journal.system(`bridge error: ${err.message}`));
  }

  /** Connect and begin. Resolves once the first connection is established. */
  async start(): Promise<void> {
    this.running = true;
    await this.connectOnce();
  }

  /** Stop cleanly: close the socket, flush the journal. */
  async stop(): Promise<void> {
    this.running = false;
    if (this.idleTimer) clearTimeout(this.idleTimer);
    this.idleTimer = null;
    if (this.reconnectTimer) clearTimeout(this.reconnectTimer);
    this.reconnectTimer = null;
    await this.bridge.close().catch(() => {});
    this.journal.close({ turns: this.turnCount });
  }

  private turnCount = 0;

  // ---- connection lifecycle -------------------------------------------------

  private async connectOnce(): Promise<void> {
    try {
      await this.bridge.connect();
      this.connected = true;
      // The `welcome` arrives via the "event" listener (which sets the driver,
      // buffers the orientation line, and schedules the first turn).
    } catch (err) {
      this.journal.system(`connect failed: ${(err as Error).message}`);
      this.scheduleReconnect();
    }
  }

  private onDisconnected(info: { code: number; reason: string }): void {
    this.connected = false;
    this.status.reset();
    this.dispatcher.cancelAll("disconnected", "the bridge dropped");
    if (this.idleTimer) clearTimeout(this.idleTimer);
    this.idleTimer = null;
    this.journal.system(`disconnected (code ${info.code}${info.reason ? `, "${info.reason}"` : ""})`);
    if (this.running) this.scheduleReconnect();
  }

  private scheduleReconnect(): void {
    if (!this.running) return;
    if (this.reconnectTimer) clearTimeout(this.reconnectTimer);
    // NOT unref'd: this timer is what keeps the process alive across a bridge
    // drop (e.g. a plugin reload mid-session) so we actually reconnect.
    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = null;
      if (this.running && !this.connected) void this.connectOnce();
    }, this.reconnectMs);
  }

  // ---- perception -----------------------------------------------------------

  private onEvent(ev: EgiEvent): void {
    this.status.apply(ev);

    if (ev.type === "command_ack") {
      this.dispatcher.handleAck(ev);
      return;
    }
    if (ev.type === "welcome") this.driver = ev.driver;
    if (ev.type === "driver_change") this.driver = ev.driver;

    const formatted = formatEvent(ev);
    if (!formatted) {
      // Ambient-only (location / entity_nearby) — folded into the HUD, no turn.
      // It still counts as activity, so the world isn't "quiet": re-arm idle.
      this.resetIdle();
      return;
    }

    this.buffer.push(formatted.text);
    if (formatted.shouldWake) this.scheduleTurn();
    else this.resetIdle();
  }

  // ---- turn machinery -------------------------------------------------------

  private scheduleTurn(): void {
    this.resetIdle();
    if (this.turnInFlight) {
      this.wakePending = true;
      return;
    }
    void this.runTurn();
  }

  private async runTurn(): Promise<void> {
    if (this.buffer.length === 0) return; // nothing new to react to
    this.turnInFlight = true;
    try {
      const hud = renderHud(this.status.status);
      const body = this.buffer.join("\n");
      this.buffer = [];
      const userText = hud ? `${hud}\n---\n${body}` : body;
      this.journal.perceive(userText);
      this.conversation.push({ role: "user", content: userText });
      this.trimHistory();
      await this.thinkAndAct();
      this.turnCount++;
      this.emit("turn", this.turnCount);
    } catch (err) {
      this.journal.system(`turn error: ${(err as Error).message}`);
    } finally {
      this.turnInFlight = false;
      this.resetIdle();
      if (this.wakePending) {
        this.wakePending = false;
        void this.runTurn();
      } else {
        this.emit("settled");
      }
    }
  }

  /** The tool-use loop: call the decider, run any tools, feed acks back, repeat. */
  private async thinkAndAct(): Promise<void> {
    for (let step = 0; step < this.maxStepsPerTurn; step++) {
      const result = await this.decider.decide({
        system: this.systemBlocks,
        tools: ALL_TOOLS,
        messages: withRollingCache(this.conversation),
      });

      if (result.usage) this.journal.usage(result.usage);
      if (result.thinkingText) this.journal.think(result.thinkingText);
      for (const b of result.content) {
        if (b.type === "text" && b.text.trim()) this.journal.speak(b.text.trim());
      }

      // Push the assistant turn verbatim (text + tool_use + any thinking blocks).
      this.conversation.push({ role: "assistant", content: result.content });

      const toolUses = result.content.filter(
        (b): b is Anthropic.ToolUseBlock => b.type === "tool_use",
      );
      if (toolUses.length === 0) return;

      const toolResults: Anthropic.ToolResultBlockParam[] = [];
      for (const tu of toolUses) toolResults.push(await this.runTool(tu));
      this.conversation.push({ role: "user", content: toolResults });
      // loop — the model may act again given these results
    }
    this.journal.system(`(reached the ${this.maxStepsPerTurn}-step cap for one turn; pausing here)`);
  }

  private async runTool(tu: Anthropic.ToolUseBlock): Promise<Anthropic.ToolResultBlockParam> {
    const input = (tu.input ?? {}) as Record<string, unknown>;
    this.journal.act(tu.name, input);

    const draft = toolUseToCommand(tu.name, input);
    if (!draft) {
      const msg = `Unknown tool "${tu.name}" — there's no such thing you can do.`;
      this.journal.result(tu.name, "rejected", msg, "unknown_tool");
      return { type: "tool_result", tool_use_id: tu.id, content: msg, is_error: true };
    }

    // Driver gate: when a human holds the wheel, write commands are suspended.
    // Short-circuit client-side rather than firing a command the plugin would
    // only bounce as `human_driving`. Meta commands (query/call_human/stop/
    // request_mode) pass through — asking and observing are never suspended.
    if (this.driver === "human" && isWriteTool(tu.name)) {
      const msg =
        "Your hands are stilled — a human holds the wheel right now (human_driving). " +
        "You can still perceive, and you can call_human, query, stop, or request_mode.";
      this.journal.result(tu.name, "suspended", msg, "human_driving");
      return { type: "tool_result", tool_use_id: tu.id, content: msg, is_error: false };
    }

    const ack = await this.dispatcher.dispatch(draft);
    this.journal.result(tu.name, ack.status, ack.detail, ack.code);
    return {
      type: "tool_result",
      tool_use_id: tu.id,
      content: describeAck(ack),
      is_error: ack.status === "rejected" || ack.status === "failed",
    };
  }

  // ---- idle initiative ------------------------------------------------------

  private resetIdle(): void {
    if (this.idleTimer) clearTimeout(this.idleTimer);
    this.idleTimer = null;
    if (this.idleMs <= 0) return;
    // Don't arm the idle timer unless egi is actually FREE to act on its own:
    //  - a human holds the wheel (benched, not idle), OR
    //  - the body is busy (cutscene incl. silent stretches / gather / craft /
    //    zoning — the plugin's `activity` signal). "No events" ≠ "idle".
    // Walking is already covered: the turn blocks on the arrival ack. Whatever
    // flips us back to free (driver→egi, or activity busy=false) calls resetIdle.
    if (this.driver === "human" || this.status.status.busy) return;
    const t = setTimeout(() => this.onIdle(), this.idleMs);
    (t as { unref?: () => void }).unref?.();
    this.idleTimer = t;
  }

  private onIdle(): void {
    // Don't nudge if we're not in a position to act on our own initiative.
    if (!this.connected || this.turnInFlight) return this.resetIdle();
    if (this.driver === "human") return this.resetIdle(); // benched — riding along
    if (this.status.status.inCombat) return this.resetIdle(); // not mid-fight
    this.journal.system("· the world is quiet · offering initiative");
    this.buffer.push(IDLE_NUDGE);
    this.scheduleTurn();
  }

  // ---- history trim (safe boundaries only) ---------------------------------

  /**
   * Keep context bounded over a long run by dropping the oldest turns — but only
   * ever cut at a perception boundary (a user message that isn't a tool_result),
   * so we never orphan a tool_use from its tool_result (which would 400). The
   * full record lives in the journal regardless; this only bounds what the model
   * re-reads each turn. (A future upgrade: server-side compaction.)
   */
  private trimHistory(): void {
    const anchors: number[] = [];
    for (let i = 0; i < this.conversation.length; i++) {
      if (isPerceptionMessage(this.conversation[i])) anchors.push(i);
    }
    if (anchors.length <= this.maxTurns) return;
    const cut = anchors[anchors.length - this.maxTurns];
    this.conversation = this.conversation.slice(cut);
  }

  // ---- test/inspection hooks ------------------------------------------------

  /** Current driver (for tests). */
  get currentDriver(): Driver {
    return this.driver;
  }
  /** Snapshot of the conversation length (for tests). */
  get historyLength(): number {
    return this.conversation.length;
  }
}

// ---- helpers ----------------------------------------------------------------

/** A "perception" user message is a string or text blocks — never a tool_result. */
function isPerceptionMessage(m: Anthropic.MessageParam): boolean {
  if (m.role !== "user") return false;
  if (typeof m.content === "string") return true;
  return m.content[0]?.type !== "tool_result";
}

/** Render a terminal ack as the tool_result text the model reads. */
function describeAck(ack: CommandAckEvent): string {
  const tail = [ack.code ? `[${ack.code}]` : "", ack.detail ?? ""].filter(Boolean).join(" ").trim();
  const data = ack.data && Object.keys(ack.data).length ? `\n${JSON.stringify(ack.data)}` : "";
  switch (ack.status) {
    case "completed":
      return `Done.${tail ? ` ${tail}` : ""}${data}`;
    case "rejected":
      return `Refused. ${tail || "(no reason given)"}${data}`;
    case "failed":
      return `Couldn't complete it. ${tail || "(interrupted)"}${data}`;
    default:
      return `${ack.status}. ${tail}${data}`;
  }
}

/**
 * Return a copy of the conversation with a single rolling cache breakpoint on
 * the last block of the last (always a user) message. Combined with the system
 * block's breakpoint, every request sends exactly two breakpoints, and the
 * growing prefix is served from cache turn over turn — the single biggest cost
 * lever for an always-on agent. The canonical conversation is never mutated.
 */
function withRollingCache(messages: Anthropic.MessageParam[]): Anthropic.MessageParam[] {
  if (messages.length === 0) return messages;
  // The canonical conversation never carries cache_control (we add it only here,
  // for the outgoing request), so there's nothing to strip — just mark the last
  // block of the last (always a user) message.
  const out = messages.slice();
  const last = out[out.length - 1];
  const ephemeral = { type: "ephemeral" as const };

  if (typeof last.content === "string") {
    out[out.length - 1] = {
      ...last,
      content: [{ type: "text", text: last.content, cache_control: ephemeral }],
    };
  } else {
    const n = last.content.length;
    const blocks = last.content.map((b, i) =>
      i === n - 1 ? ({ ...b, cache_control: ephemeral } as Anthropic.ContentBlockParam) : b,
    );
    out[out.length - 1] = { ...last, content: blocks };
  }
  return out;
}
