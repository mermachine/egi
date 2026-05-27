// Ambient status assembly — the consumer-side "HUD".
//
// The plugin emits location / entity_nearby / hp_changed / combat_state as
// *ambient status*, not narrative (see protocol/events.md, "Status, not
// events: location & entity_nearby"). They must never become their own agent
// turns; instead a consumer folds them into a single current-status snapshot
// and staples that to whatever turn the agent is actually taking. This module
// is that fold.
//
// StatusModel is a tiny reducer: feed it *every* event (waking or not) and
// read `.status` for the latest snapshot. renderHud() turns a snapshot into
// the compact block an agent reads at the top of its turn:
//
//   [you are] Sho Tani · ACN 1 · solo
//   [where]   Limsa Lominsa Lower Decks (24,18)
//   [near]    Baderon (4m), 3 others
//
// The assembly lives here in the shared client so every consumer (nightjar,
// the agent-runner) builds the HUD the same way; only the final rendering is
// the consumer's to override. The "retained as a durable beat on significant
// change" half of the events.md design (zone change, a hostile appearing) is
// *not* this module's job — those already arrive as waking events
// (`zone_change`, `danger`). The HUD is purely the ephemeral now.

import type { Character, Mode, Driver, Entity, EgiEvent } from "./types.js";

export interface Position {
  x: number;
  y: number;
  z: number;
  /** Heading in radians. */
  heading: number;
}

export interface NearbyEntitySummary {
  name: string;
  distance: number;
  hostile: boolean;
  kind: Entity["kind"];
}

export interface NearbySummary {
  /** Total entities the plugin reported in range (already capped plugin-side). */
  total: number;
  hostiles: number;
  /** The closest few, hostiles first — what's worth naming in the HUD. */
  notable: NearbyEntitySummary[];
}

/**
 * The current ambient snapshot. Every field is "last known", null until the
 * relevant event has been seen at least once.
 */
export interface Status {
  character: Character | null;
  mode: Mode | null;
  /** Who holds the wheel. "human" means egi's write commands are suspended. */
  driver: Driver | null;
  zone: string | null;
  position: Position | null;
  nearby: NearbySummary | null;
  /** Last HP percent seen; meaningful mostly in combat, cleared when safe. */
  hpPercent: number | null;
  inCombat: boolean;
  /** True when the body is occupied (cutscene/gather/craft/zoning) — not free to act. */
  busy: boolean;
  /** What it's busy with, or null when free. */
  activity: string | null;
}

export interface RenderHudOptions {
  /** Max entities to name before collapsing the rest into "+N others". Default 3. */
  maxNamed?: number;
}

/** Hostiles first, then nearest — the order worth surfacing in a glance. */
function hostileFirstThenNear(a: Entity, b: Entity): number {
  if (a.hostile !== b.hostile) return a.hostile ? -1 : 1;
  return a.distance - b.distance;
}

function summarizeNearby(entities: Entity[]): NearbySummary {
  const sorted = [...entities].sort(hostileFirstThenNear);
  return {
    total: entities.length,
    hostiles: entities.reduce((n, e) => n + (e.hostile ? 1 : 0), 0),
    // Keep a handful; renderHud decides how many to actually name.
    notable: sorted.slice(0, 5).map((e) => ({
      name: e.name,
      distance: e.distance,
      hostile: e.hostile,
      kind: e.kind,
    })),
  };
}

function freshStatus(): Status {
  return {
    character: null,
    mode: null,
    driver: null,
    zone: null,
    position: null,
    nearby: null,
    hpPercent: null,
    inCombat: false,
    busy: false,
    activity: null,
  };
}

/**
 * Reduces the event stream into a current ambient snapshot. Call apply() on
 * every event; read `status` whenever you want the latest.
 */
export class StatusModel {
  private _status: Status = freshStatus();

  get status(): Readonly<Status> {
    return this._status;
  }

