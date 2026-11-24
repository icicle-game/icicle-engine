// PROTOTYPE: message catalog + en-XA pseudo-locale + one signal, the shape the i18n decision fixed.
import { createSignal } from "solid-js";

const plural = (n: number, one: string, other: string) =>
  new Intl.PluralRules("en-US").select(n) === "one" ? one : other;
const num = (n: number) => new Intl.NumberFormat("en-US").format(n);

export const enUS = {
  common: { ok: "OK", cancel: "Cancel", apply: "Apply", close: "Close", loading: "Loading…" },
  keys: { ctrl: "Ctrl", shift: "Shift", alt: "Alt", del: "Delete", space: "Space" },
  commands: {
    fileNew: "New Scene",
    fileOpen: "Open Scene…",
    fileSave: "Save",
    fileSaveAs: "Save As…",
    editUndo: "Undo",
    editRedo: "Redo",
    entitySpawn: "Spawn Entity",
    entityDespawn: "Despawn Entity",
    viewFocusSelection: "Focus Selection",
    viewGizmoAxes: "Gizmo Axes",
    viewGizmoWorld: "World",
    viewGizmoLocal: "Local",
    viewMaximizePanel: "Maximize Panel",
    viewRestorePanel: "Restore Panel",
    viewResetLayout: "Reset Layout",
    runRun: "Run",
    runStop: "Stop",
    runPause: "Pause",
    runResume: "Resume",
    runStep: "Step",
    helpShortcuts: "Keyboard Shortcuts",
    helpDevTools: "Toggle Developer Tools",
    helpPseudo: "Pseudo-localize (en-XA)",
  },
  shell: {
    menuFile: "File",
    menuEdit: "Edit",
    menuView: "View",
    menuRun: "Run",
    menuHelp: "Help",
    menubarLabel: "Main menu",
    runControlsLabel: "Run controls",
    unsavedLabel: "Unsaved changes",
    openRequiresShell: "Needs the desktop app to show a file dialog.",
    playing: "Playing",
    paused: "Paused",
    modeEdit: "Edit",
    modePlay: "Play",
    appRunning: "Running",
    appPaused: "Paused",
    statusMode: (p: { mode: string; status: string }): string => `${p.mode} · ${p.status}`,
    playOutdated: "Game code changed. Stop and Run again to use it.",
    counts: (p: { errors: number; warnings: number }): string =>
      `${plural(p.errors, `${num(p.errors)} error`, `${num(p.errors)} errors`)}, ${plural(p.warnings, `${num(p.warnings)} warning`, `${num(p.warnings)} warnings`)}. Show Console`,
    recoverTitle: (p: { scene: string; time: string }): string =>
      `${p.scene} has unsaved changes recovered from ${p.time}.`,
    recoverHint: "Keep them, or revert to the file on disk?",
    recoverKeep: "Keep Changes",
    recoverRevert: "Revert to File",
    sceneFile: "Scene file",
  },
  dock: {
    closePanel: (p: { title: string }): string => `Close ${p.title}`,
    close: "Close",
    maximize: "Maximize",
    restore: "Restore",
    float: "Float",
    dock: "Dock",
    moreTabs: "More tabs",
    opened: (p: { title: string }): string => `${p.title} opened`,
    closed: (p: { title: string }): string => `${p.title} closed`,
    maximized: (p: { title: string }): string => `${p.title} maximized`,
    restored: (p: { title: string }): string => `${p.title} restored`,
    floated: (p: { title: string }): string => `${p.title} is floating`,
    docked: (p: { title: string }): string => `${p.title} docked`,
  },
  tree: {
    title: "Entities",
    empty: "No Entities yet. Spawn one with +.",
    searchPlaceholder: "Filter Entities",
    hidden: "Hidden",
    treeLabel: "Entities in the Scene",
  },
  viewport: {
    title: "Viewport",
    move: "Move",
    rotate: "Rotate",
    scale: "Scale",
    gizmoMode: "Gizmo mode",
    axes: "Gizmo axes",
    focus: "Focus Selection",
    camera: "Perspective",
    frameTime: (p: { ms: number }): string =>
      `${new Intl.NumberFormat("en-US", { maximumFractionDigits: 1, minimumFractionDigits: 1 }).format(p.ms)} ms`,
    toolbarLabel: "Viewport tools",
  },
  inspector: {
    title: "Inspector",
    empty: "Select an Entity to inspect it.",
    sceneInstance: (p: { scene: string }): string => `Instance of ${p.scene}`,
    addComponent: "Add Component",
    componentMenu: (p: { component: string }): string => `${p.component} options`,
    poseTitle: "Pose Preview",
    poseClip: "Clip",
    posePlay: "Play Clip",
    posePause: "Pause Clip",
    poseTime: "Time",
    poseTimeLabel: "Preview time in seconds",
    poseLoop: "Loop",
    poseHint: "Previews the pose in the Viewport only; the Scene is not changed.",
  },
  assets: {
    title: "Assets",
    refresh: "Refresh Assets",
    searchPlaceholder: "Filter files",
    empty: "No source files in the asset root.",
    noSelection: "Select a file to see how it imports.",
    imported: "Imported",
    failed: "Import failed",
    importer: "Importer",
    kind: "Kind",
    size: "Size",
    sizeValue: (p: { bytes: number }): string =>
      new Intl.NumberFormat("en-US", {
        style: "unit",
        unit: p.bytes >= 1e6 ? "megabyte" : "kilobyte",
        maximumFractionDigits: 1,
      }).format(p.bytes >= 1e6 ? p.bytes / 1e6 : p.bytes / 1e3),
    dependencies: "Dependencies",
    subAssets: "Sub-assets",
    importSettings: "Import Settings",
    warnings: (p: { count: number }): string => plural(p.count, "1 warning", `${num(p.count)} warnings`),
    breadcrumbLabel: "Folder",
    filesLabel: "Files",
  },
  console: {
    title: "Console",
    levelAll: "All",
    levelWarn: "Warnings & errors",
    levelError: "Errors",
    levelFilter: "Show",
    clear: "Clear Console",
    empty: "No messages.",
    appEdit: "Edit",
    appPlay: "Play",
    logLabel: "Log messages",
  },
};

