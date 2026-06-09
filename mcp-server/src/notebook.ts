/**
 * The egi's notebook — its own persistent cognition, separate from both the
 * body (perception) and the wire (action).
 *
 * Claude-Plays-Pokémon's agent keeps a small knowledge base that lives OUTSIDE
 * the conversation, so it survives summarization/compaction: the transcript is
 * short-term memory, the notebook is long-term. egi was missing this layer
 * entirely — which is *why* a freshly-woken inhabitant kept walking up to random
 * greeters and getting trapped (4.6's complaint): no persistent sense of "what
 * am I trying to do."
 *
 * Three sections, each holding the kind of thing neither the body nor the world
 * can tell the agent:
 *   - objectives — what I'm trying to do, in priority order (the missing intent)
 *   - progress   — where I've gotten; a running narrative of what I've done
 *   - knowledge  — durable facts I've learned (people, places, how things work)
 *
 * Inventory/status/surroundings live in the body and come back through
 * egi_query / egi_look_around, so they are deliberately NOT notebook sections —
 * the notebook is only for what the world can't re-tell you.
 *
 * Served locally by the MCP server (like egi_look_around), never sent to the
 * plugin: this is the mind, not the body. See docs/objective-layer.md.
 */

import { readFileSync, writeFileSync, mkdirSync } from "node:fs";
import { dirname } from "node:path";
import type { McpTool } from "./egi.js";

export const NOTEBOOK_SECTIONS = ["objectives", "progress", "knowledge"] as const;
export type NotebookSection = (typeof NOTEBOOK_SECTIONS)[number];
export type NotebookState = Record<NotebookSection, string>;
export type RememberMode = "set" | "append" | "clear";

export function emptyNotebook(): NotebookState {
  return { objectives: "", progress: "", knowledge: "" };
}

export function isNotebookSection(s: unknown): s is NotebookSection {
  return typeof s === "string" && (NOTEBOOK_SECTIONS as readonly string[]).includes(s);
}

/**
 * Optional durable backing. Sync on purpose — the notebook is tiny (a few KB of
 * prose) and the MCP handlers are sync, so a file impl can use fs.*Sync at no
 * real cost. Absent ⇒ the notebook is ephemeral (lives for the session only).
 */
export interface NotebookPersistence {
  load(): NotebookState | null; // null ⇒ nothing saved yet
  save(state: NotebookState): void;
}

export class Notebook {
  private state: NotebookState;

  constructor(private readonly persistence?: NotebookPersistence) {
    // A partial or legacy saved file shouldn't crash us — fold whatever loaded
    // onto a full empty notebook so every section is always present.
    const loaded = persistence?.load() ?? null;
    this.state = loaded ? { ...emptyNotebook(), ...loaded } : emptyNotebook();
  }

  read(): NotebookState {
    return { ...this.state };
  }

  /** Apply a write and persist. Assumes a valid section — the caller validates
   * raw tool args before reaching here. */
  remember(section: NotebookSection, content: string, mode: RememberMode = "set"): NotebookState {
    const prior = this.state[section] ?? "";
    let next: string;
    switch (mode) {
      case "clear":
        next = "";
        break;
      case "append":
        next = prior ? `${prior}\n${content}`.trim() : content.trim();
        break;
      case "set":
      default:
        next = content.trim();
        break;
    }
    this.state = { ...this.state, [section]: next };
    this.persistence?.save(this.read());
    return this.read();
  }
}

/** A file-backed NotebookPersistence — JSON on disk, fail-soft both ways. A
 * notebook that can't reach the disk still works in memory for the session; we
 * never let a disk hiccup break the agent's tool call. */
export function fileNotebookPersistence(path: string): NotebookPersistence {
  return {
    load() {
      try {
        return JSON.parse(readFileSync(path, "utf8")) as NotebookState;
      } catch {
        return null; // missing or corrupt ⇒ start fresh
      }
    },
    save(state) {
      try {
        mkdirSync(dirname(path), { recursive: true });
        writeFileSync(path, JSON.stringify(state, null, 2), "utf8");
      } catch {
        // ephemeral fallback — see the doc comment above.
      }
    },
  };
}

// ---- rendering ---------------------------------------------------------------

const SECTION_LABEL: Record<NotebookSection, string> = {
  objectives: "Objectives (what I'm trying to do)",
  progress: "Progress (what I've done)",
  knowledge: "Knowledge (what I've learned)",
};

/** The whole notebook as readable text, for egi_recall. */
export function renderNotebook(state: NotebookState): string {
  const filled = NOTEBOOK_SECTIONS.filter((s) => state[s].trim().length > 0);
  if (filled.length === 0) {
    return (
      "Your notebook is empty. Use egi_remember to write down what you're trying to do " +
      "(objectives), what you've done (progress), or what you've learned (knowledge). " +
      "It persists even when your recent conversation is summarized away."
    );
  }
  return filled.map((s) => `## ${SECTION_LABEL[s]}\n${state[s]}`).join("\n\n");
}

/** One section as readable text, for the egi_remember confirmation. */
export function renderSection(section: NotebookSection, state: NotebookState): string {
  const body = state[section].trim();
  return body ? `## ${SECTION_LABEL[section]}\n${body}` : `(${SECTION_LABEL[section]} is now empty.)`;
}

// ---- MCP tool definitions ----------------------------------------------------

export const RECALL = "egi_recall";
export const REMEMBER = "egi_remember";

/** The notebook tools. Served locally by the MCP server, never dispatched to the
 * body — cognition, not action. Listed alongside EGI_TOOLS. */
export const NOTEBOOK_TOOLS: McpTool[] = [
  {
    name: RECALL,
    description:
      "Read your notebook — your own persistent memory of what you're trying to do (objectives), " +
      "what you've done (progress), and what you've learned (knowledge). It survives even when your " +
      "recent conversation is summarized away, so check it when you wake up or feel unmoored about " +
      "your goals. Read-only.",
    inputSchema: { type: "object", properties: {} },
  },
  {
    name: REMEMBER,
    description:
      "Write to your notebook — your durable memory across sessions. Set your objectives, log progress, " +
      "or record something you've learned (an NPC, a place, how something works). This is the antidote to " +
      "wandering: decide what you're doing and write it down so a later you still knows.",
    inputSchema: {
      type: "object",
      properties: {
        section: {
          type: "string",
          enum: [...NOTEBOOK_SECTIONS],
          description: "Which part of the notebook to write: objectives, progress, or knowledge.",
        },
        content: { type: "string", description: "What to write. Ignored when mode is 'clear'." },
        mode: {
          type: "string",
          enum: ["set", "append", "clear"],
          description:
            "set replaces the section (default); append adds a new line to it; clear empties it.",
        },
      },
      required: ["section"],
    },
  },
];
