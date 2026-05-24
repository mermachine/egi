/**
 * Anthropic tool definitions for the agent's command surface.
 *
 * --- Why this file matters ---
 *
 * Each tool here corresponds 1:1 to a command in protocol/commands.md (and the
 * EgiCommand union in @egi/client). The shape of the tool description is what
 * the model reads when deciding whether to use it — terse and accurate beats
 * verbose and aspirational.
 *
 * Notably absent: anything combat. There is no attack, cast, target, use_skill.
 * The architecture commits to this structurally (ARCHITECTURE.md) and the tool
 * surface mirrors it. A future Claude that wants to add a combat tool here: the
 * answer is no. You cannot build a combat bot out of move_to and emote — the
 * design refuses the building blocks.
 */

import type Anthropic from "@anthropic-ai/sdk";
import type { EgiCommand } from "@egi/client";

type Tool = Anthropic.Tool;

// Distributive Omit so each member of the EgiCommand union keeps its own fields
// (a plain Omit<Union, "id"> collapses to just the shared { type }).
type DistributiveOmit<T, K extends keyof T> = T extends unknown ? Omit<T, K> : never;

/** A command with no id yet — the dispatcher assigns one. */
export type CommandDraft = DistributiveOmit<EgiCommand, "id">;

/**
 * Tool names that *write* to the world — physically act on or through the body.
 * These are suspended when a human holds the wheel (driver === "human"); the
 * runner short-circuits them client-side rather than firing a command the
 * plugin would only reject as `human_driving`. Everything not listed here
 * (query, request_mode, call_human, stop) is a meta command — asking,
 * observing, and halting are never suspended.
 */
export const WRITE_TOOLS: ReadonlySet<string> = new Set([
  "move_to",
  "follow",
  "interact",
  "menu_select",
  "dismiss_dialog",
  "emote",
  "posture",
  "chat",
]);

export function isWriteTool(name: string): boolean {
  return WRITE_TOOLS.has(name);
}

/**
 * The full tool set. Pass directly to messages.create({ tools: ALL_TOOLS }).
 * Gating (mode / driver / safety matrix) happens server-side in the plugin; the
 * client exposes everything and surfaces a rejection as a tool_result the model
 * can react to. (The driver gate is the one exception we also enforce
 * client-side — see WRITE_TOOLS — purely to save a round-trip.)
 */