export type Messages = typeof enUS;

const accents: Record<string, string> = Object.fromEntries(
  [..."abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ"].map((c, i) => [
    c,
    [..."àƀçðéƒĝĥîĵķĺɱñöƥǫŕšţûṽŵẋýžÀƁÇÐÉƑĜĤÎĴĶĹṀÑÖƤǪŔŠŢÛṼŴẊÝŽ"][i] ?? c,
  ]),
);
const pseudoText = (t: string) =>
  `[${[...t].map((c) => accents[c] ?? c).join("")} ${"~".repeat(Math.max(1, Math.ceil(t.length * 0.4)))}]`;
function pseudoValue(value: unknown): unknown {
  if (typeof value === "string") return pseudoText(value);
  if (typeof value === "function")
    return (...a: unknown[]) => pseudoValue((value as (...a: unknown[]) => unknown)(...a));
  if (typeof value === "object" && value !== null)
    return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, pseudoValue(v)]));
  return value;
}

export type Locale = "en-US" | "en-XA";
const catalogs: Record<Locale, Messages> = { "en-US": enUS, "en-XA": pseudoValue(enUS) as Messages };

const initial: Locale = new URLSearchParams(location.search).get("locale") === "en-XA" ? "en-XA" : "en-US";
const [active, setActive] = createSignal<Locale>(initial);
document.documentElement.lang = initial;

export const m = (): Messages => catalogs[active()];
export const locale = (): Locale => active();
export function setLocale(next: Locale): void {
  setActive(next);
  document.documentElement.lang = next;
}
