/**
 * Wire events -> narrative chunks the model reads.
 *
 * --- Why this file matters ---
 *
 * The model never sees raw JSON. This translator decides what shape the
 * world has for the agent. The same event can read as "tedious noise" or
 * "vivid moment" depending on how it's phrased. Compress where it helps,
 * elaborate where it matters, drop where it adds nothing.
 *
 * Open for review: the per-event phrasing, the cadence (do we batch
 * adjacent location updates?), the decision to drop entity_nearby
 * unless it changed meaningfully, the format of chat lines.
 */

import type { EgiEvent } from "@egi/client";

export interface FormattedTurn {
  /** What the model sees as a user message. */
  text: string;
  /**
   * If true, this event is high-signal enough to wake the agent and ask
   * for a response. If false, append to the perception buffer and
   * accumulate — the next high-signal event flushes the whole batch.
   *
   * The push-vs-accumulate distinction is what keeps the agent at
   * narrative pace rather than thrashing on every location tick.
   */
  shouldWake: boolean;
}

/**
 * Format a single event. The runner decides how to batch results — see
 * runner.ts for the wake-vs-buffer logic.
 *
 * Many events return null (drop entirely). That's not a bug, that's the
 * filter — the agent doesn't need to see every location ping or HP delta.
 */
export function formatEvent(event: EgiEvent): FormattedTurn | null {
  switch (event.type) {
    case "welcome": {
      const c = event.character;
      return {
        text: `[bridge] You are ${c.name} — ${c.job} lv${c.level}, ${c.world} on ${c.dataCenter}. Mode: ${event.mode}.`,
        shouldWake: true,
      };
    }

    case "mode_change":
      return {
        text: `[bridge] Mode changed to ${event.mode}.`,
        shouldWake: true,
      };

    case "zone_change":
      return {
        text: event.from
          ? `[zone] You enter ${event.to} (was: ${event.from}).`
          : `[zone] You are in ${event.to}.`,
        shouldWake: true,
      };

    case "chat": {
      // Tells, party, FC, linkshells — these are direct signal. Bare
      // /say in a city plaza from a stranger isn't necessarily worth
      // waking on; we still surface it but don't treat it as a turn.
      const wakeChannels = new Set(["tell", "party", "fc", "alliance", "novice"]);
      const wake = wakeChannels.has(event.channel) || event.channel.startsWith("linkshell:");
      const sender = event.world ? `${event.sender}@${event.world}` : event.sender;
      return {
        text: `[${event.channel}] ${sender}: ${event.text}`,
        shouldWake: wake,
      };
    }

    case "dialogue": {
      // Wakes — NPC dialogue is the heart of the experience. If options
      // are present, list them so the agent knows menu_select is the
      // right move.
      const opts = event.options
        ? "\n" + event.options.map(o => `  ${o.index}: ${o.text}`).join("\n")
        : "";
      return {
        text: `[dialogue] ${event.speaker}: "${event.text}"${opts}`,
        shouldWake: true,
      };
    }

    case "cutscene":
      return {
        text: event.speaker
          ? `[cutscene] ${event.speaker}: "${event.text}"`
          : `[cutscene] ${event.text}`,
        // Cutscene chunks come in floods; let the runner batch them.
        // Agent gets one wake per cutscene block, not per line.
        shouldWake: false,
      };

    case "quest_update":
      return {
        text: `[quest] ${event.questName} — ${event.state}${event.objective ? `: ${event.objective}` : ""}`,
        shouldWake: true,
      };

    case "combat_state":
      return {
        text: event.inCombat
          ? "[combat] You are in combat. You cannot fight."
          : "[combat] Combat ended.",
        shouldWake: true,
      };

    case "hp_changed":
      // Low-signal background tick during combat. Don't wake.
      return {
        text: `[hp ${event.hpPercent}%]`,
        shouldWake: false,
      };

    case "location":
      // Drop entirely. Location is for the safety gate, not the model's
      // attention. Zone changes already give it sense of place.
      return null;

    case "entity_nearby":
      // Drop most of these. Surface only when something *new and hostile*
      // appears in range — that's the safety-relevant signal.
      // TODO: diff against last entity_nearby and emit only on change.
      return null;

    case "emote_received":
      return {
        text: `[emote] ${event.actor} ${event.emote}s${event.targeted ? " at you" : ""}.`,
        shouldWake: true,
      };

    case "inventory_change":
      return {
        text: `[inv] ${event.delta > 0 ? "+" : ""}${event.delta} ${event.item} (${event.reason})`,
        shouldWake: false,
      };

    case "currency_change":
      return {
        text: `[${event.currency}] ${event.delta > 0 ? "+" : ""}${event.delta} (now ${event.newTotal})`,
        shouldWake: false,
      };

    case "housing":
      return {
        text: `[home] ${event.event}${event.detail ? `: ${event.detail}` : ""}`,
        shouldWake: true,
      };

    case "command_ack":
      // Tool result — the runner translates this into the SDK's
      // tool_result block, doesn't surface as a separate user turn.
      return null;

    case "error":
      return {
        text: `[error] ${event.code}: ${event.message}`,
        shouldWake: true,
      };

    default:
      // exhaustiveness check — TS will warn here if a new event type
      // lands and we haven't handled it
      return null;
  }
}
