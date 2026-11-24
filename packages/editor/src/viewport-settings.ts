/** The user's viewport settings, kept in `settings.toml`: the ground grid, and snapping. */
import { defaultSnap, type SnapSteps } from "./snap.ts";
import { state } from "./state.ts";
import type { UserFiles } from "./user-files.ts";

/** The snap steps each kind's menu offers. */
export const snapPresets = {
  translate: [0.1, 0.25, 0.5, 1, 2, 5, 10],
  rotate: [1, 5, 10, 15, 30, 45, 90],
  scale: [0.01, 0.05, 0.1, 0.25, 0.5],
} as const;

export type SnapKind = keyof typeof snapPresets;

export interface ViewportSettings {
  /** Reactive; whether the cells with an editor camera draw the ground grid. */
  readonly grid: () => boolean;
  /** Reactive; whether a Gizmo drag snaps while Mod is not held. */
  readonly snap: () => boolean;
  /** Reactive; any step above 0, a preset or not. */
  readonly steps: () => SnapSteps;
  /** Shows `change` and keeps it in `settings.toml`, leaving the rest of the file as it was. */
  set(change: { grid?: boolean; snap?: boolean; steps?: Partial<SnapSteps> }): Promise<void>;
  /** Shows what `settings.toml` says, the defaults for what it lacks or holds no such value for. */
  load(): Promise<void>;
}

type Table = Record<string, unknown>;
/** A TOML table, as smol-toml reads one or as made here: no array, and no date either. */
const isTable = (v: unknown): v is Table =>
  typeof v === "object" &&
  v !== null &&
  [null, Object.prototype].includes(Object.getPrototypeOf(v));
/** `parent`'s table `key`, made where it has none. */
const table = (parent: Table, key: string): Table => {
  const found = parent[key];
  if (isTable(found)) return found;
  const made: Table = {};
  parent[key] = made;
  return made;
};

/**
 * In `settings.toml`: `[viewport] grid` (true by default) and `[viewport.snap] enabled` (false),
 * `translate`, `rotate` and `scale`.
 */
export function viewportSettings(prefs: UserFiles): ViewportSettings {
  const now = state({ grid: true, snap: false, steps: defaultSnap });
  return {
    grid: () => now.get().grid,
    snap: () => now.get().snap,
    steps: () => now.get().steps,
    set({ grid, snap, steps }) {
      const was = now.get();
      now.set({
        grid: grid ?? was.grid,
        snap: snap ?? was.snap,
        steps: { ...was.steps, ...steps },
      });
      return prefs.update("settings.toml", (doc) => {
        const viewport = table(doc, "viewport");
        if (grid !== undefined) viewport.grid = grid;
        if (snap === undefined && steps === undefined) return;
        const snapping = table(viewport, "snap");
        if (snap !== undefined) snapping.enabled = snap;
        Object.assign(snapping, steps);
      });
    },
    async load() {
      const { viewport } = await prefs.read("settings.toml");
      const v = isTable(viewport) ? viewport : {};
      const s = isTable(v.snap) ? v.snap : {};
      const step = (kind: SnapKind) => {
        const value = s[kind];
        return typeof value === "number" && value > 0 && Number.isFinite(value)
          ? value
          : defaultSnap[kind];
      };
      now.set({
        grid: typeof v.grid === "boolean" ? v.grid : true,
        snap: typeof s.enabled === "boolean" ? s.enabled : false,
        steps: { translate: step("translate"), rotate: step("rotate"), scale: step("scale") },
      });
    },
  };
}