  /**
   * Fold one event into the snapshot. Safe to call on *every* event — only the
   * ambient/identity events change anything; narrative and one-shot events are
   * no-ops here (they flow through the consumer's formatter as turns instead).
   */
  apply(event: EgiEvent): void {
    switch (event.type) {
      case "welcome":
        this._status.character = event.character;
        this._status.mode = event.mode;
        this._status.driver = event.driver;
        break;

      case "mode_change":
        this._status.mode = event.mode;
        break;

      case "driver_change":
        this._status.driver = event.driver;
        break;

      case "activity":
        this._status.busy = event.busy;
        this._status.activity = event.kind;
        break;

      case "zone_change":
        this._status.zone = event.to;
        // A new zone invalidates stale positional context — better to show
        // nothing than last zone's coordinates/neighbours until refreshed.
        this._status.position = null;
        this._status.nearby = null;
        break;

      case "location":
        this._status.position = {
          x: event.x,
          y: event.y,
          z: event.z,
          heading: event.heading,
        };
        if (event.zone) this._status.zone = event.zone;
        break;

      case "entity_nearby":
        this._status.nearby = summarizeNearby(event.entities);
        break;

      case "combat_state":
        this._status.inCombat = event.inCombat;
        // Leaving combat: HP is no longer a live concern, drop it from the HUD.
        if (!event.inCombat) this._status.hpPercent = null;
        break;

      case "hp_changed":
        this._status.hpPercent = event.hpPercent;
        this._status.inCombat = event.inCombat;
        break;

      default:
        // narrative / one-shot events don't alter ambient status
        break;
    }
  }

  /** Discard all accumulated state (e.g. on disconnect/relogin). */
  reset(): void {
    this._status = freshStatus();
  }
}

/** Pad a HUD label so the content columns line up: "[you are] ", "[where]   ". */
function row(label: string, content: string): string {
  return `${label.padEnd(9)} ${content}`;
}

function renderNearby(n: NearbySummary, maxNamed: number): string {
  if (n.total === 0) return "no one nearby";

  const named = n.notable.slice(0, maxNamed).map((e) => {
    const tag = e.hostile ? "!" : "";
    return `${e.name}${tag} (${Math.round(e.distance)}m)`;
  });
  const others = n.total - named.length;
  const parts = [...named];
  if (others > 0) parts.push(`${others} other${others === 1 ? "" : "s"}`);

  let line = parts.join(", ");
  if (n.hostiles > 0) line += ` — ${n.hostiles} hostile`;
  return line;
}

/**
 * Render an ambient snapshot as the compact HUD block stapled to the top of an
 * agent's turn. Lines are emitted only for state that's actually known, so an
 * agent that just connected (character only) gets one line, not a wall of
 * nulls. Coordinates are raw world x/z rounded — note these are NOT the
 * in-game map readout (that needs a per-zone transform we don't do yet); they
 * exist so "did I move" and "roughly where" are legible, nothing finer.
 */
export function renderHud(status: Readonly<Status>, opts: RenderHudOptions = {}): string {
  const maxNamed = opts.maxNamed ?? 3;
  const lines: string[] = [];

  if (status.character) {
    const c = status.character;
    let id = `${c.name} · ${c.job} ${c.level}`;
    if (status.mode) id += ` · ${status.mode}`;
    // Driver is the assumed-default when egi; only worth a line when the human
    // has taken the wheel and egi's actions are suspended (it's still perceiving).
    if (status.driver === "human") id += ` · ⏸ human at the wheel (your actions suspended)`;
    lines.push(row("[you are]", id));
  }

  if (status.zone || status.position) {
    const where = status.position
      ? `${status.zone ?? "?"} (${Math.round(status.position.x)},${Math.round(status.position.z)})`
      : (status.zone ?? "?");
    lines.push(row("[where]", where));
  }

  if (status.nearby) {
    lines.push(row("[near]", renderNearby(status.nearby, maxNamed)));
  }

  // Combat is only worth a HUD line while it's happening.
  if (status.inCombat) {
    const hp = status.hpPercent !== null ? ` · ${status.hpPercent}% hp` : "";
    lines.push(row("[combat]", `in combat${hp} — you cannot fight`));
  }

  // Busy is only worth a line while occupied (cutscene / gather / craft / zoning).
  if (status.busy) {
    lines.push(row("[busy]", `${status.activity ?? "occupied"} — your hands are full`));
  }

  return lines.join("\n");
}
