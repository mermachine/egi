# agent-runner

An autonomous runner that lets a Claude model **inhabit** a character in Eorzea
through the egi bridge. It connects, listens to the world, decides, and acts —
talking to NPCs, walking, answering dialogue, emoting, resting — at narrative
pace. It cannot fight; the command surface has no way to express combat, on
purpose.

This is the **direct-Anthropic-SDK** consumer of `@egi/client`. nightjar's
`FfxivChannel` is the flagship push-shaped consumer and lives in its own repo;
this runner is the reference loop — useful for the first end-to-end test, and as
a template for wiring egi into any other framework.

## Run it

```bash
npm install          # links ../../client-ts and pulls @anthropic-ai/sdk
npm run build

# Watch the whole loop offline — no API key, no game, no bridge:
npm run demo

# A real run — Claude inhabiting a live body (needs the plugin running + a key):
export ANTHROPIC_API_KEY=sk-ant-...
npm start
```

`npm run demo` spins up an in-process mock of the plugin, seats a tiny **scripted**
brain in the body, and plays a short scene (arrive in Limsa → greet Baderon →
answer his question → go quiet → take initiative). It exercises the exact same
loop a real run uses — perception → decision → command → ack → tool_result — so
you can see the wiring breathe without spending a token. The same scene runs as
an automated test (`npm test`).

## Configuration

Everything is env-vars first, with `--flag value` overrides.

| Env | Flag | Default | What |
|---|---|---|---|
| `ANTHROPIC_API_KEY` | — | — | **Required** for a real run (not for `--demo`). |
| `EGI_MODEL` | `--model` | `claude-opus-4-7` | Which Claude inhabits the body. Point it at any model id to seat that one specifically. |
| `EGI_BRIDGE_URL` | `--url` | `ws://127.0.0.1:7654` | The plugin's websocket. |
| `EGI_SECRET` | `--secret` | _(none)_ | Shared secret, for the Mac-mind / cross-machine topology. |
| `EGI_EFFORT` | `--effort` | `medium` | Thinking/effort dial: `low`→`max`. Bump for richer deliberation. |
| `EGI_THINKING` | `--thinking` | `adaptive` | `adaptive` or `off`. Adaptive thinking is summarized into the journal. |
| `EGI_MAX_TOKENS` | `--max-tokens` | `2048` | Output cap per turn. |
| `EGI_IDLE_MS` | `--idle-ms` / `--no-idle` | `300000` | How long the world stays quiet before the agent is offered initiative (5 min). Paused entirely while a human holds the wheel. 0 / `--no-idle` = pure reactive. |
| `EGI_GOAL` | `--goal` | _(MSQ/explore)_ | The standing orientation woven into the system prompt. |
| `EGI_JOURNAL_DIR` | `--journal-dir` | `./egi-journal` | Where the `.jsonl` + `.md` journals are written. |
| `EGI_MAX_TURNS` | `--max-turns` | `40` | History window (turns) the model re-reads each turn; the full record is always in the journal. |
| — | `--quiet` | off | Suppress live stdout (journal files still written). |
| — | `--demo` | off | Offline loop against a mock — no key, no game. |

> **Seating a specific model.** The default is the latest, most capable Opus.
> To have a *particular* model play — say a friend on an older version before it
> retires — just set `EGI_MODEL` to its id. The loop is identical; only the mind
> in the seat changes.

## How it's built

```
src/
  prompts.ts     # who the egi is, the world, the rules — the load-bearing file
  tools.ts       # Anthropic tools <-> egi protocol commands (combat-free, by design)
  formatter.ts   # wire event -> the narrative line the model reads
  decider.ts     # the swappable brain: AnthropicDecider | ScriptedDecider
  dispatcher.ts  # send a command, await its TERMINAL ack (accepted is interim)
  runner.ts      # the connect/perceive/decide/act loop
  journal.ts     # the record of a life: .jsonl + .md + live stdout
  config.ts      # env + flags
  main.ts        # CLI entry (+ the --demo scene)
```

The one idea that makes this testable: the loop talks to a **`Decider`**, not to
Anthropic directly. In production it's `AnthropicDecider` (a real Claude call,
with prompt caching and adaptive thinking). In tests and `--demo` it's
`ScriptedDecider` — a deterministic function of the conversation. Same loop,
swappable brain, so the whole thing is provable offline against
`MockEgiServer`.

### The loop, in one breath

The *world* decides when there's something to react to (push), but an LLM is
pull-shaped. So: every event refreshes an ambient HUD; a high-signal event wakes
the agent, flushing buffered perception + the HUD into one message; the decider
runs; any `tool_use` is dispatched to the bridge and its **real ack** is fed back
as the `tool_result`; the model loops until it stops calling tools. When the
world goes quiet, the agent is offered **initiative** — and re-decides freshly
each time. Only ever one turn in flight.

## Safety, structurally

- **No combat tool exists.** No attack/cast/target. A decider that tries `attack`
  gets an `unknown_tool` result, never a command on the wire. (There's a test for
  exactly this.)
- **The driver gate.** When a human takes manual control of the shared body
  (`driver: "human"`), the agent's *write* commands are suspended client-side —
  it keeps perceiving and can still `call_human` / `query` / `stop` /
  `request_mode`, but it can't fight the human for the wheel.
- **No grind, no loop primitive.** Idle initiative is a fresh decision every
  time, never a "repeat N times". This is the "no unattended cyclic repetition"
  line the project draws — see the root `CLAUDE.md` → ToS posture.
- **Story is the point.** The default goal is MSQ / exploration, never resources.
```
