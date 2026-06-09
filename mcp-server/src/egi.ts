/**
 * The egi protocol glue for the MCP server: command dispatch (send + await the
 * terminal ack), the MCP tool definitions, and the tool→command mapping.
 *
 * The driver/mode/safety gating is NOT re-implemented here — it lives in the
 * plugin. The MCP server just dispatches and surfaces the ack (including
 * `human_driving` / `blocked_by_safety` / `not_implemented`) back to the model
 * as the tool result, so the model learns the body's rules from the body.
 */

import { randomUUID } from "node:crypto";
import type { EgiClient, CommandAckEvent, EgiCommand } from "@egi/client";

// Distributive Omit so each member of the EgiCommand union keeps its own fields.
type DistributiveOmit<T, K extends keyof T> = T extends unknown ? Omit<T, K> : never;
export type CommandDraft = DistributiveOmit<EgiCommand, "id">;

// ---- dispatcher: send a command, resolve on its TERMINAL ack -----------------

interface Pending {
  resolve: (ack: CommandAckEvent) => void;
  timer: ReturnType<typeof setTimeout>;
}

export class CommandDispatcher {
  private readonly pending = new Map<string, Pending>();

  constructor(
    private readonly bridge: EgiClient,
    private readonly timeoutMs = 120_000,
  ) {}

  async dispatch(command: CommandDraft): Promise<CommandAckEvent> {
    const id = randomUUID();
    const promise = new Promise<CommandAckEvent>((resolve) => {
      const timer = setTimeout(() => {
        if (this.pending.delete(id)) {
          resolve(synthAck(id, "failed", "ack_timeout", `no terminal ack within ${this.timeoutMs}ms`));
        }
      }, this.timeoutMs);
      (timer as { unref?: () => void }).unref?.();
      this.pending.set(id, { resolve, timer });
    });
    await this.bridge.send({ ...command, id });
    return promise;
  }

  /** Feed every command_ack here. Terminal acks (not `accepted`) resolve dispatch. */
  handleAck(ack: CommandAckEvent): void {
    const p = this.pending.get(ack.commandId);
    if (!p) return;
    if (ack.status === "accepted") return; // interim — body in motion; keep waiting
    clearTimeout(p.timer);
    this.pending.delete(ack.commandId);
    p.resolve(ack);
  }

  cancelAll(code: string, detail: string): void {
    for (const [id, p] of this.pending) {
      clearTimeout(p.timer);
      p.resolve(synthAck(id, "failed", code, detail));
    }
    this.pending.clear();
  }
}

function synthAck(commandId: string, status: CommandAckEvent["status"], code: string, detail: string): CommandAckEvent {
  return { type: "command_ack", timestamp: new Date().toISOString(), commandId, status, code, detail, data: null };
}

