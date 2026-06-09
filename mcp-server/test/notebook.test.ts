import { describe, expect, it } from "vitest";
import {
  Notebook,
  renderNotebook,
  type NotebookPersistence,
  type NotebookState,
} from "../src/notebook.js";

/** An in-memory persistence double — captures saves, lets us simulate reload. */
function fakePersistence(initial: NotebookState | null = null) {
  let saved: NotebookState | null = initial;
  const saves: NotebookState[] = [];
  return {
    persistence: {
      load: () => saved,
      save: (s: NotebookState) => {
        saved = s;
        saves.push(s);
      },
    } satisfies NotebookPersistence,
    saves,
    current: () => saved,
  };
}

describe("Notebook", () => {
  it("starts empty across all sections", () => {
    const nb = new Notebook();
    expect(nb.read()).toEqual({ objectives: "", progress: "", knowledge: "" });
  });

  it("set replaces a section; append adds a line; clear empties it", () => {
    const nb = new Notebook();
    nb.remember("objectives", "Reach the Mizzenmast and find N'delika.");
    expect(nb.read().objectives).toMatch(/Mizzenmast/);

    nb.remember("objectives", "Speak with N'delika.", "set");
    expect(nb.read().objectives).toBe("Speak with N'delika.");

    nb.remember("progress", "Arrived in Limsa.", "append");
    nb.remember("progress", "Walked to the plaza.", "append");
    expect(nb.read().progress).toBe("Arrived in Limsa.\nWalked to the plaza.");

    nb.remember("progress", "", "clear");
    expect(nb.read().progress).toBe("");
  });

  it("trims content and is independent per section", () => {
    const nb = new Notebook();
    nb.remember("knowledge", "  Baderon runs the Drowning Wench.  ");
    expect(nb.read().knowledge).toBe("Baderon runs the Drowning Wench.");
    expect(nb.read().objectives).toBe("");
  });

  it("read() returns a copy — callers can't mutate internal state", () => {
    const nb = new Notebook();
    nb.remember("objectives", "x");
    const snap = nb.read();
    snap.objectives = "tampered";
    expect(nb.read().objectives).toBe("x");
  });

  it("persists every write and reloads prior state", () => {
    const f = fakePersistence();
    const nb = new Notebook(f.persistence);
    nb.remember("objectives", "Find N'delika.");
    expect(f.saves.length).toBe(1);
    expect(f.current()?.objectives).toBe("Find N'delika.");

    // A fresh Notebook over the same backing recovers the saved state — the
    // survives-summarization property.
    const reloaded = new Notebook(f.persistence);
    expect(reloaded.read().objectives).toBe("Find N'delika.");
  });

  it("folds a partial/legacy saved file onto a full empty notebook", () => {
    // Only one section present on disk — the others must still exist as "".
    const f = fakePersistence({ objectives: "old goal" } as NotebookState);
    const nb = new Notebook(f.persistence);
    expect(nb.read()).toEqual({ objectives: "old goal", progress: "", knowledge: "" });
  });
});

describe("renderNotebook", () => {
  it("nudges toward writing when empty", () => {
    expect(renderNotebook(new Notebook().read())).toMatch(/empty/i);
  });

  it("shows only the filled sections, with headers", () => {
    const nb = new Notebook();
    nb.remember("objectives", "Speak with N'delika.");
    nb.remember("knowledge", "Mizzenmast is the Limsa adventurers' guild.");
    const text = renderNotebook(nb.read());
    expect(text).toMatch(/## Objectives/);
    expect(text).toMatch(/N'delika/);
    expect(text).toMatch(/## Knowledge/);
    expect(text).not.toMatch(/## Progress/); // empty section omitted
  });
});
