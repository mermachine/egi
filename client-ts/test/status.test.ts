import { describe, expect, it } from "vitest";
import {
  StatusModel,
  renderHud,
  type WelcomeEvent,
  type ZoneChangeEvent,
  type LocationEvent,
  type EntityNearbyEvent,
  type CombatStateEvent,
  type HpChangedEvent,
  type Entity,
} from "../src/index.js";

const ts = () => new Date().toISOString();

const welcome: WelcomeEvent = {
  type: "welcome",
  timestamp: ts(),
  protocolVersion: 1,
  character: { name: "Sho Tani", world: "Leviathan", dataCenter: "Primal", job: "ACN", level: 1 },
  mode: "solo",
  driver: "egi",
};

const inLimsa: ZoneChangeEvent = {
  type: "zone_change",
  timestamp: ts(),
  from: null,
  to: "Limsa Lominsa Lower Decks",
  territoryId: 129,
};

const atPlaza: LocationEvent = {
  type: "location",
  timestamp: ts(),
  x: 24.3,
  y: 0,
  z: 18.0,
  heading: 0,
  zone: "Limsa Lominsa Lower Decks",
};

function entity(name: string, distance: number, hostile = false, kind: Entity["kind"] = "npc"): Entity {
  return { id: name, kind, name, level: null, hostile, distance };
}

describe("StatusModel", () => {
  it("folds identity + mode from welcome", () => {
    const m = new StatusModel();
    m.apply(welcome);
    expect(m.status.character?.name).toBe("Sho Tani");
    expect(m.status.mode).toBe("solo");
  });

  it("tracks zone and position", () => {
    const m = new StatusModel();
    m.apply(inLimsa);
    m.apply(atPlaza);
    expect(m.status.zone).toBe("Limsa Lominsa Lower Decks");
    expect(m.status.position).toEqual({ x: 24.3, y: 0, z: 18.0, heading: 0 });
  });

  it("invalidates stale position/nearby on zone change", () => {
    const m = new StatusModel();
    m.apply(atPlaza);
    m.apply({ type: "entity_nearby", timestamp: ts(), entities: [entity("Baderon", 4)] });
    expect(m.status.position).not.toBeNull();
    expect(m.status.nearby).not.toBeNull();

    m.apply({ type: "zone_change", timestamp: ts(), from: "Limsa Lominsa Lower Decks", to: "Middle La Noscea", territoryId: 134 });
    expect(m.status.zone).toBe("Middle La Noscea");
    expect(m.status.position).toBeNull();
    expect(m.status.nearby).toBeNull();
  });

  it("summarizes nearby with hostiles first and a hostile count", () => {
    const m = new StatusModel();
    const ev: EntityNearbyEvent = {
      type: "entity_nearby",
      timestamp: ts(),
      entities: [entity("Baderon", 2), entity("Wharf Rat", 9, true, "monster")],
    };
    m.apply(ev);
    expect(m.status.nearby?.total).toBe(2);
    expect(m.status.nearby?.hostiles).toBe(1);
    // hostile sorts ahead of the nearer-but-friendly NPC
    expect(m.status.nearby?.notable[0]?.name).toBe("Wharf Rat");
  });

  it("shows HP only in combat and clears it when combat ends", () => {
    const m = new StatusModel();
    const hp: HpChangedEvent = { type: "hp_changed", timestamp: ts(), hpPercent: 55, inCombat: true };
    m.apply(hp);
    expect(m.status.inCombat).toBe(true);
    expect(m.status.hpPercent).toBe(55);

    const end: CombatStateEvent = { type: "combat_state", timestamp: ts(), inCombat: false };
    m.apply(end);
    expect(m.status.inCombat).toBe(false);
    expect(m.status.hpPercent).toBeNull();
  });

  it("ignores narrative events (no ambient effect)", () => {
    const m = new StatusModel();
    m.apply(welcome);
    m.apply({ type: "dialogue", timestamp: ts(), scene: null, lines: [{ speaker: "Tataru", text: "hi" }] });
    // unchanged
    expect(m.status.character?.name).toBe("Sho Tani");
    expect(m.status.zone).toBeNull();
  });
});

describe("renderHud", () => {
  it("renders only known lines (just-connected agent gets one line)", () => {
    const m = new StatusModel();
    m.apply(welcome);
    expect(renderHud(m.status)).toBe("[you are] Sho Tani · ACN 1 · solo");
  });

  it("reproduces the endorsed HUD block", () => {
    const m = new StatusModel();
    m.apply(welcome);
    m.apply(inLimsa);
    m.apply(atPlaza);
    m.apply({
      type: "entity_nearby",
      timestamp: ts(),
      entities: [entity("Baderon", 4), entity("A", 6), entity("B", 7), entity("C", 8)],
    });

    // maxNamed:1 gives the compact "<closest>, N others" shape from the preview.
    expect(renderHud(m.status, { maxNamed: 1 })).toBe(
      [
        "[you are] Sho Tani · ACN 1 · solo",
        "[where]   Limsa Lominsa Lower Decks (24,18)",
        "[near]    Baderon (4m), 3 others",
      ].join("\n"),
    );
  });

  it("adds a combat line with HP while in combat", () => {
    const m = new StatusModel();
    m.apply(welcome);
    m.apply({ type: "hp_changed", timestamp: ts(), hpPercent: 55, inCombat: true });
    expect(renderHud(m.status)).toContain("[combat]  in combat · 55% hp — you cannot fight");
  });

  it("says 'no one nearby' for an empty set", () => {
    const m = new StatusModel();
    m.apply(welcome);
    m.apply({ type: "entity_nearby", timestamp: ts(), entities: [] });
    expect(renderHud(m.status)).toContain("[near]    no one nearby");
  });
});
