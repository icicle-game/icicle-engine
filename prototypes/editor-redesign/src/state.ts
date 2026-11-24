// PROTOTYPE: fake Editor state. Everything lives in memory; nothing talks to an App.
import { createSignal } from "solid-js";

export type Mode = "edit" | "play";
export type Level = "error" | "warn" | "info" | "debug";

export interface EntityNode {
  readonly id: string;
  readonly name: string;
  readonly hidden?: boolean;
  readonly children?: readonly EntityNode[];
}

export const entities: readonly EntityNode[] = [
  { id: "e1", name: "Main Camera" },
  { id: "e2", name: "Sun" },
  {
    id: "e3",
    name: "Environment",
    children: [
      { id: "e4", name: "Ground" },
      {
        id: "e5",
        name: "Rock Cluster",
        children: [
          { id: "e6", name: "rock_01" },
          { id: "e7", name: "rock_02" },
          { id: "e8", name: "rock_03", hidden: true },
        ],
      },
      { id: "e9", name: "Fog Volume", hidden: true },
    ],
  },
  {
    id: "e10",
    name: "Player",
    children: [
      { id: "e11", name: "Body" },
      { id: "e12", name: "Weapon Socket" },
    ],
  },
  {
    id: "e13",
    name: "Enemies",
    children: [
      { id: "e14", name: "Slime" },
      { id: "e15", name: "Slime (1)" },
      { id: "e16", name: "Slime (2)" },
    ],
  },
  { id: "e17", name: "宝箱 Treasure Chest" },
  { id: "e18", name: "UI Root" },
];

export function findEntity(id: string, list: readonly EntityNode[] = entities): EntityNode | undefined {
  for (const e of list) {
    if (e.id === id) return e;
    const hit = e.children && findEntity(id, e.children);
    if (hit) return hit;
  }
}

export const [mode, setMode] = createSignal<Mode>("edit");
export const [paused, setPaused] = createSignal(false);
export const [selection, setSelection] = createSignal<string | undefined>("e10");
export const [expanded, setExpanded] = createSignal<ReadonlySet<string>>(new Set(["e3", "e5", "e10"]));
export const [gizmo, setGizmo] = createSignal<"move" | "rotate" | "scale">("move");
export const [axes, setAxes] = createSignal<"world" | "local">("world");
export const [unsaved] = createSignal(true);
export const [showRecovery, setShowRecovery] = createSignal(
  !new URLSearchParams(location.search).has("noprompt"),
);

export interface AssetFile {
  readonly path: string;
  readonly kind: "folder" | "scene" | "model" | "texture" | "clip" | "material" | "script" | "audio";
  readonly size?: number;
  readonly error?: string;
  readonly importer?: string;
  readonly deps?: readonly string[];
  readonly subs?: readonly string[];
  readonly warnings?: number;
}

export const assetFiles: readonly AssetFile[] = [
  { path: "characters", kind: "folder" },
  { path: "environment", kind: "folder" },
  { path: "arena.scene.json", kind: "scene", size: 18_420, importer: "scene", deps: ["characters/hero.glb", "environment/rocks.glb", "materials/ground.material.json"] },
  {
    path: "characters/hero.glb", kind: "model", size: 2_481_152, importer: "gltf",
    deps: ["textures/hero_albedo.png", "textures/hero_normal.png"],
    subs: ["#Body", "#Armature", "#Idle", "#Run", "#Jump"], warnings: 1,
  },
  { path: "environment/rocks.glb", kind: "model", size: 912_004, importer: "gltf", subs: ["#rock_01", "#rock_02", "#rock_03"] },
  { path: "textures/hero_albedo.png", kind: "texture", size: 1_048_576, importer: "image" },
  { path: "textures/rock_normal.png", kind: "texture", size: 4_194_304, importer: "image", error: "Unsupported PNG bit depth 16 in a normal map; re-export as 8-bit." },
  { path: "materials/ground.material.json", kind: "material", size: 612, importer: "material", deps: ["textures/ground_albedo.png"] },
  { path: "anim/slime_bounce.clip.json", kind: "clip", size: 3_904, importer: "clip" },
  { path: "audio/footstep.ogg", kind: "audio", size: 48_211, importer: "audio" },
  { path: "game/spin.ts", kind: "script", size: 1_204, importer: "module" },
];
export const [assetSel, setAssetSel] = createSignal<string | undefined>("characters/hero.glb");

export interface LogEntry {
  readonly seq: number;
  readonly at: number;
  readonly app?: Mode;
  readonly level: Level;
  readonly source: string;
  readonly message: string;
}
const t0 = new Date(2026, 10, 23, 14, 2, 11).getTime();
const seed: LogEntry[] = [
  { seq: 1, at: t0, app: "edit", level: "info", source: "host", message: "App edit started (WebGPU, 1 worker)." },
  { seq: 2, at: t0 + 412, app: "edit", level: "info", source: "assets", message: "Imported 42 assets in 380 ms." },
  { seq: 3, at: t0 + 590, app: "edit", level: "warn", source: "assets", message: "characters/hero.glb: 2 vertices share a joint weight of 0; normalized." },
  { seq: 4, at: t0 + 611, app: "edit", level: "error", source: "assets", message: "textures/rock_normal.png: Unsupported PNG bit depth 16 in a normal map." },
  { seq: 5, at: t0 + 1_204, app: "edit", level: "debug", source: "render", message: "Render graph compiled: 14 passes, 3 culled." },
  { seq: 6, at: t0 + 3_880, level: "error", source: "editor", message: "world.apply failed: Entity 0x2f is not in this World." },
  { seq: 7, at: t0 + 9_410, app: "edit", level: "info", source: "scene", message: "Saved arena.scene.json (18.4 kB)." },
];
export const [logs, setLogs] = createSignal<readonly LogEntry[]>(seed);
export const [logFilter, setLogFilter] = createSignal<"all" | "warn" | "error">("all");

const playLogs: Omit<LogEntry, "seq" | "at">[] = [
  { app: "play", level: "info", source: "host", message: "App play started from the Edit World (hash 9f3c…e1)." },
  { app: "play", level: "info", source: "game", message: "Player spawned at (0, 0, 0)." },
  { app: "play", level: "warn", source: "physics", message: "Slime (2) fell below y = -50; despawned." },
];

export function run(): void {
  if (mode() === "play") {
    setMode("edit");
    setPaused(false);
    return;
  }
  setMode("play");
  setPaused(false);
  const start = t0 + 61_000;
  setLogs((l) => [...l, ...playLogs.map((e, i) => ({ ...e, seq: l.length + i + 1, at: start + i * 900 }))]);
}