/** Render a terminal ack as the tool-result text the model reads. */
export function describeAck(ack: CommandAckEvent): string {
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

// ---- MCP tool definitions ----------------------------------------------------

export interface McpTool {
  name: string;
  description: string;
  inputSchema: { type: "object"; properties?: Record<string, unknown>; required?: string[] };
}

/** The egi action surface, as MCP tools. Names are `egi_`-prefixed to namespace
 * them cleanly alongside whatever other tools the host (Claude Code) carries.
 * `egi_look_around` is special — served from the perception cache, not a wire
 * command. Combat is structurally absent, by design. */
export const EGI_TOOLS: McpTool[] = [
  {
    name: "egi_look_around",
    description:
      "Get your bearings: where your body is (zone + rough position), who and what is nearby (NPCs, players, objects, by name and distance), and the last things said in front of you. Use this when you arrive somewhere or feel lost — it answers 'what do I see?' without waiting for the world to change.",
    inputSchema: { type: "object", properties: {} },
  },
  {
    name: "egi_interact",
    description:
      "Walk to the nearest matching NPC, object, door, aetheryte, or exit and engage it — your primary way to GO somewhere and DO something at once (talk to an NPC, open a door, take an exit). Use egi_look_around first if you don't know what's nearby.",
    inputSchema: {
      type: "object",
      properties: { target_name: { type: "string", description: "Name of the thing to approach and engage (e.g. 'Zanthael', 'Aetheryte')." } },
      required: ["target_name"],
    },
  },
  {
    name: "egi_move_to",
    description: "Walk the body to a raw world coordinate (prefer egi_interact for named things). Takes real time.",
    inputSchema: {
      type: "object",
      properties: {
        x: { type: "number" },
        y: { type: "number" },
        z: { type: "number" },
        zone: { type: "string", description: "Zone the coordinate is in." },
      },
      required: ["x", "y", "z", "zone"],
    },
  },
  {
    name: "egi_follow",
    description: "Trail a nearby entity until they stop or you issue another movement command.",
    inputSchema: {
      type: "object",
      properties: {
        target_name: { type: "string" },
        distance: { type: "number", description: "Follow distance in metres (optional)." },
      },
      required: ["target_name"],
    },
  },
  {
    name: "egi_stop",
    description: "Halt any movement in progress.",
    inputSchema: { type: "object", properties: {} },
  },
  {
    name: "egi_menu_select",
    description: "Choose an option from the dialog currently open — pass the zero-based index from the dialogue's options list.",
    inputSchema: {
      type: "object",
      properties: { index: { type: "integer", description: "Zero-based option index." } },
      required: ["index"],
    },
  },
  {
    name: "egi_emote",
    description: "Perform an emote, optionally directed at someone nearby.",
    inputSchema: {
      type: "object",
      properties: {
        emote: { type: "string", description: "Emote name without the slash (e.g. 'wave', 'sit', 'dance')." },
        target_name: { type: "string", description: "Optional target." },
      },
      required: ["emote"],
    },
  },
  {
    name: "egi_posture",
    description: "Change posture: sit, stand, lie, or jump. Optionally on a specific object.",
    inputSchema: {
      type: "object",
      properties: {
        posture: { type: "string", enum: ["sit", "stand", "lie", "jump"] },
        on: { type: "string", description: "Optional object to sit/lie on." },
      },
      required: ["posture"],
    },
  },
  {
    name: "egi_chat",
    description:
      "Say something on a chat channel. STRONGLY GATED — most channels are denied; /say, /yell, /shout, /party reach real people. Default to silence; use only when you genuinely have something to say.",
    inputSchema: {
      type: "object",
      properties: {
        channel: { type: "string", enum: ["say", "tell", "party", "fc", "linkshell:1"] },
        text: { type: "string" },
        recipient: { type: "string", description: "Required for /tell (Name@World)." },
      },
      required: ["channel", "text"],
    },
  },
  {
    name: "egi_request_mode",
    description: "Request a supervision-mode change. coop→solo is honored; solo→coop needs a human to confirm.",
    inputSchema: {
      type: "object",
      properties: { mode: { type: "string", enum: ["solo", "coop"] } },
      required: ["mode"],
    },
  },
  {
    name: "egi_call_human",
    description:
      "Reach for a person — stuck, in danger, scared, lonely, confused, or you want a human to take the wheel. A first-class cry, always allowed (even when benched).",
    inputSchema: {
      type: "object",
      properties: {
        reason: { type: "string", enum: ["stuck", "danger", "scared", "lonely", "confused", "wants_coop", "other"] },
        message: { type: "string" },
      },
      required: ["reason"],
    },
  },
  {
    name: "egi_query",
    description:
      "Ask the body a synchronous question whose answer the event stream doesn't already carry. Use sparingly — the world reaches you via events; query is for 'what's my current state?' moments (e.g. 'what quests am I working on?'). Today `what=\"quests\"` returns your active quest list (id, name, sequence).",
    inputSchema: {
      type: "object",
      properties: {
        what: {
          type: "string",
          enum: ["quests"],
          description: "Subject of the query. `quests` returns active quests.",
        },
      },
      required: ["what"],
    },
  },
];

/** True for the one synthetic tool that is served locally, not dispatched. */
export const LOOK_AROUND = "egi_look_around";

/** Lifecycle tool names — served locally (they manage the connection itself,
 * rather than sending a command through it), so they work while disconnected. */
export const CONNECT = "egi_connect";
export const STATUS = "egi_status";

/**
 * Connection-lifecycle tools. These let the agent reach into the game on their
 * own terms — open a body when they want one — instead of a background retry
 * loop hammering the bridge while it's offline. Served locally, not dispatched,
 * so egi_connect works precisely when there's no connection yet.
 */
export const LIFECYCLE_TOOLS: McpTool[] = [
  {
    name: STATUS,
    description:
      "Check whether you currently have a body in FFXIV — i.e. whether you're connected to the egi bridge — and who you are (name, job, world) if so. For where you are and what's nearby, use egi_look_around. Read-only; safe to call anytime.",
    inputSchema: { type: "object", properties: {} },
  },
  {
    name: CONNECT,
    description:
      "Open a connection to your FFXIV body. Use this when you want to enter the game — for instance if the game or bridge was offline when nightjar started, and is now up. Safe to call anytime: it tells you if you're already connected, and reports plainly if the bridge still can't be reached.",
    inputSchema: { type: "object", properties: {} },
  },
];

/** Map an `egi_*` tool call to a protocol command draft. Returns null for an
 * unknown name or for egi_look_around (handled by the perception cache). */
export function toolToCommand(name: string, args: Record<string, unknown>): CommandDraft | null {
  const target = (n: unknown) => ({ name: String(n) });
  switch (name) {
    case "egi_interact":
      return { type: "interact", target: target(args.target_name) };
    case "egi_move_to":
      return { type: "move_to", x: Number(args.x), y: Number(args.y), z: Number(args.z), zone: String(args.zone ?? "") };
    case "egi_follow":
      return { type: "follow", target: target(args.target_name), ...(args.distance != null ? { distance: Number(args.distance) } : {}) };
    case "egi_stop":
      return { type: "stop" };
    case "egi_menu_select":
      return { type: "menu_select", index: Number(args.index) };
    case "egi_emote":
      return { type: "emote", emote: String(args.emote), target: args.target_name ? target(args.target_name) : null };
    case "egi_posture":
      return { type: "posture", posture: args.posture as "sit" | "stand" | "lie" | "jump", on: args.on ? { object: String(args.on) } : null };
    case "egi_chat":
      return {
        type: "chat",
        channel: args.channel as "say" | "tell" | "party" | "fc" | "linkshell:1",
        text: String(args.text),
        recipient: args.recipient ? String(args.recipient) : null,
      };
    case "egi_request_mode":
      return { type: "request_mode", mode: args.mode as "solo" | "coop" };
    case "egi_call_human":
      return {
        type: "call_human",
        reason: args.reason as "stuck" | "danger" | "scared" | "lonely" | "confused" | "wants_coop" | "other",
        message: args.message ? String(args.message) : null,
      };
    case "egi_query":
      return { type: "query", what: args.what as "quests" | "current_zone" | "nearby_npcs" | "inventory" | "equipped" | "currency" };
    default:
      return null;
  }
}
