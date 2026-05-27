// egi bridge capture client — a live event tap for manual / on-game testing.
//
// Connects to a running plugin bridge, sends the hello handshake, and
// pretty-prints every event as it arrives so a human (or Claude watching the
// terminal) can see what the plugin is actually emitting while someone plays.
//
// Usage:
//   node scripts/capture.mjs                       # ws://127.0.0.1:7654, no secret
//   node scripts/capture.mjs --url ws://HOST:7654 --secret SuperSecret
//   EGI_URL=ws://10.0.0.5:7654 EGI_SECRET=... node scripts/capture.mjs
//
// Ctrl-C to stop. Designed for the trial-account smoke test of the dialogue /
// cutscene / danger producers — watch for [dialogue], [cutscene], [danger].

import WebSocket from "ws";

function arg(flag, envKey, fallback) {
  const i = process.argv.indexOf(flag);
  if (i !== -1 && process.argv[i + 1]) return process.argv[i + 1];
  if (envKey && process.env[envKey]) return process.env[envKey];
  return fallback;
}

const url = arg("--url", "EGI_URL", "ws://127.0.0.1:7654");
const secret = arg("--secret", "EGI_SECRET", "");

const t = () => new Date().toISOString().slice(11, 23); // HH:mm:ss.SSS
const dim = (s) => `\x1b[2m${s}\x1b[0m`;
const bold = (s) => `\x1b[1m${s}\x1b[0m`;
const red = (s) => `\x1b[31m${s}\x1b[0m`;
const yellow = (s) => `\x1b[33m${s}\x1b[0m`;
const cyan = (s) => `\x1b[36m${s}\x1b[0m`;

// Handshake-rejection close codes we should NOT retry on (config is wrong, or
// we'd ping-pong with another agent). Everything else (plugin reload, dropped
// transport) is worth reconnecting through.
const FATAL_CLOSE = {
  4000: "displaced by another connection (single-inhabitant rule)",
  4001: "unauthorized — wrong/missing secret",
  4002: "unsupported protocol version",
  4004: "first message was not a valid hello",
};

let eventCount = 0;
let ws = null;
let stopping = false;

function connect() {
  console.log(dim(`[capture] connecting to ${url}${secret ? " (with secret)" : ""}…`));
  ws = new WebSocket(url);

  ws.on("open", () => {
    const hello = { type: "hello", protocolVersion: 1 };
    if (secret) hello.secret = secret;
    ws.send(JSON.stringify(hello));
    console.log(dim(`[capture] socket open, hello sent`));
  });

  ws.on("message", (data) => {
    let ev;
    try {
      ev = JSON.parse(data.toString());
    } catch {
      console.log(`${dim(t())} ${red("non-JSON frame:")} ${data.toString().slice(0, 200)}`);
      return;
    }
    eventCount++;
    console.log(`${dim(t())} ${render(ev)}`);
  });

  ws.on("close", (code, reason) => {
    const r = reason?.toString() || "";
    if (stopping) return;
    if (FATAL_CLOSE[code]) {
      console.log(red(`[capture] closed (code ${code}) → ${FATAL_CLOSE[code]}. not retrying.`));
      process.exit(1);
    }
    console.log(yellow(`[capture] disconnected (code ${code}${r ? `, "${r}"` : ""}); reconnecting in 2s… (events so far: ${eventCount})`));
    setTimeout(() => { if (!stopping) connect(); }, 2000);
  });

  // Pre-open connection failures (bridge not up yet) land here, then close fires.
  ws.on("error", (err) => console.log(dim(`[capture] socket error: ${err.message}`)));
}

process.on("SIGINT", () => {
  stopping = true;
  console.log(dim(`\n[capture] bye — ${eventCount} events seen.`));
  try { ws?.close(1000, "capture done"); } catch {}
  process.exit(0);
});

connect();

function render(ev) {
  switch (ev.type) {
    case "welcome": {
      const c = ev.character || {};
      const drv = ev.driver ? ` · driver=${ev.driver === "human" ? red(ev.driver) : yellow(ev.driver)}` : "";
      return `${bold("welcome")} — ${cyan(c.name)} ${c.job} lv${c.level}, ${c.world}/${c.dataCenter} · mode=${ev.mode}${drv}`;
    }
    case "zone_change":
      return `${bold("zone_change")} — ${ev.from ?? "?"} → ${cyan(ev.to)} (#${ev.territoryId})`;

    case "mode_change":
      return `${bold("mode_change")} → ${yellow(ev.mode)}`;

    case "driver_change":
      return `${bold("driver_change")} → ${ev.driver === "human" ? red(bold(ev.driver)) + " (egi benched, still perceiving)" : yellow(ev.driver) + " (egi has the wheel)"}`;

    case "activity":
      return `${bold("activity")} → ${ev.busy ? yellow("busy") + (ev.kind ? ` (${ev.kind})` : "") : dim("free")}`;

    case "help_requested":
      return `${bold(red("help_requested"))} reason=${yellow(ev.reason)}${ev.message ? ` — "${ev.message}"` : ""}`;

    case "dialogue": {
      const head = ev.scene ? `dialogue · ${ev.scene}` : "dialogue";
      const lines = (ev.lines || [])
        .map((l) => `      ${l.speaker ? cyan(l.speaker) + ": " : ""}${JSON.stringify(l.text)}`)
        .join("\n");
      const opts = ev.options
        ? "\n   options:\n" + ev.options.map((o) => `      ${o.index}: ${o.text}`).join("\n")
        : "";
      return `${bold(head)} (${(ev.lines || []).length} line(s)${ev.options ? ", CHOICE" : ""})\n${lines}${opts}`;
    }

    case "cutscene": {
      const lines = (ev.lines || [])
        .map((l) => `      ${l.speaker ? cyan(l.speaker) + ": " : ""}${JSON.stringify(l.text)}`)
        .join("\n");
      return `${bold(`cutscene chunk ${ev.chunk}`)}${ev.more ? " (more…)" : " (final)"}\n${lines}`;
    }

    case "danger": {
      const thr = ev.threat ? ` — ${ev.threat.name} @ ${ev.threat.distance?.toFixed?.(1)}m` : "";
      return red(bold(`⚠ danger`)) + ` reason=${ev.reason} response=${yellow(ev.response)}${thr}`;
    }

    case "combat_state":
      return `${bold("combat_state")} — inCombat=${ev.inCombat}`;
    case "hp_changed":
      return dim(`hp_changed — ${ev.hpPercent}%`);
    case "chat":
      return `${bold("chat")} [${ev.channel}] ${cyan(ev.sender)}${ev.world ? "@" + ev.world : ""}: ${ev.text}`;
    case "location":
      return dim(`location — (${ev.x?.toFixed(1)}, ${ev.y?.toFixed(1)}, ${ev.z?.toFixed(1)}) ${ev.zone}`);
    case "entity_nearby": {
      const hostiles = (ev.entities || []).filter((e) => e.hostile).length;
      return dim(`entity_nearby — ${ev.entities?.length ?? 0} entity(ies), ${hostiles} hostile`);
    }
    case "command_ack":
      return `${bold("command_ack")} id=${ev.commandId} status=${ev.status}${ev.code ? ` code=${ev.code}` : ""}`;
    case "error":
      return red(`error — ${ev.code}: ${ev.message}`);
    default:
      return `${ev.type} ${dim(JSON.stringify(ev))}`;
  }
}