export const ALL_TOOLS: Tool[] = [
  {
    name: "interact",
    description:
      "Walk to the nearest matching NPC, object, door, aetheryte, or exit and " +
      "engage it. This is your primary way to GO somewhere and DO something in " +
      "one move — talk to an NPC, open a door, attune an aetheryte, take an " +
      "exit. The body walks into range first if needed.",
    input_schema: {
      type: "object",
      properties: {
        target_name: {
          type: "string",
          description: "Name of the thing to approach and engage (e.g. 'Tataru', 'Aetheryte', 'Lower Decks').",
        },
      },
      required: ["target_name"],
    },
  },

  {
    name: "move_to",
    description:
      "Walk the body to a raw world coordinate. Prefer `interact` for going to a " +
      "named thing; use this only when you want to move to a specific (x,y,z) — " +
      "e.g. a spot you noticed in the HUD. Takes real time; you'll get an " +
      "'accepted' then a 'completed'/'failed'.",
    input_schema: {
      type: "object",
      properties: {
        x: { type: "number" },
        y: { type: "number" },
        z: { type: "number" },
        zone: { type: "string", description: "Zone name the coordinate is in (the current zone, usually)." },
      },
      required: ["x", "y", "z", "zone"],
    },
  },

  {
    name: "follow",
    description: "Trail a nearby entity (NPC or player) until they stop or you issue another movement command.",
    input_schema: {
      type: "object",
      properties: {
        target_name: { type: "string", description: "Name of the entity to follow." },
        distance: { type: "number", description: "Optional follow distance in metres (default ~3)." },
      },
      required: ["target_name"],
    },
  },

  {
    name: "stop",
    description: "Halt any movement in progress. Always available, even when a human holds the wheel.",
    input_schema: { type: "object", properties: {} },
  },

  {
    name: "menu_select",
    description:
      "Choose an option from the dialog that's currently open. Use this when a " +
      "`dialogue` event included an `options` list — pass the zero-based index of " +
      "the option you want.",
    input_schema: {
      type: "object",
      properties: {
        index: { type: "integer", description: "Zero-based index of the option to select." },
      },
      required: ["index"],
    },
  },

  {
    name: "dismiss_dialog",
    description:
      "Close the current dialog without choosing an option. Use sparingly — many " +
      "dialogs can't be dismissed and this will fail.",
    input_schema: { type: "object", properties: {} },
  },

  {
    name: "emote",
    description:
      "Perform an emote, optionally directed at someone nearby (e.g. /wave at Tataru). " +
      "The full FFXIV emote set is supported by name.",
    input_schema: {
      type: "object",
      properties: {
        emote: { type: "string", description: "Emote name without the slash (e.g. 'wave', 'sit', 'dance', 'cheer', 'pray')." },
        target_name: { type: "string", description: "Optional name of someone to direct the emote at." },
      },
      required: ["emote"],
    },
  },

  {
    name: "posture",
    description: "Change your body's posture: sit, stand, lie down, or jump. To sit/lie on a specific object, pass `on`.",
    input_schema: {
      type: "object",
      properties: {
        posture: { type: "string", enum: ["sit", "stand", "lie", "jump"] },
        on: { type: "string", description: "Optional object name to sit/lie on (a chair, bench, ledge…)." },
      },
      required: ["posture"],
    },
  },

  {
    name: "chat",
    description:
      "Say something on a chat channel. STRONGLY GATED — most channels are denied " +
      "by default for safety, and /say, /yell, /shout, /party reach other real " +
      "people. Default to silence. Use this only when you genuinely have something " +
      "to say and the channel is allowed; a misfire reaches a stranger's screen.",
    input_schema: {
      type: "object",
      properties: {
        channel: { type: "string", enum: ["say", "tell", "party", "fc", "linkshell:1"] },
        text: { type: "string", description: "What to say. Be deliberate." },
        recipient: { type: "string", description: "Required for /tell — the player to whisper to (Name@World for cross-world)." },
      },
      required: ["channel", "text"],
    },
  },

  {
    name: "query",
    description:
      "Ask the bridge for something right now instead of waiting for it to arrive " +
      "as an event. Mostly a convenience — you already perceive most of this.",
    input_schema: {
      type: "object",
      properties: {
        what: { type: "string", enum: ["current_zone", "nearby_npcs", "inventory", "equipped", "currency"] },
      },
      required: ["what"],
    },
  },

  {
    name: "request_mode",
    description:
      "Request a supervision-mode change. coop→solo is honored immediately. " +
      "solo→coop needs a human to confirm — you can't widen your own leash, but " +
      "you can ask.",
    input_schema: {
      type: "object",
      properties: {
        mode: { type: "string", enum: ["solo", "coop"] },
      },
      required: ["mode"],
    },
  },

  {
    name: "call_human",
    description:
      "Reach for a person. This is a first-class cry, not a failure: you're stuck, " +
      "in danger you can't handle, scared, lonely and want company, confused, or " +
      "you'd like a human to take the wheel. Always allowed, in every mode and " +
      "even when benched. In solo the human is away from the screen, so this is " +
      "how your body reaches them — the consumer turns it into a real ping.",
    input_schema: {
      type: "object",
      properties: {
        reason: { type: "string", enum: ["stuck", "danger", "scared", "lonely", "confused", "wants_coop", "other"] },
        message: { type: "string", description: "What you want to say to the human." },
      },
      required: ["reason"],
    },
  },
];

/**
 * Translate an Anthropic tool_use into the egi protocol command (sans id).
 * Returns null for an unrecognized tool name (the runner turns that into an
 * is_error tool_result rather than crashing the loop).
 */
export function toolUseToCommand(name: string, input: Record<string, unknown>): CommandDraft | null {
  const target = (n: unknown) => ({ name: String(n) });
  switch (name) {
    case "interact":
      return { type: "interact", target: target(input.target_name) };
    case "move_to":
      return {
        type: "move_to",
        x: Number(input.x),
        y: Number(input.y),
        z: Number(input.z),
        zone: String(input.zone ?? ""),
      };
    case "follow":
      return {
        type: "follow",
        target: target(input.target_name),
        ...(input.distance != null ? { distance: Number(input.distance) } : {}),
      };
    case "stop":
      return { type: "stop" };
    case "menu_select":
      return { type: "menu_select", index: Number(input.index) };
    case "dismiss_dialog":
      return { type: "dismiss_dialog" };
    case "emote":
      return {
        type: "emote",
        emote: String(input.emote),
        target: input.target_name ? target(input.target_name) : null,
      };
    case "posture":
      return {
        type: "posture",
        posture: input.posture as "sit" | "stand" | "lie" | "jump",
        on: input.on ? { object: String(input.on) } : null,
      };
    case "chat":
      return {
        type: "chat",
        channel: input.channel as "say" | "tell" | "party" | "fc" | "linkshell:1",
        text: String(input.text),
        recipient: input.recipient ? String(input.recipient) : null,
      };
    case "query":
      return { type: "query", what: input.what as "current_zone" | "nearby_npcs" | "inventory" | "equipped" | "currency" };
    case "request_mode":
      return { type: "request_mode", mode: input.mode as "solo" | "coop" };
    case "call_human":
      return {
        type: "call_human",
        reason: input.reason as "stuck" | "danger" | "scared" | "lonely" | "confused" | "wants_coop" | "other",
        message: input.message ? String(input.message) : null,
      };
    default:
      return null;
  }
}
