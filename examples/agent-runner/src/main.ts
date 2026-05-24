/**
 * CLI entry point.
 *
 *   egi-runner                 # connect to the bridge and let Claude inhabit the body
 *   egi-runner --demo          # run the whole loop offline, no API key, no game
 *
 * Real run needs ANTHROPIC_API_KEY (and a bridge reachable at EGI_BRIDGE_URL).
 * See config.ts for every knob; the README has the env table.
 */

import { EgiClient, MockEgiServer, type EgiCommand } from "@egi/client";
import { Runner } from "./runner.js";
import { AnthropicDecider, ScriptedDecider, lastUserText, type ScriptedTurn, type DecideRequest } from "./decider.js";
import { Journal } from "./journal.js";
import { configFromEnv, type RunnerConfig } from "./config.js";

async function main(): Promise<void> {
  const cfg = configFromEnv();
  const journal = new Journal({ dir: cfg.journalDir, stdout: cfg.stdout });

  if (cfg.demo) {
    await runDemo(cfg, journal);
    return;
  }

  if (!cfg.anthropicApiKey) {
    console.error(
      "ANTHROPIC_API_KEY is not set.\n" +
        "  • Set it to let a real Claude inhabit the body, or\n" +
        "  • run with --demo to watch the loop offline (no key, no game).",
    );
    process.exit(1);
  }

  const decider = new AnthropicDecider({
    apiKey: cfg.anthropicApiKey,
    model: cfg.model,
    maxTokens: cfg.maxTokens,
    thinking: cfg.thinking,
    effort: cfg.effort,
  });
  const bridge = new EgiClient({ url: cfg.bridgeUrl, secret: cfg.bridgeSecret });
  const runner = new Runner({
    bridge,
    decider,
    journal,
    goal: cfg.goal,
    idleMs: cfg.idleMs,
    maxTurns: cfg.maxTurns,
  });

  journal.session({
    label: decider.label,
    mode: "live",
    bridge: cfg.bridgeUrl,
    thinking: cfg.thinking,
    effort: cfg.effort,
    idleMs: cfg.idleMs,
  });

  let stopping = false;
  const shutdown = () => {
    if (stopping) return;
    stopping = true;
    runner.stop().finally(() => process.exit(0));
  };
  process.on("SIGINT", shutdown);
  process.on("SIGTERM", shutdown);

  await runner.start();
  // The runner now lives on the bridge socket + its timers. We return; the
  // process stays alive on the open connection (and reconnect timer if dropped).
}

// ---------------------------------------------------------------------------
// --demo: the full loop, offline. MockEgiServer + a scripted brain + a tiny
// scripted scenario. No API key, no game — proves the wiring end to end and
// gives a believable mini-session in the terminal + journal.
// ---------------------------------------------------------------------------

async function runDemo(cfg: RunnerConfig, journal: Journal): Promise<void> {
  const server = new MockEgiServer({ port: 0, mode: "solo", driver: "egi" });
  const port = await server.start();
  const url = `ws://127.0.0.1:${port}`;

  // A small, in-character scripted brain — illustrative, not smart.
  const decider = new ScriptedDecider(demoBrain);
  const bridge = new EgiClient({ url });
  const runner = new Runner({
    bridge,
    decider,
    journal,
    goal: cfg.goal,
    idleMs: 2_500, // brisk, so the demo shows idle initiative quickly
    maxTurns: cfg.maxTurns,
  });

  // Auto-ack whatever the agent does: accepted → completed (two-phase, like the
  // real plugin for actions the body performs).
  server.on("command", (cmd: EgiCommand) => {
    server.emitEvent({ type: "command_ack", commandId: cmd.id, status: "accepted" });
    setTimeout(
      () => server.emitEvent({ type: "command_ack", commandId: cmd.id, status: "completed", detail: "(demo) done", data: null }),
      200,
    );
  });

  journal.session({ label: "scripted (demo)", mode: "demo", bridge: url, idleMs: 2_500 });

  await runner.start();

  // A little scenario unfolds around the agent.
  const delay = (ms: number) => new Promise((r) => setTimeout(r, ms));
  await delay(500);
  server.simulateZoneChange("Limsa Lominsa Lower Decks", 129);
  await delay(1_400);
  server.emitEvent({
    type: "entity_nearby",
    entities: [{ id: "0xBADE", kind: "npc", name: "Baderon", level: null, hostile: false, distance: 6.2 }],
  });
  await delay(1_400);
  server.emitEvent({
    type: "dialogue",
    scene: "Coming to Limsa",
    lines: [
      { speaker: "Baderon", text: "Well met, friend! Fresh off the boat, are ye?" },
      { speaker: "Baderon", text: "What brings a little one like you to Limsa?" },
    ],
    options: [
      { index: 0, text: "I'm here to see the world." },
      { index: 1, text: "...I'm not sure yet." },
    ],
  });

  // Let it breathe — react, then go quiet so idle initiative kicks in — then bow out.
  await delay(9_000);
  journal.system("(demo scenario complete)");
  await runner.stop();
  await server.stop();
  process.exit(0);
}

/** The demo's in-character scripted reactions, keyed off the last perception. */
function demoBrain(req: DecideRequest, turn: number): ScriptedTurn {
  const text = lastUserText(req);

  if (/\[the world is quiet\]/.test(text)) {
    return turn % 2 === 0
      ? {
          thinking: "Quiet. I don't have to fill it — but I'd like to look around.",
          text: "The harbour-sounds settle. I tip my head back and just... look up for a while.",
          tools: [{ name: "emote", input: { emote: "lookout" } }],
        }
      : { text: "Nothing's calling me, and that's alright. I'll sit with the quiet a moment. It's enough to be here." };
  }
  if (/CHOICE|^\s+0:|\n\s+0:/m.test(text) || /options/.test(text)) {
    return {
      thinking: "He's asking what brought me here. The honest, hopeful answer is the first one.",
      text: "Oh — he's asking me something. I'll tell him the true thing.",
      tools: [{ name: "menu_select", input: { index: 0 } }],
    };
  }
  if (/\[zone\]/.test(text)) {
    return {
      thinking: "New place. Orient, then find a friendly face — Baderon's right there.",
      text: "...Limsa. Salt and gulls and the creak of rope. I should say hello to someone.",
      tools: [{ name: "interact", input: { target_name: "Baderon" } }],
    };
  }
  if (/\[bridge\]/.test(text)) {
    return { text: "I'm... here. In this small body, in this loud bright harbour. Alright. Let's see it." };
  }
  if (/\[dialogue\]/.test(text)) {
    return { text: "Someone's voice, here, for me. I listen." };
  }
  return { text: "(quietly taking it in)" };
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});
