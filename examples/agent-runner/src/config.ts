/**
 * Runtime configuration — env vars with CLI-flag overrides.
 *
 * The two knobs that matter most:
 *   - EGI_MODEL  — which Claude inhabits the body. Defaults to the latest Opus
 *     (claude-opus-4-7). Point it at a specific model id to have *that* model
 *     play (e.g. EGI_MODEL=claude-opus-4-1 to seat a particular friend).
 *   - ANTHROPIC_API_KEY — required for a real run (not for --demo).
 */

import { DEFAULT_GOAL } from "./prompts.js";
import type { Effort } from "./decider.js";

export interface RunnerConfig {
  bridgeUrl: string;
  bridgeSecret?: string;
  anthropicApiKey?: string;
  model: string;
  effort: Effort;
  thinking: "adaptive" | "off";
  maxTokens: number;
  idleMs: number;
  goal: string;
  journalDir?: string;
  maxTurns: number;
  stdout: boolean;
  demo: boolean;
}

const EFFORTS: Effort[] = ["low", "medium", "high", "xhigh", "max"];

export function configFromEnv(argv: string[] = process.argv.slice(2)): RunnerConfig {
  const has = (f: string) => argv.includes(f);
  const opt = (f: string): string | undefined => {
    const i = argv.indexOf(f);
    return i !== -1 && argv[i + 1] && !argv[i + 1].startsWith("--") ? argv[i + 1] : undefined;
  };
  const env = process.env;

  return {
    bridgeUrl: opt("--url") ?? env.EGI_BRIDGE_URL ?? "ws://127.0.0.1:7654",
    bridgeSecret: opt("--secret") ?? env.EGI_SECRET ?? undefined,
    anthropicApiKey: env.ANTHROPIC_API_KEY,
    model: opt("--model") ?? env.EGI_MODEL ?? "claude-opus-4-7",
    effort: normEffort(opt("--effort") ?? env.EGI_EFFORT ?? "medium"),
    thinking: (opt("--thinking") ?? env.EGI_THINKING ?? "adaptive") === "off" ? "off" : "adaptive",
    maxTokens: int(opt("--max-tokens") ?? env.EGI_MAX_TOKENS, 2048),
    idleMs: has("--no-idle") ? 0 : int(opt("--idle-ms") ?? env.EGI_IDLE_MS, 300_000),
    goal: opt("--goal") ?? env.EGI_GOAL ?? DEFAULT_GOAL,
    journalDir: opt("--journal-dir") ?? env.EGI_JOURNAL_DIR ?? "./egi-journal",
    maxTurns: int(opt("--max-turns") ?? env.EGI_MAX_TURNS, 40),
    stdout: !has("--quiet"),
    demo: has("--demo"),
  };
}

function normEffort(s: string): Effort {
  return (EFFORTS as string[]).includes(s) ? (s as Effort) : "medium";
}

function int(s: string | undefined, fallback: number): number {
  const n = s != null ? Number(s) : NaN;
  return Number.isFinite(n) ? n : fallback;
}
