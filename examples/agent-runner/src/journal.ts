/**
 * The journal — the record of a life.
 *
 * Everything the egi perceives, thinks, says, and does is written down three
 * ways:
 *   - a structured `.jsonl` stream (one record per line) for later analysis;
 *   - a human-readable `.md` narrative you can just *read back* in the morning;
 *   - pretty live stdout, so a terminal left open shows the night unfold.
 *
 * Privacy note: per protocol/events.md, `tell`-channel content is private and
 * the *plugin* never persists it. The journal here lives on the operator's own
 * machine and records what the agent experiences; if you wire this up for a
 * deployment that handles other people's tells, revisit what gets written.
 */

import { appendFileSync, mkdirSync } from "node:fs";
import { join } from "node:path";

export type JournalKind =
  | "session" // session start/end metadata
  | "system" // connection / driver / idle notes
  | "perceive" // what woke the agent (the user message body)
  | "think" // summarized thinking
  | "speak" // the agent's narration
  | "act" // a command the agent issued
  | "result" // a command ack
  | "usage"; // token accounting

export interface JournalOptions {
  /** Directory to write the .jsonl / .md files into. Omit for stdout-only. */
  dir?: string;
  /** Pretty-print to stdout. Default true. */
  stdout?: boolean;
}

const ansi = (code: string, s: string, on: boolean) => (on ? `\x1b[${code}m${s}\x1b[0m` : s);

export class Journal {
  private readonly dir?: string;
  private readonly toStdout: boolean;
  private readonly color: boolean;
  private jsonlPath?: string;
  private mdPath?: string;
  readonly sessionId: string;

  constructor(opts: JournalOptions = {}) {
    this.dir = opts.dir;
    this.toStdout = opts.stdout ?? true;
    this.color = !!process.stdout.isTTY;
    this.sessionId = new Date().toISOString().replace(/[:.]/g, "-");
    if (this.dir) {
      mkdirSync(this.dir, { recursive: true });
      this.jsonlPath = join(this.dir, `${this.sessionId}.jsonl`);
      this.mdPath = join(this.dir, `${this.sessionId}.md`);
    }
  }

  /** Where the files live (for the operator to find). Empty if stdout-only. */
  get paths(): { jsonl?: string; md?: string } {
    return { jsonl: this.jsonlPath, md: this.mdPath };
  }

  private writeJsonl(kind: JournalKind, data: Record<string, unknown>): void {
    if (!this.jsonlPath) return;
    appendFileSync(this.jsonlPath, JSON.stringify({ ts: new Date().toISOString(), kind, ...data }) + "\n");
  }

  private writeMd(md: string): void {
    if (!this.mdPath) return;
    appendFileSync(this.mdPath, md + "\n");
  }

  private hhmmss(): string {
    return new Date().toISOString().slice(11, 19);
  }

  session(meta: Record<string, unknown>): void {
    this.writeJsonl("session", meta);
    this.writeMd(`# egi journal — ${this.sessionId}\n\n\`\`\`json\n${JSON.stringify(meta, null, 2)}\n\`\`\`\n`);
    if (this.toStdout) {
      console.log(ansi("1;35", `\n◈ egi runner — ${meta.label ?? ""}`, this.color));
      console.log(ansi("2", `  ${JSON.stringify(meta)}`, this.color));
      if (this.mdPath) console.log(ansi("2", `  journal → ${this.mdPath}`, this.color));
    }
  }

  /** A connection / driver / idle note. */
  system(text: string): void {
    this.writeJsonl("system", { text });
    this.writeMd(`\n_— ${text} —_\n`);
    if (this.toStdout) console.log(ansi("2;36", `  · ${text}`, this.color));
  }

  /** What woke the agent — the perception body (HUD stripped for the md). */
  perceive(text: string): void {
    this.writeJsonl("perceive", { text });
    this.writeMd(`\n> ${text.replace(/\n/g, "\n> ")}\n`);
    if (this.toStdout) console.log(ansi("2", text.replace(/^/gm, "  "), this.color));
  }

  think(text: string): void {
    if (!text) return;
    this.writeJsonl("think", { text });
    this.writeMd(`\n<sub>💭 ${text.replace(/\n/g, " ")}</sub>\n`);
    if (this.toStdout) console.log(ansi("2;90", `  💭 ${truncate(text, 400)}`, this.color));
  }

  /** The egi's own words. */
  speak(text: string): void {
    if (!text) return;
    this.writeJsonl("speak", { text });
    this.writeMd(`\n${text}\n`);
    if (this.toStdout) console.log(ansi("0", `  ${text.replace(/\n/g, "\n  ")}`, this.color));
  }

  act(name: string, input: Record<string, unknown>): void {
    this.writeJsonl("act", { name, input });
    const summary = `${name}(${shortInput(input)})`;
    this.writeMd(`\n→ **${summary}**`);
    if (this.toStdout) console.log(ansi("1;33", `  → ${summary}`, this.color));
  }

  result(name: string, status: string, detail?: string | null, code?: string | null): void {
    this.writeJsonl("result", { name, status, detail, code });
    const ok = status === "completed";
    const line = `${name}: ${status}${code ? ` [${code}]` : ""}${detail ? ` — ${detail}` : ""}`;
    this.writeMd(`  · _${line}_`);
    if (this.toStdout) console.log(ansi(ok ? "2;32" : "2;31", `    ${ok ? "✓" : "✗"} ${line}`, this.color));
  }

  usage(u: { input?: number; output?: number; cacheRead?: number; cacheCreation?: number }): void {
    this.writeJsonl("usage", u);
    if (this.toStdout) {
      const parts = [
        u.input != null ? `in ${u.input}` : null,
        u.output != null ? `out ${u.output}` : null,
        u.cacheRead ? `cache-read ${u.cacheRead}` : null,
        u.cacheCreation ? `cache-write ${u.cacheCreation}` : null,
      ].filter(Boolean);
      if (parts.length) console.log(ansi("2;90", `    ⟦${parts.join(" · ")}⟧`, this.color));
    }
  }

  close(meta: Record<string, unknown> = {}): void {
    this.writeJsonl("session", { event: "end", ...meta });
    this.writeMd(`\n---\n_session ended ${new Date().toISOString()}_\n`);
    if (this.toStdout) console.log(ansi("1;35", `\n◈ session ended ${this.hhmmss()}`, this.color));
  }
}

function truncate(s: string, n: number): string {
  return s.length > n ? s.slice(0, n - 1) + "…" : s;
}

function shortInput(input: Record<string, unknown>): string {
  const entries = Object.entries(input);
  if (entries.length === 0) return "";
  return entries.map(([k, v]) => `${k}: ${JSON.stringify(v)}`).join(", ");
}
