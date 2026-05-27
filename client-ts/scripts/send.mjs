// One-shot command sender for live-testing the egi bridge from a NON-interactive
// shell (e.g. Claude's Bash tool, where cmd.mjs's keyboard REPL can't be driven).
//
// Connects, sends ONE command, streams events — including `location`, so you can
// watch the body move — and exits when the command reaches a terminal ack
// (completed / rejected / failed) or a timeout. Async commands (move_to) keep
// listening through accepted → completed. With no command, it's observe-only.
//
//   node scripts/send.mjs 'move 100 5 -200'                       # shorthand
//   node scripts/send.mjs '{"type":"move_to","x":100,"y":5,"z":-200}'  # raw JSON
//   node scripts/send.mjs 'mode coop' --listen 8
//   node scripts/send.mjs --listen 20                             # observe only
//   node scripts/send.mjs 'move ...' --url ws://127.0.0.1:7654 --secret X
//
// Single connection only — don't run this alongside capture.mjs against the same
// bridge (single-inhabitant rule; they'd kick each other). This streams enough
// to be its own observer.

import WebSocket from "ws";

function flag(name, fallback) {
  const i = process.argv.indexOf(name);
  if (i !== -1 && process.argv[i + 1]) return process.argv[i + 1];
  return fallback;
}

// The command, if any, is the first arg right after the script name. Anything
// starting with "--" means no command was given (observe-only) — so a bare
// `--listen 6` doesn't get mistaken for a command.
const a2 = process.argv[2];
const cmdStr = a2 && !a2.startsWith("--") ? a2 : null;
const url = flag("--url", process.env.EGI_URL ?? "ws://127.0.0.1:7654");
const secret = flag("--secret", process.env.EGI_SECRET ?? "");
const listenMs = Number(flag("--listen", "15")) * 1000;
// --watch keeps streaming after the command's terminal ack (to catch follow-on
// events like the dialogue an interact opens), instead of exiting on it.
const watch = process.argv.includes("--watch");

const t = () => new Date().toISOString().slice(11, 23);
const dim = (s) => `\x1b[2m${s}\x1b[0m`;
const bold = (s) => `\x1b[1m${s}\x1b[0m`;
const red = (s) => `\x1b[31m${s}\x1b[0m`;
const green = (s) => `\x1b[32m${s}\x1b[0m`;
const yellow = (s) => `\x1b[33m${s}\x1b[0m`;
const cyan = (s) => `\x1b[36m${s}\x1b[0m`;

function buildCommand(line) {
  const s = line.trim();
  if (s.startsWith("{")) return JSON.parse(s);
  const [cmd, ...rest] = s.split(/\s+/);
  switch (cmd) {
    case "move": // move x y z [zone]
      return { type: "move_to", x: Number(rest[0] ?? 0), y: Number(rest[1] ?? 0), z: Number(rest[2] ?? 0), zone: rest[3] ?? "" };
    case "stop": return { type: "stop" };
    case "interact":
    case "npc": return { type: "interact", target: { name: rest.join(" ") } };
    case "mode": return { type: "request_mode", mode: rest[0] ?? "solo" };
    case "help":
    case "call": return { type: "call_human", reason: rest[0] ?? "lonely", message: rest.slice(1).join(" ") || undefined };
    case "chat": return { type: "chat", channel: "say", text: rest.join(" ") };
    case "query":
    case "q": return { type: "query", what: rest[0] ?? "current_zone" };
    case "emote": return { type: "emote", emote: rest[0] ?? "wave" };
    default: return { type: cmd }; // bare type — pokes unknown_command / not_implemented
  }
}

