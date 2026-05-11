/**
 * Anthropic tool definitions for the agent's command surface.
 *
 * --- Why this file matters ---
 *
 * Each tool here corresponds 1:1 to a command in protocol/commands.md.
 * The shape of the tool description is what the model reads when
 * deciding whether to use it — terse and accurate is better than verbose
 * and aspirational.
 *
 * Notably absent: anything combat. There is no `attack`, `cast`,
 * `target`, `use_skill`. The architecture commits to this structurally
 * (see ARCHITECTURE.md "Phase 2 — embodiment"), and the tools surface
 * mirrors that. If a future Claude wants to add a combat tool here,
 * the answer is no.
 *
 * Open for review: descriptions, parameter shapes, what tools to expose
 * vs hide based on mode (solo vs coop). Currently the gating happens
 * server-side; client-side we expose everything and let the bridge
 * reject. That's simpler but means the model can attempt forbidden
 * things and get rejected. Alternative: filter the tool list per turn
 * by current mode. Worth discussing.
 */

import type Anthropic from "@anthropic-ai/sdk";

type Tool = Anthropic.Tool;

/**
 * The full set. Pass directly to messages.create({ tools: ALL_TOOLS }).
 * Future option: filter by mode before passing.
 */
export const ALL_TOOLS: Tool[] = [
  {
    name: "interact",
    description:
      "Interact with the nearest matching NPC, object, door, or aetheryte. " +
      "Walks the body into range first if needed. Use this to talk to NPCs, " +
      "open doors, examine objects, attune aetherytes.",
    input_schema: {
      type: "object",
      properties: {
        target_name: {
          type: "string",
          description: "Name of the entity to interact with (e.g. 'Tataru', 'Aetheryte').",
        },
      },
      required: ["target_name"],
    },
  },

  {
    name: "menu_select",
    description:
      "Select an option from the currently-open dialog. Use this when a " +
      "`dialogue` event included an `options` list — pass the index of the " +
      "option you want.",
    input_schema: {
      type: "object",
      properties: {
        index: {
          type: "integer",
          description: "Zero-based index of the option to select.",
        },
      },
      required: ["index"],
    },
  },

  {
    name: "dismiss_dialog",
    description:
      "Close the current dialog without selecting an option. Use sparingly — " +
      "many dialogs aren't dismissible and this will fail.",
    input_schema: { type: "object", properties: {} },
  },

  {
    name: "emote",
    description:
      "Perform an emote. Optionally targeted at a nearby entity (e.g. " +
      "/wave Tataru). The full FFXIV emote set is supported by name.",
    input_schema: {
      type: "object",
      properties: {
        emote: {
          type: "string",
          description: "Emote name without the slash (e.g. 'wave', 'sit', 'dance', 'cheer').",
        },
        target_name: {
          type: "string",
          description: "Optional name of an entity to direct the emote at.",
        },
      },
      required: ["emote"],
    },
  },

  {
    name: "posture",
    description:
      "Change body posture: sit, stand, lie down, jump. To sit on a specific " +
      "object (a chair, bench, etc.), pass `on` with the object name.",
    input_schema: {
      type: "object",
      properties: {
        posture: {
          type: "string",
          enum: ["sit", "stand", "lie", "jump"],
        },
        on: {
          type: "string",
          description: "Optional object name to sit/lie on.",
        },
      },
      required: ["posture"],
    },
  },

  {
    name: "chat",
    description:
      "Send a chat message. STRONGLY GATED — most channels are denied by " +
      "default for safety. /say, /yell, /shout, /party reach other real " +
      "players; default-deny in solo_mode. Use this deliberately, when you " +
      "have something to say. Default to silence.",
    input_schema: {
      type: "object",
      properties: {
        channel: {
          type: "string",
          enum: ["say", "tell", "party", "fc", "linkshell:1"],
        },
        text: {
          type: "string",
          description: "The message to send. Be deliberate.",
        },
        recipient: {
          type: "string",
          description: "Required for /tell — the name of the player to whisper to.",
        },
      },
      required: ["channel", "text"],
    },
  },

  {
    name: "request_mode",
    description:
      "Request a mode change. Going coop->solo is honored immediately. Going " +
      "solo->coop requires the human to confirm — this prevents the agent " +
      "from accidentally unlocking dangerous content for itself.",
    input_schema: {
      type: "object",
      properties: {
        mode: { type: "string", enum: ["solo", "coop"] },
      },
      required: ["mode"],
    },
  },

  // Movement (move_to / follow / stop) deliberately omitted from this
  // first cut — those depend on the vnavmesh integration which is its
  // own design decision. Will land in the same PR as the plugin-side
  // movement work.
];

/**
 * Translate an Anthropic tool_use block into the egi protocol command
 * shape that @egi/client.send() accepts.
 */
export function toolUseToCommand(tool: { name: string; input: Record<string, unknown> }): unknown {
  switch (tool.name) {
    case "interact":
      return { type: "interact", target: { name: tool.input.target_name } };
    case "menu_select":
      return { type: "menu_select", index: tool.input.index };
    case "dismiss_dialog":
      return { type: "dismiss_dialog" };
    case "emote":
      return {
        type: "emote",
        emote: tool.input.emote,
        target: tool.input.target_name ? { name: tool.input.target_name } : null,
      };
    case "posture":
      return {
        type: "posture",
        posture: tool.input.posture,
        on: tool.input.on ? { object: tool.input.on } : null,
      };
    case "chat":
      return {
        type: "chat",
        channel: tool.input.channel,
        text: tool.input.text,
        recipient: tool.input.recipient ?? null,
      };
    case "request_mode":
      return { type: "request_mode", mode: tool.input.mode };
    default:
      throw new Error(`unknown tool: ${tool.name}`);
  }
}
