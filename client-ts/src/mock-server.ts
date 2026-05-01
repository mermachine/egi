import { EventEmitter } from "node:events";
import type { AddressInfo } from "node:net";
import WebSocket, { WebSocketServer } from "ws";
import {
  ChatChannel,
  Character,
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
 *   server.emit({ type: "dialogue", speaker: "Tataru", text: "...", timestamp: ... });
 *   await server.stop();
 *
 * The mock accepts exactly one connected client at a time (matching the real
 * plugin's design) and emits `command`/`hello` events for whatever the client
 * sends.
 */
export class MockEgiServer extends EventEmitter {
  private wss: WebSocketServer | null = null;
  private client: WebSocket | null = null;
  private readonly secret: string;
  private character: Character;
  private mode: Mode;
  private readonly preferredPort: number;

  constructor(opts: MockEgiServerOptions = {}) {
    super();
    this.preferredPort = opts.port ?? 0;
    this.secret = opts.secret ?? "";
    this.character = opts.character ?? DEFAULT_CHARACTER;
    this.mode = opts.mode ?? "solo";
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
        if (this.client) {
          // single-inhabitant rule: kick the prior connection
          this.client.close(4000, "replaced");
        }
        this.client = ws;
        this.emit("connected");

        ws.on("message", (raw) => this.handleClientMessage(ws, raw));
        ws.on("close", () => {
          if (this.client === ws) this.client = null;
          this.emit("disconnected");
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

  // -------- Convenience scenario helpers, useful in tests / dev --------

  simulateNpcGreeting(speaker = "Tataru", text = "Welcome back! How was your day?"): void {
    this.emitEvent({ type: "dialogue", speaker, text });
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

  private handleClientMessage(ws: WebSocket, raw: WebSocket.RawData): void {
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
      const hello = parsed as unknown as HelloCommand;
      if (this.secret !== "" && hello.secret !== this.secret) {
        ws.close(4001, "unauthorized");
        return;
      }
      if (typeof hello.protocolVersion !== "number" || hello.protocolVersion > PROTOCOL_VERSION) {
        ws.close(4002, "unsupported protocol version");
        return;
      }
      this.emit("hello", hello);
      const welcome: WelcomeEvent = {
        type: "welcome",
        timestamp: new Date().toISOString(),
        protocolVersion: PROTOCOL_VERSION,
        character: this.character,
        mode: this.mode,
      };
      ws.send(JSON.stringify(welcome));
      return;
    }

    // anything else is a command from the agent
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
