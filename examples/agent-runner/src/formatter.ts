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
      const drv = event.driver === "human" ? " A human currently holds the wheel — you're riding along." : "";
      return {
        text: `[bridge] You are ${c.name} — ${c.job} lv${c.level}, ${c.world} on ${c.dataCenter}. Mode: ${event.mode}.${drv}`,
        shouldWake: true,
      };
    }

    case "mode_change":
      return {
        text: `[bridge] Mode changed to ${event.mode}.`,
        shouldWake: true,
      };

    case "driver_change":
      return {
        text:
          event.driver === "human"
            ? `[driver] A human has taken the wheel. Your actions are suspended — but you still perceive everything. Ride along; watch; feel it.`
            : `[driver] You have the wheel again. You can act.`,
        shouldWake: true,
      };

    case "help_requested":
      // Usually the echo of your own call_human (or the plugin escalating for
      // you). Not a turn — just a quiet note that the cry went out.
      return {
        text: `[help] A call for a human went out${event.reason ? ` (${event.reason})` : ""}${event.message ? `: "${event.message}"` : ""}.`,
        shouldWake: false,
      };

    case "activity":
      // The body's busy-state edge. Not a turn — it's ambient — but it folds
      // into the next turn's context and (crucially) gates idle-initiative: a
      // silent cutscene is busy, not idle, so the agent isn't re-prompted mid-
      // scene. See runner.resetIdle.
      return {
        text: event.busy
          ? `[busy] ${event.kind ?? "occupied"} — your hands are full; you'll be free when it's done.`
          : `[free] your hands are free again.`,
        shouldWake: false,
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
      // A whole scene block — NPC dialogue is the heart of the experience.
      // Render each speaker's turn; if options are present, list them so the
      // agent knows menu_select is the right move.
      const body = event.lines
        .map(l => (l.speaker ? `${l.speaker}: "${l.text}"` : `"${l.text}"`))
        .join("\n");
      const opts = event.options
        ? "\n" + event.options.map(o => `  ${o.index}: ${o.text}`).join("\n")
        : "";
      const head = event.scene ? `[dialogue · ${event.scene}]` : "[dialogue]";
      return {
        text: `${head}\n${body}${opts}`,
        shouldWake: true,
      };
    }

    case "cutscene": {
      // Already token-chunked plugin-side. The agent reads each chunk like a
      // page of a book, so we wake per chunk. (A consumer that prefers fewer
      // turns could instead buffer chunks and flush on the final `more:false`.)
      const body = event.lines
        .map(l => (l.speaker ? `${l.speaker}: "${l.text}"` : l.text))
        .join("\n");
      const head = event.chunk > 0 || event.more ? `[cutscene ${event.chunk + 1}]` : "[cutscene]";
      const cont = event.more ? "\n(…continued)" : "";
      return {
        text: `${head}\n${body}${cont}`,
        shouldWake: true,
      };
    }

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

    case "danger": {
      // High-priority safety reflex. Always wakes. `fleeing` means the plugin
      // is already retreating the body; `alert` means it can only warn (no
      // movement layer yet) and the agent should narrate / wait it out.
      const t = event.threat
        ? ` — ${event.threat.name} (${event.threat.distance.toFixed(0)}m)`
        : "";
      const verb = event.response === "fleeing" ? "FLEEING" : "DANGER";
      return {
        text: `[danger] ${verb}: ${event.reason}${t}.`,
        shouldWake: true,
      };
    }

    case "location":
      // Not a turn. Ambient status — folded into the HUD by StatusModel and
      // stapled to the next wake (see runner.ts). The plugin already emits
      // these change-only, so there's nothing to throttle here.
      return null;

    case "entity_nearby":
      // Not a turn. Ambient status → HUD, same as location. A *new hostile*
      // doesn't rely on this path: the plugin escalates that into a `danger`
      // event, which does wake.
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
