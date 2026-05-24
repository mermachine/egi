import { EventEmitter } from "node:events";
import type { AddressInfo } from "node:net";
import WebSocket, { WebSocketServer } from "ws";
import {
  ChatChannel,
  Character,
  Driver,
  EgiCommand,
  EgiEvent,
  HelloCommand,
  Mode,
  PROTOCOL_VERSION,
  WelcomeEvent,
} from "./types.js";

export interface MockEgiServerOptions {
  /** Port to bind. Pass 0 for an ephemeral port (recommended for tests). */
  port?: number;
  /** Required secret. Empty string disables auth. */
  secret?: string;
  /** Initial character returned in `welcome`. */
  character?: Character;
  /** Initial mode. */
  mode?: Mode;
  /** Initial driver (who holds the wheel). Defaults to "egi". */
  driver?: Driver;
  /**
   * How long a newly-connected socket has to send a valid `hello` before it
   * is closed. Until a socket completes the handshake it is not promoted to
   * the active client and cannot displace an already-embodied agent.
   * Default: 10s.
   */
  handshakeTimeoutMs?: number;
}

const DEFAULT_CHARACTER: Character = {
  name: "Egi'ko Tia",
  world: "Sargatanas",
  dataCenter: "Aether",
  job: "ACN",
  level: 1,
};

type ServerListenerMap = {
  hello: (hello: HelloCommand) => void;
  command: (command: EgiCommand) => void;
  connected: () => void;
  disconnected: () => void;
  error: (err: Error) => void;
};

/**
 * In-process mock of the egi plugin server side. Lets us develop and test the
 * client (and any consumer) without needing the actual game running.
 *
 *   const server = new MockEgiServer({ port: 0 });
 *   const port = await server.start();
 *   server.emit({ type: "dialogue", scene: null, lines: [{ speaker: "Tataru", text: "..." }] });
 *   await server.stop();
 *
 * The mock accepts exactly one connected client at a time (matching the real
 * plugin's design) and emits `command`/`hello` events for whatever the client
 * sends.
 */
export class MockEgiServer extends EventEmitter {
  private wss: WebSocketServer | null = null;
  private client: WebSocket | null = null;
  private readonly pending: Set<WebSocket> = new Set();
  private readonly secret: string;
  private character: Character;
  private mode: Mode;
  private driver: Driver;
  private readonly preferredPort: number;
  private readonly handshakeTimeoutMs: number;

  constructor(opts: MockEgiServerOptions = {}) {
    super();
    this.preferredPort = opts.port ?? 0;
    this.secret = opts.secret ?? "";
    this.character = opts.character ?? DEFAULT_CHARACTER;
    this.mode = opts.mode ?? "solo";
    this.driver = opts.driver ?? "egi";
    this.handshakeTimeoutMs = opts.handshakeTimeoutMs ?? 10_000;
  }

  override on<K extends keyof ServerListenerMap>(event: K, listener: ServerListenerMap[K]): this {
    return super.on(event, listener as (...args: unknown[]) => void);
  }

  override off<K extends keyof ServerListenerMap>(event: K, listener: ServerListenerMap[K]): this {
    return super.off(event, listener as (...args: unknown[]) => void);
  }

  override once<K extends keyof ServerListenerMap>(event: K, listener: ServerListenerMap[K]): this {
    return super.once(event, listener as (...args: unknown[]) => void);
  }

  /** Start listening. Resolves with the bound port. */
  async start(): Promise<number> {
    if (this.wss) throw new Error("already started");

    return new Promise<number>((resolve, reject) => {
      const wss = new WebSocketServer({ port: this.preferredPort, host: "127.0.0.1" });
      this.wss = wss;

      wss.on("listening", () => {
        const addr = wss.address() as AddressInfo;
        resolve(addr.port);
      });

      wss.on("error", (err) => {
        if (!this.wss) return;
        this.emit("error", err);
        reject(err);
      });

      wss.on("connection", (ws) => {
        // A new socket is NOT the active client until it presents a valid
        // `hello`. This prevents random connections (port scanners, buggy
        // reconnect loops, hostile processes) from kicking a live agent.
        // See protocol/README.md and issue #1.
        this.pending.add(ws);

        const handshakeTimer = setTimeout(() => {
          if (this.pending.has(ws)) {
            ws.close(4003, "handshake timeout");
          }
        }, this.handshakeTimeoutMs);

        const onPendingMessage = (raw: WebSocket.RawData) => {
          this.handleHandshake(ws, raw, handshakeTimer, onPendingMessage);
        };

        ws.on("message", onPendingMessage);
        ws.on("close", () => {
          clearTimeout(handshakeTimer);
          this.pending.delete(ws);
          if (this.client === ws) {
            this.client = null;
            this.emit("disconnected");
          }
        });
        ws.on("error", (err) => this.emit("error", err));
      });
    });
  }

