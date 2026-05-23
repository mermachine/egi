/**
 * The connect / loop / dispatch glue. Sketched, not yet runnable.
 *
 * --- Why this file matters ---
 *
 * This is the place where push-shaped events meet pull-shaped LLM calls.
 * The hard problem: most agent loops assume the agent decides when to
 * speak. egi reverses that — the world decides when there's something to
 * react to. This file's job is to translate one into the other without
 * the agent thrashing on every tick or sleeping through important moments.
 *
 * --- The loop, in plain language ---
 *
 *   1. Connect to the bridge. Wait for `welcome`.
 *   2. Listen for events. Format each via formatter.ts.
 *   3. If formatted result has shouldWake = true:
 *        - Flush any buffered low-signal events into one message
 *        - Append this event
 *        - Call Claude with the conversation + tools
 *        - Process tool_use blocks: send commands via @egi/client
 *        - Wait for command_acks, feed back as tool_result
 *        - Continue conversation until the model stops calling tools
 *   4. If shouldWake = false: append to buffer, wait for the next wake.
 *   5. Loop.
 *
 * Open for review: the wake-vs-buffer model. Alternative: time-based
 * batching (flush every N seconds even without a wake event). Or: model
 * drives — agent gets a perpetual "no events, what would you like to
 * do?" prompt at idle. The current sketch favors the world-prompts-the-
 * agent shape from ARCHITECTURE.md.
 */

// NOTE: this file imports modules that don't exist yet (@egi/client is
// the published name from client-ts/, and the plugin doesn't yet handle
// most commands). Treat this as design pseudocode until the plumbing
// catches up.

/* eslint-disable @typescript-eslint/no-unused-vars */

import Anthropic from "@anthropic-ai/sdk";
import { EgiClient, StatusModel, renderHud } from "@egi/client";
import { SYSTEM_PROMPT } from "./prompts.js";
import { formatEvent, FormattedTurn } from "./formatter.js";
import { ALL_TOOLS, toolUseToCommand } from "./tools.js";

const MODEL = "claude-opus-4-1-20250805"; // OR whatever flagship Opus 4.x is current

interface RunnerConfig {
  bridgeUrl: string;          // ws://127.0.0.1:7654 by default
  bridgeSecret?: string;       // matches plugin Configuration.Secret
  anthropicApiKey: string;
  model?: string;
}

export async function run(config: RunnerConfig): Promise<void> {
  const anthropic = new Anthropic({ apiKey: config.anthropicApiKey });
  const bridge = new EgiClient({
    url: config.bridgeUrl,
    secret: config.bridgeSecret,
  });

  // Conversation state. The system prompt is set once with cache_control
  // so it isn't re-tokenized every turn — Opus 4.x prefix caching is the
  // single biggest cost lever for an always-on agent.
  const conversation: Anthropic.MessageParam[] = [];
  const perceptionBuffer: string[] = [];

  // Ambient state ("HUD"). The plugin streams location / entity_nearby / hp /
  // combat as status, not narrative; the model folds them into a snapshot we
  // staple to the top of each turn. The agent always knows where it is and
  // who's around without spending a `query`. See @egi/client status.ts.
  const status = new StatusModel();

  await bridge.connect();
  bridge.on("disconnected", () => status.reset());

  bridge.on("event", async (event) => {
    // Every event refreshes the HUD — even the ones that never become a turn.
    status.apply(event);

    const formatted = formatEvent(event);
    if (!formatted) return;

    perceptionBuffer.push(formatted.text);

    if (formatted.shouldWake) {
      // Staple the current ambient snapshot above the narrative that woke us.
      // Ambient state never wakes the agent on its own — it just rides along
      // on whatever did.
      const hud = renderHud(status.status);
      const body = perceptionBuffer.join("\n");
      perceptionBuffer.length = 0;

      const userText = hud ? `${hud}\n---\n${body}` : body;
      conversation.push({ role: "user", content: userText });

      // Tool-use loop: keep going until the model stops calling tools.
      while (true) {
        const response = await anthropic.messages.create({
          model: config.model ?? MODEL,
          max_tokens: 1024,
          system: [
            {
              type: "text",
              text: SYSTEM_PROMPT,
              cache_control: { type: "ephemeral" },
            },
          ],
          tools: ALL_TOOLS,
          messages: conversation,
        });

        conversation.push({ role: "assistant", content: response.content });

        const toolUses = response.content.filter(
          (b): b is Anthropic.ToolUseBlock => b.type === "tool_use",
        );
        if (toolUses.length === 0) break;

        const toolResults: Anthropic.ToolResultBlockParam[] = [];
        for (const tu of toolUses) {
          const command = toolUseToCommand({
            name: tu.name,
            input: tu.input as Record<string, unknown>,
          });
          // TODO: send via bridge.send(), wait for matching command_ack,
          // translate ack into tool_result content. Sketch only — the
          // ack-correlation pattern is what makes this work end-to-end.
          toolResults.push({
            type: "tool_result",
            tool_use_id: tu.id,
            content: "[stub] command sent, ack pending",
          });
        }
        conversation.push({ role: "user", content: toolResults });
      }
    }
  });
}
