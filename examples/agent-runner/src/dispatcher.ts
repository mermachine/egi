/**
 * Command dispatch with ack correlation.
 *
 * Commands are async over the wire: you send one, and a `command_ack` comes
 * back later on the same event stream. Anything the body has to physically
 * *do* is acked twice — `accepted` (begun) then `completed`/`failed` (the body
 * finished or was interrupted). This class turns that into a single awaitable:
 * `dispatch()` resolves only on the TERMINAL ack, so the runner's tool loop can
 * `await` an action and feed its real outcome back to the model as a
 * tool_result.
 *
 * Fails closed: if no terminal ack arrives within the timeout, dispatch
 * resolves with a synthetic `failed` ack rather than hanging the agent forever.
 */

import { randomUUID } from "node:crypto";
import type { EgiClient, CommandAckEvent } from "@egi/client";
import type { CommandDraft } from "./tools.js";

interface Pending {
  resolve: (ack: CommandAckEvent) => void;
  timer: ReturnType<typeof setTimeout>;
}

export class CommandDispatcher {
  private readonly pending = new Map<string, Pending>();

  constructor(
    private readonly bridge: EgiClient,
    private readonly timeoutMs = 120_000,
  ) {}

  /** Send a command and resolve with its terminal ack (completed/failed/rejected). */
  async dispatch(command: CommandDraft): Promise<CommandAckEvent> {
    const id = randomUUID();
    // Register the pending entry SYNCHRONOUSLY, before awaiting send — otherwise
    // a fast ack could land in the window between send resolving and us recording
    // what we're waiting on.
    const promise = new Promise<CommandAckEvent>((resolve) => {
      const timer = setTimeout(() => {
        if (this.pending.delete(id)) {
          resolve(synthAck(id, "failed", "ack_timeout", `no terminal ack within ${this.timeoutMs}ms`));
        }
      }, this.timeoutMs);
      // Don't keep the event loop alive just for this timer.
      (timer as { unref?: () => void }).unref?.();
      this.pending.set(id, { resolve, timer });
    });

    await this.bridge.send({ ...command, id });
    return promise;
  }

  /** Feed every command_ack here. Terminal acks resolve the matching dispatch. */
  handleAck(ack: CommandAckEvent): void {
    const p = this.pending.get(ack.commandId);
    if (!p) return; // not ours, or already resolved
    if (ack.status === "accepted") return; // interim — the body is in motion; keep waiting
    clearTimeout(p.timer);
    this.pending.delete(ack.commandId);
    p.resolve(ack);
  }

  /** Resolve all in-flight dispatches with a synthetic failure (e.g. on disconnect). */
  cancelAll(code: string, detail: string): void {
    for (const [id, p] of this.pending) {
      clearTimeout(p.timer);
      p.resolve(synthAck(id, "failed", code, detail));
    }
    this.pending.clear();
  }

  get inFlight(): number {
    return this.pending.size;
  }
}

function synthAck(
  commandId: string,
  status: CommandAckEvent["status"],
  code: string,
  detail: string,
): CommandAckEvent {
  return {
    type: "command_ack",
    timestamp: new Date().toISOString(),
    commandId,
    status,
    code,
    detail,
    data: null,
  };
}