function render(ev) {
  switch (ev.type) {
    case "welcome": {
      const c = ev.character || {};
      const drv = ev.driver ? ` · driver=${ev.driver === "human" ? red(ev.driver) : yellow(ev.driver)}` : "";
      return `${bold("welcome")} — ${cyan(c.name)} ${c.job} lv${c.level} · mode=${yellow(ev.mode)}${drv}`;
    }
    case "mode_change": return `${bold("mode_change")} → ${yellow(ev.mode)}`;
    case "driver_change": return `${bold("driver_change")} → ${ev.driver === "human" ? red(bold(ev.driver)) + " (egi benched)" : yellow(ev.driver)}`;
    case "activity": return `${bold("activity")} → ${ev.busy ? yellow("busy" + (ev.kind ? ` ${ev.kind}` : "")) : dim("free")}`;
    case "zone_change": return `${bold("zone_change")} → ${cyan(ev.to)}`;
    case "location": return dim(`location (${ev.x?.toFixed(1)}, ${ev.y?.toFixed(1)}, ${ev.z?.toFixed(1)}) ${ev.zone}`);
    case "entity_nearby": {
      const es = ev.entities || [];
      const named = es.slice(0, 6).map((e) => `${e.name}${e.hostile ? "!" : ""}[${e.kind}]${e.distance != null ? " " + e.distance.toFixed(0) + "m" : ""}`).join(", ");
      return dim(`entity_nearby — ${es.length}: ${named}`);
    }
    case "dialogue": {
      const head = ev.scene ? `dialogue · ${ev.scene}` : "dialogue";
      const lines = (ev.lines || []).map((l) => `      ${l.speaker ? cyan(l.speaker) + ": " : ""}${JSON.stringify(l.text)}`).join("\n");
      const opts = ev.options ? "\n   options: " + ev.options.map((o) => `${o.index}:${o.text}`).join(", ") : "";
      return `${bold(head)} (${(ev.lines || []).length} line(s)${ev.options ? ", CHOICE" : ""})\n${lines}${opts}`;
    }
    case "cutscene": {
      const lines = (ev.lines || []).map((l) => `      ${l.speaker ? cyan(l.speaker) + ": " : ""}${JSON.stringify(l.text)}`).join("\n");
      return `${bold("cutscene chunk " + ev.chunk)}${ev.more ? " (more…)" : ""}\n${lines}`;
    }
    case "danger": return red(bold(`⚠ danger`)) + ` reason=${ev.reason} response=${ev.response}`;
    case "combat_state": return `${bold("combat_state")} inCombat=${ev.inCombat}`;
    case "help_requested": return `${bold(red("help_requested"))} reason=${yellow(ev.reason)}${ev.message ? ` — "${ev.message}"` : ""}`;
    case "command_ack": {
      const ok = ev.status === "completed" || ev.status === "accepted";
      const status = ok ? green(ev.status) : red(ev.status);
      const code = ev.code ? ` code=${yellow(ev.code)}` : "";
      const detail = ev.detail ? ` — ${ev.detail}` : "";
      const data = ev.data ? ` data=${JSON.stringify(ev.data)}` : "";
      return `${bold("command_ack")} ${dim(ev.commandId)} ${status}${code}${detail}${data}`;
    }
    case "error": return red(`error — ${ev.code}: ${ev.message}`);
    default: return dim(ev.type);
  }
}

const command = cmdStr ? buildCommand(cmdStr) : null;
if (command) command.id = command.id ?? `send-${Date.now() % 100000}`;

let done = false;
function finish(code) {
  if (done) return;
  done = true;
  try { ws.close(1000, "send done"); } catch {}
  setTimeout(() => process.exit(code), 150);
}

console.log(dim(`[send] ${url}${secret ? " (secret)" : ""} — ${command ? "cmd " + JSON.stringify(command) : "observe-only"}, listen ${listenMs / 1000}s`));
const ws = new WebSocket(url);

ws.on("open", () => {
  const hello = { type: "hello", protocolVersion: 1 };
  if (secret) hello.secret = secret;
  ws.send(JSON.stringify(hello));
});

ws.on("message", (data) => {
  let ev;
  try { ev = JSON.parse(data.toString()); } catch { return; }
  console.log(`${dim(t())} ${render(ev)}`);

  if (ev.type === "welcome" && command) {
    ws.send(JSON.stringify(command));
    console.log(`${dim(t())} ${dim("→ sent " + JSON.stringify(command))}`);
  }

  // Exit when OUR command reaches a terminal state (accepted is not terminal —
  // the move is still underway, keep watching for completed/failed).
  if (ev.type === "command_ack" && command && ev.commandId === command.id && !watch) {
    if (ev.status === "completed" || ev.status === "rejected" || ev.status === "failed") {
      finish(ev.status === "completed" ? 0 : 2);
    }
  }
});

ws.on("close", (code, reason) => {
  if (!done) {
    console.log(red(`[send] closed (code ${code}${reason?.length ? `, "${reason}"` : ""})`));
    process.exit(code === 1000 ? 0 : 1);
  }
});
ws.on("error", (err) => console.log(dim(`[send] socket error: ${err.message}`)));

setTimeout(() => {
  console.log(dim(`[send] listen window elapsed`));
  finish(0);
}, listenMs);
