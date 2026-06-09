import { EventEmitter } from "node:events";
import { randomUUID } from "node:crypto";
import WebSocket from "ws";
import {
  EgiEvent,
  EgiEventType,
  EgiCommand,
  HelloCommand,
  WelcomeEvent,
  PROTOCOL_VERSION,
} from "./types.js";

export interface EgiClientOptions {
  /** ws:// URL of the egi plugin's websocket server. */
  url: string;
  /** Shared secret for the hello handshake. Empty string disables auth. */
  secret?: string;
  /** Override the protocol version sent in `hello`. Defaults to PROTOCOL_VERSION. */
  protocolVersion?: number;
  /** Connect timeout in ms (waiting for `welcome` after `hello`). Default 10s. */
  handshakeTimeoutMs?: number;
}

type EventListenerMap = {
  // generic taps
  event: (event: EgiEvent) => void;
  connected: (welcome: WelcomeEvent) => void;
  disconnected: (info: { code: number; reason: string }) => void;
  error: (err: Error) => void;
} & {
  // typed per-event-type taps
  [K in EgiEventType]: (event: Extract<EgiEvent, { type: K }>) => void;
};

/**
 * Client for the egi protocol. Connects to a Dalamud-side websocket server,
 * performs the hello/welcome handshake, then streams events out and lets the
 * caller send commands in.
 *
 * Lifecycle:
 *   const client = new EgiClient({ url, secret });
 *   client.on("dialogue", e => ...);
 *   await client.connect();
 *   await client.send({ type: "emote", id: "...", emote: "wave" });
 *   await client.close();
 */
export class EgiClient extends EventEmitter {
  private ws: WebSocket | null = null;
  private readonly url: string;
  private readonly secret: string;
  private readonly protocolVersion: number;
  private readonly handshakeTimeoutMs: number;
  private welcome: WelcomeEvent | null = null;

  constructor(opts: EgiClientOptions) {
    super();
    this.url = opts.url;
    this.secret = opts.secret ?? "";
    this.protocolVersion = opts.protocolVersion ?? PROTOCOL_VERSION;
    this.handshakeTimeoutMs = opts.handshakeTimeoutMs ?? 10_000;
  }

  /** Typed `on` so listeners are inferred per event type. */
  override on<K extends keyof EventListenerMap>(event: K, listener: EventListenerMap[K]): this {
    return super.on(event, listener as (...args: unknown[]) => void);
  }

  override off<K extends keyof EventListenerMap>(event: K, listener: EventListenerMap[K]): this {
    return super.off(event, listener as (...args: unknown[]) => void);
  }

  override once<K extends keyof EventListenerMap>(event: K, listener: EventListenerMap[K]): this {
    return super.once(event, listener as (...args: unknown[]) => void);
  }

  /** True if the handshake has completed and the socket is open. */
  get isConnected(): boolean {
    return this.ws?.readyState === WebSocket.OPEN && this.welcome !== null;
  }

  get character(): WelcomeEvent["character"] | null {
    return this.welcome?.character ?? null;
  }

  /**
   * Open the websocket, send `hello`, wait for `welcome`. Resolves on
   * successful handshake, rejects on socket failure or handshake timeout.
   */
  async connect(): Promise<WelcomeEvent> {
    if (this.ws) throw new Error("already connected");

    const ws = new WebSocket(this.url);
    this.ws = ws;

    return new Promise<WelcomeEvent>((resolve, reject) => {
      let settled = false;

      // On any handshake failure, drop the dead socket so connect() can be
      // called again. Without this, this.ws stays set after a miss and every
      // subsequent connect() throws "already connected" — permanently wedging
      // reconnection (and any agent-initiated reconnect) until process restart.
      const fail = (err: Error) => {
        if (settled) return;
        settled = true;
        cleanup();
        if (this.ws === ws) this.ws = null;
        reject(err);
      };

      const timeout = setTimeout(() => {
        // terminate() on a still-connecting socket emits an 'error' event
        // ("WebSocket was closed before the connection was established"). Our
        // handshake error listener is about to be removed by fail()→cleanup(),
        // so absorb it here or the unhandled 'error' crashes the host process.
        // The rejection from fail() communicates the failure.
        ws.once("error", () => {});
        ws.terminate();
        fail(new Error(`handshake timed out after ${this.handshakeTimeoutMs}ms`));
      }, this.handshakeTimeoutMs);

      const onOpen = () => {
        const hello: HelloCommand = {
          type: "hello",
          secret: this.secret,
          protocolVersion: this.protocolVersion,
        };
        ws.send(JSON.stringify(hello));
      };

      const onMessage = (raw: WebSocket.RawData) => {
        let parsed: unknown;
        try {
          parsed = JSON.parse(raw.toString());
        } catch {
          return; // ignore malformed; the welcome handshake will time out if it's stuck
        }
        if (!isObject(parsed) || typeof parsed.type !== "string") return;
        if (parsed.type === "welcome") {
          const welcome = parsed as unknown as WelcomeEvent;
          settled = true;
          this.welcome = welcome;
          cleanup();
          this.attachStreamHandlers(ws);
          this.emit("connected", welcome);
          this.emit("event", welcome);
          resolve(welcome);
        }
        // any other event before welcome is dropped — the protocol promises welcome first
      };

      const onError = (err: Error) => fail(err);

      const onClose = (code: number, reason: Buffer) =>
        fail(new Error(`socket closed during handshake (${code}: ${reason.toString()})`));

      const cleanup = () => {
        clearTimeout(timeout);
        ws.off("open", onOpen);
        ws.off("message", onMessage);
        ws.off("error", onError);
        ws.off("close", onClose);
      };

      ws.on("open", onOpen);
      ws.on("message", onMessage);
      ws.on("error", onError);
      ws.on("close", onClose);
    });
  }

  /** Send a command. Returns the assigned id (auto-generated if not provided). */
  async send(command: Omit<EgiCommand, "id"> & { id?: string }): Promise<string> {
    if (!this.ws || this.ws.readyState !== WebSocket.OPEN) {
      throw new Error("not connected");
    }
    const id = command.id ?? randomUUID();
    const full = { ...command, id } as EgiCommand;
    this.ws.send(JSON.stringify(full));
    return id;
  }

  /** Close the connection cleanly. */
  async close(code = 1000, reason = "client closed"): Promise<void> {
    const ws = this.ws;
    if (!ws) return;
    if (ws.readyState === WebSocket.CLOSED) {
      this.ws = null;
      return;
    }
    return new Promise<void>((resolve) => {
      ws.once("close", () => {
        this.ws = null;
        this.welcome = null;
        resolve();
      });
      ws.close(code, reason);
    });
  }

  private attachStreamHandlers(ws: WebSocket): void {
    ws.on("message", (raw) => {
      let parsed: unknown;
      try {
        parsed = JSON.parse(raw.toString());
      } catch (err) {
        this.emit("error", new Error(`failed to parse event: ${(err as Error).message}`));
        return;
      }
      if (!isEgiEvent(parsed)) {
        this.emit(
          "error",
          new Error(`received message without recognized 'type' field: ${JSON.stringify(parsed).slice(0, 200)}`),
        );
        return;
      }
      this.emit("event", parsed);
      this.emit(parsed.type, parsed as never);
    });

    ws.on("close", (code, reason) => {
      this.welcome = null;
      this.ws = null;
      this.emit("disconnected", { code, reason: reason.toString() });
    });

    ws.on("error", (err) => {
      this.emit("error", err);
    });
  }
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function isEgiEvent(value: unknown): value is EgiEvent {
  return isObject(value) && typeof value.type === "string" && typeof value.timestamp === "string";
}
