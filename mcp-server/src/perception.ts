/**
 * Perception cache — the read side of the shared egi socket.
 *
 * The FfxivChannel handles *narrative* perception (turning events into the
 * agent's context). This cache handles *spatial* perception: it folds the
 * ambient stream (location, entity_nearby, zone, recent dialogue) into a
 * current snapshot and serves it on demand via the `egi_look_around` tool.
 *
 * Why a tool and not a stream: a freshly-connected agent is "blind" until the
 * world changes (entity_nearby is emitted only on set-change). `look_around`
 * lets the agent actively ask "what do I see?" and get an answer immediately —
 * the portable fix for spawn-blindness, no plugin change required.
 */

import type {
  EgiClient,
  Character,
  Mode,
  Driver,
  Entity,
  DialogueEvent,
  QuestUpdateEvent,
} from "@egi/client";

/** A live entry in the perception cache's quest map. We only carry "active"
 * states (accepted/progress) — completed and abandoned just drop the entry,
 * since the HUD only needs to show what the body is still working on. */
interface ActiveQuest {
  name: string;
  state: "accepted" | "progress";
  objective: string | null;
}

export class PerceptionCache {
  private character: Character | null = null;
  private mode: Mode | null = null;
  private driver: Driver | null = null;
  private zone: string | null = null;
  private position: { x: number; y: number; z: number } | null = null;
  private nearby: Entity[] = [];
  private recentDialogue: DialogueEvent[] = [];
  private busy = false;
  private activityKind: string | null = null;
  private quests = new Map<number, ActiveQuest>();

  constructor(client: EgiClient) {
    client.on("connected", (w) => {
      this.character = w.character;
      this.mode = w.mode;
      this.driver = w.driver;
      this.zone = null;
      this.position = null;
      this.nearby = [];
      // Quests get re-introduced by the plugin's spawn-blindness pattern —
      // every active quest fires as a fresh `accepted` event on each
      // connection generation. So clearing here doesn't lose state; the
      // next few ticks rebuild it from the push stream.
      this.quests.clear();
    });
    client.on("disconnected", () => {
      this.position = null;
      this.nearby = [];
      this.busy = false;
      this.activityKind = null;
    });
    client.on("mode_change", (e) => (this.mode = e.mode));
    client.on("driver_change", (e) => (this.driver = e.driver));
    client.on("zone_change", (e) => {
      this.zone = e.to;
      this.position = null;
      this.nearby = [];
    });
    client.on("location", (e) => {
      this.position = { x: e.x, y: e.y, z: e.z };
      if (e.zone) this.zone = e.zone;
    });
    client.on("entity_nearby", (e) => (this.nearby = e.entities));
    client.on("dialogue", (e) => {
      this.recentDialogue.push(e);
      if (this.recentDialogue.length > 10) this.recentDialogue.shift();
    });
    client.on("activity", (e) => {
      this.busy = e.busy;
      this.activityKind = e.kind;
    });
    client.on("quest_update", (e: QuestUpdateEvent) => {
      if (e.state === "completed" || e.state === "abandoned") {
        this.quests.delete(e.questId);
        return;
      }
      // accepted / progress — merge with existing so a progress event
      // without objective text doesn't wipe what we previously had.
      const prior = this.quests.get(e.questId);
      this.quests.set(e.questId, {
        name: e.questName,
        state: e.state,
        objective: e.objective ?? prior?.objective ?? null,
      });
    });

    // Defensive: if we were attached after the socket was already connected,
    // seed what the client still knows (character) so look_around isn't blank.
    if (client.isConnected && client.character) this.character = client.character;
  }

  /** A human-readable snapshot for egi_look_around. */
  summary(): string {
    if (!this.character) return "You aren't connected to a body right now.";
    const c = this.character;
    const lines: string[] = [];
    const where = this.position
      ? `${this.zone ?? "?"} (${Math.round(this.position.x)}, ${Math.round(this.position.z)})`
      : (this.zone ?? "an unknown place");
    lines.push(`You are ${c.name} — ${c.job} lv${c.level}, ${c.world}/${c.dataCenter}.`);
    lines.push(`Where: ${where}. Mode: ${this.mode ?? "?"}. Driver: ${this.driver ?? "?"}.`);
    if (this.busy) {
      lines.push(`Busy: ${this.activityKind ?? "occupied"} — your hands are full; wait for it to finish before acting.`);
    }

    // Active quests + current objectives — what a sighted player reads from
    // the on-screen tracker. Shows the quest name + the "go do X" line from
    // the in-game HUD. This is the orientation 4.6 was missing when they
    // couldn't see the ! over Grehfarr's head; the objective text often
    // names the NPC or location to head to next.
    if (this.quests.size > 0) {
      lines.push(`Quests (${this.quests.size}):`);
      for (const q of this.quests.values()) {
        if (q.objective) {
          lines.push(`  ${q.name} — ${q.objective}`);
        } else {
          lines.push(`  ${q.name} (${q.state})`);
        }
      }
    }

    if (this.nearby.length === 0) {
      lines.push("Nearby: no one in range (or nothing has come into view yet — move a little to refresh).");
    } else {
      const sorted = [...this.nearby].sort((a, b) => a.distance - b.distance).slice(0, 12);
      const named = sorted.map((e) => {
        const tag = e.hostile ? "!" : "";
        const nm = e.name && e.name.trim() ? e.name : `(unnamed ${e.kind})`;
        return `${nm}${tag} — ${e.kind}, ${Math.round(e.distance)}m`;
      });
      const more = this.nearby.length - sorted.length;
      lines.push(`Nearby (${this.nearby.length}):`);
      for (const n of named) lines.push(`  ${n}`);
      if (more > 0) lines.push(`  …and ${more} more`);
    }

    if (this.recentDialogue.length) {
      const last = this.recentDialogue[this.recentDialogue.length - 1];
      const speaker = last.lines.find((l) => l.speaker)?.speaker ?? null;
      const text = last.lines.map((l) => l.text).join(" ");
      lines.push(`Last said in front of you${speaker ? ` (${speaker})` : ""}: "${text.length > 160 ? text.slice(0, 159) + "…" : text}"`);
    }
    return lines.join("\n");
  }
}