  /** Stop the server and close any active client. */
  async stop(): Promise<void> {
    const wss = this.wss;
    if (!wss) return;
    this.wss = null;
    if (this.client) {
      this.client.close(1001, "shutting down");
      this.client = null;
    }
    for (const ws of this.pending) {
      ws.close(1001, "shutting down");
    }
    this.pending.clear();
    return new Promise<void>((resolve, reject) => {
      wss.close((err) => (err ? reject(err) : resolve()));
    });
  }

  /** Emit an arbitrary event to the connected client (or drop if none connected). */
  emitEvent(event: EmitEventInput): void {
    if (!this.client || this.client.readyState !== WebSocket.OPEN) return;
    const full = {
      ...event,
      timestamp: event.timestamp ?? new Date().toISOString(),
    } as unknown as EgiEvent;
    this.client.send(JSON.stringify(full));
  }

  /** Convenience: change mode and emit a mode_change event. */
  setMode(mode: Mode): void {
    this.mode = mode;
    this.emitEvent({ type: "mode_change", mode });
  }

  /** Convenience: change driver and emit a driver_change event. */
  setDriver(driver: Driver): void {
    this.driver = driver;
    this.emitEvent({ type: "driver_change", driver });
  }

  // -------- Convenience scenario helpers, useful in tests / dev --------

  simulateNpcGreeting(speaker = "Tataru", text = "Welcome back! How was your day?"): void {
    // A one-line dialogue scene block (no choice → options omitted).
    this.emitEvent({ type: "dialogue", scene: null, lines: [{ speaker, text }] });
  }

  simulateZoneChange(to: string, territoryId = 134, from: string | null = null): void {
    this.emitEvent({ type: "zone_change", from, to, territoryId });
  }

  simulateChat(sender: string, text: string, channel: ChatChannel = "say"): void {
    this.emitEvent({ type: "chat", sender, text, channel, world: null });
  }

  simulateCombatStart(): void {
    this.emitEvent({ type: "combat_state", inCombat: true });
  }

  simulateCombatEnd(): void {
    this.emitEvent({ type: "combat_state", inCombat: false });
  }

  // -------------------------------------------------------------------

  /**
   * Handle the first message from a pending socket. Must be a valid `hello`;
   * anything else closes the pending socket without affecting the active
   * client. Promotes the pending socket to active on success.
   */
  private handleHandshake(
    ws: WebSocket,
    raw: WebSocket.RawData,
    handshakeTimer: NodeJS.Timeout,
    onPendingMessage: (raw: WebSocket.RawData) => void,
  ): void {
    let parsed: unknown;
    try {
      parsed = JSON.parse(raw.toString());
    } catch {
      ws.close(4004, "expected hello (malformed JSON)");
      return;
    }
    if (!isObject(parsed) || parsed.type !== "hello") {
      ws.close(4004, "expected hello as first message");
      return;
    }
    const hello = parsed as unknown as HelloCommand;
    if (this.secret !== "" && hello.secret !== this.secret) {
      ws.close(4001, "unauthorized");
      return;
    }
    if (typeof hello.protocolVersion !== "number" || hello.protocolVersion > PROTOCOL_VERSION) {
      ws.close(4002, "unsupported protocol version");
      return;
    }

    // Valid hello — promote this socket. Only NOW do we displace any
    // existing active client (single-inhabitant rule).
    clearTimeout(handshakeTimer);
    this.pending.delete(ws);
    ws.off("message", onPendingMessage);

    if (this.client && this.client !== ws) {
      this.client.close(4000, "replaced");
    }
    this.client = ws;
    ws.on("message", (next) => this.handleActiveMessage(next));

    this.emit("hello", hello);
    this.emit("connected");

    const welcome: WelcomeEvent = {
      type: "welcome",
      timestamp: new Date().toISOString(),
      protocolVersion: PROTOCOL_VERSION,
      character: this.character,
      mode: this.mode,
      driver: this.driver,
    };
    ws.send(JSON.stringify(welcome));
  }

  /**
   * Handle a message from the already-handshaked active client. Anything
   * other than a malformed payload is treated as a command for emit.
   */
  private handleActiveMessage(raw: WebSocket.RawData): void {
    let parsed: unknown;
    try {
      parsed = JSON.parse(raw.toString());
    } catch {
      this.emit("error", new Error("client sent malformed JSON"));
      return;
    }
    if (!isObject(parsed) || typeof parsed.type !== "string") {
      this.emit("error", new Error("client sent message without 'type' field"));
      return;
    }
    if (parsed.type === "hello") {
      // Spec violation: hello after handshake. Surface as an error but
      // don't kill the connection — the agent may have a bug we can survive.
      this.emit("error", new Error("client sent duplicate hello after handshake"));
      return;
    }
    this.emit("command", parsed as unknown as EgiCommand);
  }
}

/**
 * Distributive Omit so that `EmitEventInput` lets each event variant supply
 * its own field set with `timestamp` made optional, instead of collapsing
 * the union into the intersection of common keys.
 */
type DistributiveOmit<T, K extends keyof T> = T extends unknown ? Omit<T, K> : never;
type EmitEventInput = DistributiveOmit<EgiEvent, "timestamp"> & { timestamp?: string };

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}
