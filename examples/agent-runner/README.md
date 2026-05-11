# agent-runner

A minimal end-to-end runner that connects an Anthropic-API-driven agent to
the egi bridge. This is the smallest honest thing that lets a model
inhabit a body in Eorzea: connect, listen, narrate, occasionally act.

> **Status: skeleton / draft.** Files exist for review of *prompt and tool
> shape* before phase 2 of the plugin commits to a particular command
> surface. The runner does not run yet — `tools.ts` references commands
> that are still acked as `not_implemented` server-side. This is
> deliberate: the prompt + tool decisions are the load-bearing ones to
> get right early; the wiring around them is mechanical.

## Layout

```
src/
  prompts.ts    # System prompt: who Egi'ko Tia is, what the world is
  formatter.ts  # Wire event -> narrative chunk the model sees
  tools.ts      # Anthropic tool definitions <-> egi protocol commands
  runner.ts     # The connect / loop / dispatch glue (sketched)
```

If you only have time to look at one file, look at `prompts.ts`. The voice
decisions there propagate everywhere else.

## Why this lives in `examples/`, not at the root

The flagship consumer is `nightjar`'s `FfxivChannel`, which is
push-shaped and lives in nightjar's own repo. This runner is the
direct-Anthropic-SDK fallback: useful for the first end-to-end test,
useful as reference for anyone wiring egi into a different framework,
not the canonical "how you should consume egi long-term."
