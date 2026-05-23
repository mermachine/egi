// egi bridge command console — fire commands at a running plugin and watch the
// command_acks come back. The send-side companion to capture.mjs (which only
// listens). Use this to smoke-test the command harness on the live game:
//
//   node scripts/cmd.mjs                       # ws://127.0.0.1:7654, no secret
//   node scripts/cmd.mjs --url ws://HOST:7654 --secret SuperSecret
//
// Then type commands at the prompt (Ctrl-C to quit):
//
//   mode solo            → request_mode solo   (no-op if already solo)
//   mode coop            → request_mode coop   (expect needs_human in solo)
//   chat hi there        → chat/say            (expect blocked_by_safety in solo)
//   query inventory      → query               (expect not_implemented for now)
//   stop                 → stop                (expect not_implemented for now)
//   frobnicate           → unknown type        (expect unknown_command)
//   {"type":"emote","emote":"wave"}            → raw JSON, sent as-is
//
// Every command gets an auto id (cmd-N) printed when sent, so you can match it
// to the command_ack that comes back.

import WebSocket from "ws";
import { createInterface } from "node:readline";

function arg(flag, envKey, fallback) {
  const i = process.argv.indexOf(flag);
  if (i !== -1 && process.argv[i + 1]) return process.argv[i + 1];
  if (envKey && process.env[envKey]) return process.env[envKey];
  return fallback;
}

const url = arg("--url", "EGI_URL", "ws://127.0.0.1:7654");
const secret = arg("--secret", "EGI_SECRET", "");

const dim = (s) => `\x1b[2m${s}\x1b[0m`;
const bold = (s) => `\x1b[1m${s}\x1b[0m`;
const red = (s) => `\x1b[31m${s}\x1b[0m`;
const green = (s) => `\x1b[32m${s}\x1b[0m`;
const yellow = (s) => `\x1b[33m${s}\x1b[0m`;
const cyan = (s) => `\x1b[36m${s}\x1b[0m`;

const FATAL_CLOSE = {
  4000: "displaced by another connection (single-inhabitant rule)",
  4001: "unauthorized — wrong/missing secret",
  4002: "unsupported protocol version",
  4004: "first message was not a valid hello",
};

let counter = 0;
let ws = null;

/** Turn a typed line into a command object (id added by the caller). */
function buildCommand(line) {
  const trimmed = line.trim();
  if (!trimmed) return null;

  // Raw JSON escape hatch.
  if (trimmed.startsWith("{")) {
    try {
      return JSON.parse(trimmed);
    } catch (e) {
      console.log(red(`  not valid JSON: ${e.message}`));
      return null;
    }
  }

  const [cmd, ...rest] = trimmed.split(/\s+/);
  switch (cmd) {
    case "mode":
      return { type: "request_mode", mode: rest[0] ?? "solo" };
    case "help":
    case "call":
      // help <reason> <message...>  → call_human (expect help_requested + completed)
      return {
        type: "call_human",
        reason: rest[0] ?? "lonely",
        message: rest.slice(1).join(" ") || undefined,
      };
    case "chat":
      return { type: "chat", channel: "say", text: rest.join(" ") };
    case "query":
    case "q":
      return { type: "query", what: rest[0] ?? "current_zone" };
    case "emote":
      return { type: "emote", emote: rest[0] ?? "wave" };
    case "stop":
      return { type: "stop" };
    case "move":
      // move x y z [zone]
      return {
        type: "move_to",
        x: Number(rest[0] ?? 0),
        y: Number(rest[1] ?? 0),
        z: Number(rest[2] ?? 0),
        zone: rest[3] ?? "",
      };
    default:
      // Send the bare type — handy for poking at unknown_command /
      // not_implemented paths.
      return { type: cmd };
  }
}

function render(ev) {
  switch (ev.type) {
    case "welcome": {
      const c = ev.character || {};
      return `${bold("welcome")} — ${cyan(c.name)} ${c.job} lv${c.level} · mode=${yellow(ev.mode)}`;
    }
    case "mode_change":
      return `${bold("mode_change")} → ${yellow(ev.mode)}`;
    case "help_requested":
      return `${bold(red("help_requested"))} reason=${yellow(ev.reason)}${ev.message ? ` — "${ev.message}"` : ""}`;
    case "command_ack": {
      const status =
        ev.status === "completed" || ev.status === "accepted"
          ? green(ev.status)
          : red(ev.status);
      const code = ev.code ? ` code=${yellow(ev.code)}` : "";
      const detail = ev.detail ? ` — ${ev.detail}` : "";
      const data = ev.data ? ` data=${JSON.stringify(ev.data)}` : "";
      return `${bold("command_ack")} ${dim(ev.commandId)} ${status}${code}${detail}${data}`;
    }
    case "error":
      return red(`error — ${ev.code}: ${ev.message}`);
    default:
      // Everything else is just background noise here; one dim line.
      return dim(`${ev.type}`);
  }
}

function connect() {
  console.log(dim(`[cmd] connecting to ${url}${secret ? " (with secret)" : ""}…`));
  ws = new WebSocket(url);

  ws.on("open", () => {
    const hello = { type: "hello", protocolVersion: 1 };
    if (secret) hello.secret = secret;
    ws.send(JSON.stringify(hello));
  });

  ws.on("message", (data) => {
    let ev;
    try {
      ev = JSON.parse(data.toString());
    } catch {
      return;
    }
    // Reprint above the prompt.
    process.stdout.write("\r\x1b[K");
    console.log(render(ev));
    rl.prompt(true);
  });

  ws.on("close", (code, reason) => {
    if (FATAL_CLOSE[code]) {
      console.log(red(`[cmd] closed (code ${code}) → ${FATAL_CLOSE[code]}`));
    } else {
      console.log(yellow(`[cmd] disconnected (code ${code}${reason?.length ? `, "${reason}"` : ""})`));
    }
    process.exit(code === 1000 ? 0 : 1);
  });

  ws.on("error", (err) => console.log(dim(`[cmd] socket error: ${err.message}`)));
}

const rl = createInterface({ input: process.stdin, output: process.stdout, prompt: "egi> " });

console.log(dim("[cmd] type a command (e.g. `mode coop`, `help lonely come hang`, `chat hi`, `frobnicate`), Ctrl-C to quit."));
connect();
rl.prompt();

rl.on("line", (line) => {
  const command = buildCommand(line);
  if (command) {
    if (!ws || ws.readyState !== WebSocket.OPEN) {
      console.log(red("  not connected"));
    } else {
      command.id = command.id ?? `cmd-${++counter}`;
      ws.send(JSON.stringify(command));
      console.log(dim(`  → sent ${JSON.stringify(command)}`));
    }
  }
  rl.prompt();
});

rl.on("SIGINT", () => {
  console.log(dim("\n[cmd] bye"));
  try { ws?.close(1000, "cmd done"); } catch {}
  process.exit(0);
});
