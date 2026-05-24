import { describe, expect, it } from "vitest";
import type { EgiEvent } from "@egi/client";
import { formatEvent } from "../src/formatter.js";

const ts = "2026-05-24T00:00:00.000Z";

describe("formatEvent", () => {
  it("wakes on driver_change and explains the bench (and the freedom)", () => {
    const human = formatEvent({ type: "driver_change", timestamp: ts, driver: "human" } as EgiEvent);
    expect(human?.shouldWake).toBe(true);
    expect(human?.text).toMatch(/taken the wheel/i);
    expect(human?.text).toMatch(/still perceive/i);

    const egi = formatEvent({ type: "driver_change", timestamp: ts, driver: "egi" } as EgiEvent);
    expect(egi?.shouldWake).toBe(true);
    expect(egi?.text).toMatch(/wheel again/i);
  });

  it("notes in the welcome line when a human already holds the wheel", () => {
    const benched = formatEvent({
      type: "welcome",
      timestamp: ts,
      protocolVersion: 1,
      character: { name: "Egi'ko Tia", world: "Sargatanas", dataCenter: "Aether", job: "ACN", level: 1 },
      mode: "solo",
      driver: "human",
    } as EgiEvent);
    expect(benched?.text).toMatch(/riding along/i);

    const free = formatEvent({
      type: "welcome",
      timestamp: ts,
      protocolVersion: 1,
      character: { name: "Egi'ko Tia", world: "Sargatanas", dataCenter: "Aether", job: "ACN", level: 1 },
      mode: "solo",
      driver: "egi",
    } as EgiEvent);
    expect(free?.text).not.toMatch(/riding along/i);
  });

  it("treats a dialogue scene with options as a waking turn and lists the choices", () => {
    const f = formatEvent({
      type: "dialogue",
      timestamp: ts,
      scene: "Close to Home",
      lines: [{ speaker: "Tataru", text: "Welcome back!" }],
      options: [
        { index: 0, text: "It was good." },
        { index: 1, text: "Don't ask." },
      ],
    } as EgiEvent);
    expect(f?.shouldWake).toBe(true);
    expect(f?.text).toMatch(/0: It was good\./);
    expect(f?.text).toMatch(/1: Don't ask\./);
  });

  it("does not wake on ambient location / entity_nearby", () => {
    expect(formatEvent({ type: "location", timestamp: ts, x: 1, y: 0, z: 2, heading: 0, zone: "Limsa" } as EgiEvent)).toBeNull();
    expect(formatEvent({ type: "entity_nearby", timestamp: ts, entities: [] } as EgiEvent)).toBeNull();
  });
});
