import type { JsonValue, WorldOp } from "@icicle-engine/core/protocol-client";
import type { AppSessions, Session } from "./app-sessions.ts";
import { type AssetTarget, type AssetView, assetView, namesIn } from "./asset-browser.ts";
import { assetMutation, droppedAsset, fileAsset } from "./asset-drop.ts";
import { baseName, parentOf } from "./asset-path.ts";
import type { ComponentClipboard } from "./component-clipboard.ts";
import type { DroppedAsset } from "./drag.ts";
import { type Preset, presets } from "./editor-camera.ts";
import { entityRef, topmost } from "./entity-tree.ts";
import type { GizmoAxes, GizmoMode } from "./gizmo.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import {
  fmt,
  type LanguagePreference,
  languagePreferences,
  m,
  matchLocale,
  setLocale,
} from "./i18n/i18n.ts";
import { chordsOf, type KeyOverrides, type KeyScope } from "./keymap.ts";
import {
  type LayoutPreset,
  layoutPresets,
  type PanelId,
  panelIds,
  panelShowTitles,
  type Split,
  splits,
  splitTo,
  type ViewportLayout,
} from "./layout.ts";
import type { MaterialEditor } from "./material-editor.ts";
import { layoutName, type NamedLayouts } from "./named-layouts.ts";
import { chromeTrace, type Profiler, traceFileName } from "./profiler.ts";
import { renderHidingOf } from "./render-hiding.ts";
import { type PickScene, replace } from "./scene-bar.tsx";
import { type State, state } from "./state.ts";
import { type EditorTheme, type Theme, themes } from "./theme/choice.ts";
import type { Timeline } from "./timeline.ts";
import { derived, type Move, moveOps } from "./tree-drop.ts";
import type { QuickPickItem, QuickPickSpec } from "./ui/quick-pick.tsx";
import { type ViewMode, viewModes, viewModeTitles } from "./viewport.ts";
import { type SnapKind, snapPresets, type ViewportSettings } from "./viewport-settings.ts";

/** An action of the Editor that menus, buttons, the Command Palette and key chords all run. */
export interface EditorCommand {
  /** Stable and untranslated, `<subject>.<verb>`; the title's message key is its camelCase. */
  readonly id: CommandId;
  /** Called while rendering, so it may read state: a toggle's title follows it. */
  readonly title: (msg: Messages) => string;
  /** Chords like "Mod+Shift+Z"; the first is the one shown. */
  readonly keys?: readonly string[];
  /** Replaces `keys` on macOS where given. */
  readonly mac?: readonly string[];
  /** "editor" by default. */
  readonly scope?: KeyScope;
  /** Reactive; true by default. A disabled command shows greyed out and does not run. */
  readonly enabled?: () => boolean;
  /** Reactive; why it is disabled, where that is worth telling: its button's tooltip says so. */
  readonly disabledReason?: (msg: Messages) => string | undefined;
  /** Reactive; false hides it from menus, buttons and the palette, and frees its keys. */
  readonly visible?: () => boolean;
  /** Reactive; a checkbox item in menus and `aria-pressed` on its button. */
  readonly checked?: () => boolean;
  /** Whether a checked command is one of a group of which only one is checked: a radio item in menus. */
  readonly radio?: boolean;
  /** Reactive; more about it, as its menu item's tooltip. */
  readonly hint?: (msg: Messages) => string;
  /** Reactive; while true, what it started is under way and its button says so. */
  readonly busy?: () => boolean;
  readonly run: () => Promise<void> | void;
}

export interface EditorCommands {
  readonly list: readonly EditorCommand[];
  /** Throws for an id no command has. */
  get(id: CommandId): EditorCommand;
  /** Reactive; the command's chords on the platform, the user's where they set them, the one shown first. */
  chords(id: CommandId): string[];
  /** Runs the command if it is visible and enabled, reporting what went wrong. */
  execute(id: CommandId): void;
}

/** The commands' ids, but those of the commands that show a panel, which follow the panels. */
export const commandIds = [
  "project.open",
  "project.close",
  "scene.new",
  "scene.open",
  "scene.save",
  "scene.saveAs",
  "edit.undo",
  "edit.redo",
  "entity.spawn",
  "entity.duplicate",
  "entity.despawn",
  "entity.moveUp",
  "entity.moveDown",
  "entity.indent",
  "entity.outdent",
  "inspector.copyComponents",
  "inspector.pasteComponents",
  "palette.open",
  "view.focusSelection",
  "view.localAxes",
  "view.snap",
  "view.grid",
  "view.toggleHidden",
  "view.toggleIsolate",
  "view.showAll",
  "view.stats",
  "view.maximizePanel",
  "view.resetLayout",
  "layout.apply",
  "layout.save",
  "layout.delete",
  "view.popOut",
  "run.toggle",
  "run.togglePause",
  "run.step",
  "assets.refresh",
  "assets.newMaterial",
  "assets.newScene",
  "assets.newFolder",
  "assets.rename",
  "assets.duplicate",
  "assets.delete",
  "assets.cut",
  "assets.paste",
  "assets.extract",
  "assets.reimport",
  "assets.showBrokenRefs",
  "asset.place",
  "asset.applyToSelection",
  "console.clear",
  "profiler.toggleRecord",
  "profiler.toggleLive",
  "profiler.togglePassTiming",
  "profiler.previousFrame",
  "profiler.nextFrame",
  "profiler.latestFrame",
  "profiler.clear",
  "profiler.export",
  "console.clearOnPlay",
  "timeline.playPause",
  "timeline.stepBack",
  "timeline.stepForward",
  "timeline.previousKey",
  "timeline.nextKey",
  "timeline.toStart",
  "timeline.toEnd",
  "timeline.toggleLoop",
  "help.toggleDevTools",
  "shell.focusMenuBar",
] as const;

/** The id of one of the Editor's commands: menus, buttons and `get` take no other. */
export type CommandId =
  | (typeof commandIds)[number]
  | `view.showPanel.${PanelId}`
  | `view.mode.${ViewMode}`
  | `view.split.${Split}`
  | `view.camera.${Preset}`
  | `theme.${Theme}`
  | `gizmo.${GizmoMode}`
  | { [K in SnapKind]: `view.snapStep.${K}.${(typeof snapPresets)[K][number]}` }[SnapKind]
  | "language.system"
  | "language.enUS"
  | "language.zhCN";

/** The Dock as commands work it. */
export interface DockControl {
  /** Opens the panel where it goes by default, or activates it, and focuses it. */
  showPanel(id: PanelId): void;
  /** Lays the Dock out as the preset does, and saves it at once. */
  applyPreset(preset: LayoutPreset): void;
  /** The Layout file's text for the Dock as it is now; none before it is laid out. */
  layout(): string | undefined;
  /**
   * Lays the Dock out as a Layout file's text has it, saved once it stays put; false, leaving the
   * Dock as it was, where it cannot be restored.
   */
  restore(text: string): boolean;
  /** Maximizes the active group, or restores it. */
  toggleMaximize(): void;
  readonly maximized: () => boolean;
  readonly hasActiveGroup: () => boolean;
  /** Pops the active group out into a window of its own, or returns it to the main window. */
  togglePopout(): void;
  /** Reactive; whether the active group is in a window of its own. */
  readonly popped: () => boolean;
  /** Reactive; whether there is an active group and it holds no panel showing an App's canvas. */
  readonly canPopOut: () => boolean;
}

/** What the commands act on: Sessions and the Host through the Apps, the Shell, and UI state. */
export interface CommandContext {
  readonly apps: AppSessions;
  readonly dock: DockControl;
  readonly axes: State<GizmoAxes>;
  /** What the Gizmo does: a session's choice, never saved. */
  readonly gizmo: State<GizmoMode>;
  /** What the focused cell of the Edit App's viewport renders, and the Play App's viewport. */
  readonly viewMode: State<ViewMode>;
  /** How many cells the viewport panel shows, which has the focus, and each one's camera preset. */
  readonly viewportLayout: State<ViewportLayout>;
  /** Whether the viewport shows the statistics of the App it shows. */
  readonly stats: State<boolean>;
  /** The Viewport the viewport commands act on, once set up. */
  readonly viewport: () =>
    | { focusSelection(): Promise<void>; place(asset: DroppedAsset): Promise<void> }
    | undefined;
  readonly console: {
    readonly entries: () => readonly unknown[];
    clear(): void;
    /** Whether the Console is cleared as Play starts. */
    readonly clearOnPlay: State<boolean>;
  };
  /** The shown App's frames, which the Profiler panel shows. */
  readonly profiler: Profiler;
  /** Hands `data` to the browser as a download named `name`: see `download`. */
  readonly saveFile: (name: string, data: Blob) => void;
  readonly palette: { open(): void };
  /** Opens a Quick Pick where the Command Palette opens. */
  readonly quickPick: { open(pick: QuickPickSpec): void };
  /** The user's named Layouts. */
  readonly layouts: NamedLayouts;
  /** Tells the user what a command did, where it does not show. */
  readonly notify: (message: string) => void;
  readonly menuBar: { focus(): void };
  readonly theme: EditorTheme;
  /** The ground grid and snapping, kept in the user's settings. */
  readonly viewportSettings: ViewportSettings;
  /** The user's language preference and where it is kept; without it the language commands are hidden. */
  readonly language?:
    | {
        readonly preference: LanguagePreference;
        /** The system's languages in order, as `navigator.languages` gives them. */
        readonly system: readonly string[];
        save(preference: LanguagePreference): Promise<void>;
      }
    | undefined;
  /** Without it, there is no opening another file or saving to a new one. */
  readonly pickScene?: PickScene | undefined;
  readonly shell?:
    | {
        readonly toggleDevTools?: (() => void) | undefined;
        readonly pickProject?:
          | ((text: { title: string; filterName: string }) => Promise<string | undefined>)
          | undefined;
        readonly openProject?: ((dir: string | undefined) => Promise<void>) | undefined;
      }
    | undefined;
  /** Whether chords are macOS's. */
  readonly mac: boolean;
  /** The user's chords of the commands they rebound. */
  readonly keyOverrides: State<KeyOverrides>;
  readonly clipboard: ComponentClipboard;
  /** The Component whose inspector section holds the focus, if one does. */
  readonly focusedComponent: () => string | undefined;
  /** The Material editor that holds the focus, if one does: Undo and Redo act on its file's history. */
  readonly focusedMaterial: () => MaterialEditor | undefined;
  readonly report: (error: Error) => void;
}

/** Saves `data` as `name` by the browser's own download, which in Electron asks where to save it. */
export function download(doc: Document, name: string, data: Blob): void {
  const a = doc.createElement("a");
  a.href = URL.createObjectURL(data);
  a.download = name;
  doc.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(a.href));
}

/** A menu of the menu bar: command ids, and "-" between groups. */
export interface Menu {
  readonly id: string;
  readonly title: (msg: Messages) => string;
  readonly items: readonly MenuItemId[];
}

/** A command's id, or "-" between groups. */
export type MenuItemId = CommandId | "-";

const showPanelId = (id: PanelId): CommandId => `view.showPanel.${id}`;
const themeId = (theme: Theme): CommandId => `theme.${theme}`;
const themeTitles: Readonly<Record<Theme, (msg: Messages) => string>> = {
  system: (msg) => msg.commands.themeSystem,
  dark: (msg) => msg.commands.themeDark,
  light: (msg) => msg.commands.themeLight,
};
const languageIds: Readonly<Record<LanguagePreference, CommandId>> = {
  system: "language.system",
  "en-US": "language.enUS",
  "zh-CN": "language.zhCN",
};
const languageTitles: Readonly<Record<LanguagePreference, (msg: Messages) => string>> = {
  system: (msg) => msg.commands.languageSystem,
  "en-US": (msg) => msg.commands.languageEnUS,
  "zh-CN": (msg) => msg.commands.languageZhCN,
};
const splitId = (split: Split): CommandId => `view.split.${split}`;
const splitTitles: Readonly<Record<Split, (msg: Messages) => string>> = {
  1: (msg) => msg.commands.viewSplit1,
  2: (msg) => msg.commands.viewSplit2,
  4: (msg) => msg.commands.viewSplit4,
};

export const menus: readonly Menu[] = [
  {
    id: "file",
    title: (msg) => msg.shell.menuFile,
    items: [
      "project.open",
      "project.close",
      "-",
      "scene.new",
      "scene.open",
      "-",
      "scene.save",
      "scene.saveAs",
    ],
  },
  {
    id: "edit",
    title: (msg) => msg.shell.menuEdit,
    items: ["edit.undo", "edit.redo", "-", "entity.spawn", "entity.duplicate", "entity.despawn"],
  },
  {
    id: "view",
    title: (msg) => msg.shell.menuView,
    items: [
      "palette.open",
      "-",
      ...panelIds.map(showPanelId),
      "-",
      "view.focusSelection",
      "view.localAxes",
      "-",
      ...splits.map(splitId),
      "-",
      "view.toggleHidden",
      "view.toggleIsolate",
      "view.showAll",
      "-",
      "view.stats",
      "-",
      "view.maximizePanel",
      "view.popOut",
      "-",
      "layout.apply",
      "layout.save",
      "layout.delete",
      "view.resetLayout",
      "-",
      ...themes.map(themeId),
      "-",
      ...languagePreferences.map((p) => languageIds[p]),
    ],
  },
  {
    id: "run",
    title: (msg) => msg.shell.menuRun,
    items: ["run.toggle", "run.togglePause", "run.step"],
  },
  {
    id: "timeline",
    title: (msg) => msg.timeline.title,
    items: [
      "timeline.playPause",
      "timeline.toggleLoop",
      "-",
      "timeline.toStart",
      "timeline.previousKey",
      "timeline.stepBack",
      "timeline.stepForward",
      "timeline.nextKey",
      "timeline.toEnd",
    ],
  },
  { id: "help", title: (msg) => msg.shell.menuHelp, items: ["help.toggleDevTools"] },
];

/** The viewport header's Layout menu. */
export const layoutMenu: readonly MenuItemId[] = splits.map(splitId);

/** Each camera preset's title. */
export const presetTitles: Readonly<Record<Preset, (msg: Messages) => string>> = {
  perspective: (msg) => msg.commands.viewCameraPerspective,
  top: (msg) => msg.commands.viewCameraTop,
  front: (msg) => msg.commands.viewCameraFront,
  right: (msg) => msg.commands.viewCameraRight,
};

const presetId = (preset: Preset): CommandId => `view.camera.${preset}`;

/** Each Gizmo mode's title, in the order of their buttons and keys. */
export const gizmoTitles: Readonly<Record<GizmoMode, (msg: Messages) => string>> = {
  none: (msg) => msg.commands.gizmoNone,
  translate: (msg) => msg.commands.gizmoTranslate,
  rotate: (msg) => msg.commands.gizmoRotate,
  scale: (msg) => msg.commands.gizmoScale,
};
export const gizmoModes = Object.keys(gizmoTitles) as GizmoMode[];

const snapStepId = (kind: SnapKind, step: number) => `view.snapStep.${kind}.${step}` as CommandId;
const snapKinds = Object.keys(snapPresets) as SnapKind[];
const snapStepTitles: Readonly<
  Record<SnapKind, (msg: Messages) => (p: { step: string }) => string>
> = {
  translate: (msg) => msg.commands.snapTranslateStep,
  rotate: (msg) => msg.commands.snapRotateStep,
  scale: (msg) => msg.commands.snapScaleStep,
};

/** The viewport header's Snap menu: the toggle, then each kind's steps. */
export const snapMenu: readonly MenuItemId[] = [
  "view.snap",
  ...snapKinds.flatMap((kind): MenuItemId[] => [
    "-",
    ...snapPresets[kind].map((step) => snapStepId(kind, step)),
  ]),
];

/** The viewport header's Camera menu. */
export const cameraMenu: readonly MenuItemId[] = presets.map(presetId);

/** The viewport header's View Mode menu. */
export const viewModeMenu: readonly MenuItemId[] = [
  "view.mode.lit",
  "view.mode.unlit",
  "view.mode.lighting",
  "-",
  "view.mode.wireframe",
  "view.mode.litWireframe",
  "-",
  "view.mode.normals",
  "view.mode.depth",
  "view.mode.instances",
];

/** The commands moving the Selection in the tree, keyed as VS Code moves lines and Godot nodes. */
const moves: readonly {
  how: Move;
  id: CommandId;
  key: string;
  title: (msg: Messages) => string;
}[] = [
  { how: "up", id: "entity.moveUp", key: "Alt+ArrowUp", title: (msg) => msg.commands.entityMoveUp },
  {
    how: "down",
    id: "entity.moveDown",
    key: "Alt+ArrowDown",
    title: (msg) => msg.commands.entityMoveDown,
  },
  {
    how: "indent",
    id: "entity.indent",
    key: "Alt+ArrowRight",
    title: (msg) => msg.commands.entityIndent,
  },
  {
    how: "outdent",
    id: "entity.outdent",
    key: "Alt+ArrowLeft",
    title: (msg) => msg.commands.entityOutdent,
  },
];

/** The context menu of a row of the Entity tree, which selects its Entity first. */
export const treeRowMenu: readonly MenuItemId[] = [
  "view.focusSelection",
  "view.toggleHidden",
  "view.toggleIsolate",
  "-",
  "entity.duplicate",
  "entity.despawn",
  "-",
  "entity.moveUp",
  "entity.moveDown",
  "entity.indent",
  "entity.outdent",
];
/** The context menu of the Entity tree outside its rows. */
export const treeBackgroundMenu: readonly MenuItemId[] = ["entity.spawn"];

/** The context menu of a file's row in the asset panel. */
export const assetFileMenu: readonly MenuItemId[] = [
  "asset.place",
  "asset.applyToSelection",
  "-",
  "assets.reimport",
  "-",
  "assets.rename",
  "assets.duplicate",
  "assets.cut",
  "-",
  "assets.delete",
];
/** The context menu of the row of an Asset a file imports to, in the asset panel's details. */
export const assetSubAssetMenu: readonly MenuItemId[] = [
  "asset.place",
  "asset.applyToSelection",
  "-",
  "assets.extract",
];
/** The context menu of a folder's row in the asset panel. */
export const assetFolderMenu: readonly MenuItemId[] = [
  "assets.newMaterial",
  "assets.newScene",
  "assets.newFolder",
  "-",
  "assets.paste",
  "-",
  "assets.rename",
  "assets.cut",
  "-",
  "assets.delete",
];
/** The context menu of the asset panel outside its rows. */
export const assetBackgroundMenu: readonly MenuItemId[] = [
  "assets.newMaterial",
  "assets.newScene",
  "assets.newFolder",
  "-",
  "assets.paste",
  "-",
  "assets.refresh",
];

/**
 * Moves the file or folder of the asset panel's row to `to`, as asset.move does: the open Scene
 * follows its file, the panel's empty folders and open folder follow too, and `notify` tells of the
 * Game code still naming an old path.
 */
export async function moveAsset(
  s: Pick<Session, "assets" | "scene">,
  target: AssetTarget,
  to: string,
  notify: (message: string) => void,
): Promise<void> {
  const view = assetView(s.assets);
  const under = `${target.path}/`;
  const follow = (path: string) =>
    path === target.path ? to : path.startsWith(under) ? to + path.slice(target.path.length) : path;
  // A folder no file is in yet is the panel's alone.
  if (target.kind === "file" || s.assets.paths().some((p) => p.startsWith(under))) {
    const unsaved = s.scene.unsaved();
    const { moved, mentions } = await s.assets.move(target.path, to);
    await s.scene.moved(moved, unsaved);
    if (mentions.length > 0) {
      const lines = mentions
        .slice(0, 3)
        .map((l) => `${l.file}:${l.line}`)
        .join(", ");
      notify(m().assets.movedMentions({ count: mentions.length, lines }));
    }
  }
  view.folders.set(new Set([...view.folders.get()].map(follow)));
  view.folder.set(follow(view.folder.get()));
}

/**
 * The Editor's commands. Each runs through Inspection Methods on a Session, Host Methods, the
 * Shell, or the UI's own state: the Scene file commands on the Edit App's Session, the rest on the
 * Session of the App shown.
 */
/**
 * Each panel's Mod+digit. Keyboard Shortcuts, opened seldom, has none.
 */
const panelDigits: Readonly<Partial<Record<PanelId, number>>> = {
  tree: 1,
  viewport: 2,
  inspector: 3,
  assets: 4,
  console: 5,
  game: 6,
  profiler: 7,
  timeline: 8,
};

export function createEditorCommands(ctx: CommandContext): EditorCommands {
  const { apps, dock, axes, gizmo, stats, viewMode, viewportLayout, pickScene, shell, layouts } =
    ctx;
  /** The items whose label holds what is typed, whatever its case. */
  const matching = (query: string, items: readonly QuickPickItem[]) => {
    const typed = query.trim().toLocaleLowerCase();
    return items.filter((item) => item.label.toLocaleLowerCase().includes(typed));
  };
  const userLayouts = (): QuickPickItem[] =>
    layouts.names().map((name) => ({ id: `user:${name}`, label: name }));
  const play = () => apps.apps().find((a) => a.appId === "play");
  /** Whether a Play App is being created or disposed. */
  const starting = state(false);
  const selected = () => apps.session()?.inspect.selected();
  /** The Edit App's viewport hiding, while the Edit App is shown: Play shows the Game as it is. */
  const hiding = () => {
    const s = apps.edit();
    return apps.shown() === "edit" && s ? renderHidingOf(s.undo) : undefined;
  };
  const selectedRefs = () => apps.session()?.inspect.selection().map(entityRef) ?? [];
  /**
   * What the asset panel's row the commands act on drops, where it is an Asset's row; else what
   * the selected file drops, unless the row is another file's.
   */
  const selectedAsset = () => {
    const assets = apps.session()?.assets;
    const t = assets && assetView(assets).target.get();
    if (t?.kind === "asset") return droppedAsset(t.assetKind as string, t.path);
    const file = assets?.file();
    if (t?.kind === "file" && file?.path !== t.path) return undefined;
    return file && fileAsset(file);
  };
  /** Whether every selected Entity is hidden in the viewport. */
  const allHidden = () => {
    const refs = selectedRefs();
    const hidden = hiding()?.hidden();
    return refs.length > 0 && hidden !== undefined && refs.every((r) => hidden.has(r));
  };
  const editOnly = (msg: Messages) =>
    apps.shown() === "edit" ? undefined : msg.shell.editModeOnly;
  /** Runs `then` on the Session, which the command's `enabled` has made sure of. */
  const shown = (then: (s: Session) => Promise<unknown>) => async () => {
    await then(apps.session() as Session);
  };
  const edit = (then: (s: Session) => Promise<unknown>) => async () => {
    await then(apps.edit() as Session);
  };
  /** Asks the Shell for a Scene file in the Project; none if cancelled. */
  const pick = async (purpose: "open" | "save"): Promise<string | undefined> => {
    const title = purpose === "open" ? m().shell.openSceneTitle : m().shell.saveSceneTitle;
    const picked = await pickScene?.(purpose, { title, filter: m().shell.sceneFilter });
    // Host IO stays within the Project; a path outside it would only fail there.
    if (picked && "outside" in picked)
      throw new Error(m().shell.outsideProjectError({ path: picked.outside }));
    return picked?.path;
  };
  const saveAs = async (s: Session) => {
    const path = await pick("save");
    if (path !== undefined) await s.scene.save(path);
  };
  const showPanel = (id: PanelId): EditorCommand => ({
    id: showPanelId(id),
    title: panelShowTitles[id],
    keys: panelDigits[id] === undefined ? [] : [`Mod+${panelDigits[id]}`],
    scope: "global",
    run: () => dock.showPanel(id),
  });
  const setViewMode = (mode: ViewMode, i: number): EditorCommand => ({
    id: `view.mode.${mode}`,
    title: viewModeTitles[mode],
    keys: [`Alt+${i + 1}`],
    scope: ["viewport"],
    checked: () => viewMode.get() === mode,
    radio: true,
    ...(mode === "normals" && { hint: (msg: Messages) => msg.viewport.viewModeNormalsHint }),
    run: () => viewMode.set(mode),
  });
  // The number pad's keys in Blender and Godot; the digits above the letters work alike.
  const presetKeys: Readonly<Record<Preset, string>> = {
    perspective: "5",
    top: "7",
    front: "1",
    right: "3",
  };
  const focusedPreset = () => {
    const { presets, focused } = viewportLayout.get();
    return presets[focused];
  };
  const setPreset = (preset: Preset): EditorCommand => ({
    id: presetId(preset),
    title: presetTitles[preset],
    keys: [presetKeys[preset]],
    scope: ["viewport"],
    checked: () => focusedPreset() === preset,
    radio: true,
    run: () => {
      const layout = viewportLayout.get();
      const presets = layout.presets.map((p, i) => (i === layout.focused ? preset : p));
      viewportLayout.set({ ...layout, presets });
    },
  });
  // Unity's, Unreal's and Godot's keys.
  const setGizmo = (mode: GizmoMode, i: number): EditorCommand => ({
    id: `gizmo.${mode}`,
    title: gizmoTitles[mode],
    keys: [["Q", "W", "E", "R"][i] as string],
    scope: ["viewport"],
    checked: () => gizmo.get() === mode,
    radio: true,
    run: () => gizmo.set(mode),
  });
  const setSnapStep = (kind: SnapKind, step: number): EditorCommand => ({
    id: snapStepId(kind, step),
    title: (msg) => snapStepTitles[kind](msg)({ step: fmt().number(step) }),
    checked: () => ctx.viewportSettings.steps()[kind] === step,
    radio: true,
    run: () => ctx.viewportSettings.set({ steps: { [kind]: step } }),
  });
  /** The Edit App's timeline, while the Edit App is shown: Play's is read only. */
  const timeline = () => (apps.shown() === "edit" ? apps.edit()?.timeline : undefined);
  const onTimeline = (
    id: CommandId,
    title: (msg: Messages) => string,
    keys: readonly string[],
    run: (t: Timeline) => unknown,
  ): EditorCommand => ({
    id,
    title,
    keys,
    scope: ["timeline"],
    enabled: () => timeline()?.playable() ?? false,
    disabledReason: editOnly,
    run: async () => {
      await run(timeline() as Timeline);
    },
  });
  const setSplit = (split: Split): EditorCommand => ({
    id: splitId(split),
    title: splitTitles[split],
    // During Play the viewport shows the Play App's one Viewport.
    enabled: () => apps.shown() === "edit",
    disabledReason: editOnly,
    checked: () => viewportLayout.get().split === split,
    radio: true,
    run: () => viewportLayout.set(splitTo(viewportLayout.get(), split)),
  });

  /** The asset panel's row its commands act on, in the panel of the App shown. */
  const assetTarget = () => {
    const assets = apps.session()?.assets;
    return assets && assetView(assets).target.get();
  };
  /** The row, if it is a file's or a folder's. */
  const named = (t: AssetTarget | undefined) =>
    t?.kind === "file" || t?.kind === "folder" ? t : undefined;
  /** Where a paste on the row puts what was cut: a file's folder, else the folder itself. */
  const pasteInto = (t: AssetTarget) => (t.kind === "file" ? parentOf(t.path) : t.path);
  /** Where a paste on the row the commands act on moves what was cut; none where it cannot. */
  const pasteTo = (): string | undefined => {
    const s = apps.session();
    const cut = s && assetView(s.assets).cut.get();
    const t = assetTarget();
    if (!cut || !t || t.kind === "asset") return undefined;
    const into = pasteInto(t);
    const from = parentOf(cut.path);
    if (into === from || into === cut.path || into.startsWith(`${cut.path}/`)) return undefined;
    const name = baseName(cut.path);
    return into === "" ? name : `${into}/${name}`;
  };
  // A move in one App would leave the other App's running references behind.
  const filesChangeable = () => apps.shown() === "edit" && apps.session() !== undefined;
  const stopPlay = (msg: Messages) =>
    apps.shown() === "edit" ? undefined : msg.assets.stopPlayToChange;
  /** Where a new file or folder goes: the folder whose row the command acts on, else the one open. */
  const newIn = (view: AssetView) => {
    const t = view.target.get();
    return t && t.kind !== "file" ? t.path : view.folder.get();
  };
  /** Whether the row is the Scene file the Edit World was opened from, or a folder holding it. */
  const holdsOpenScene = (t: AssetTarget) => {
    const open = apps.edit()?.scene.path();
    return open !== undefined && (open === t.path || open.startsWith(`${t.path}/`));
  };
  /** Writes a new authored file where `newIn` says, then selects it and edits its name. */
  const newFile = (
    id: CommandId,
    title: (msg: Messages) => string,
    stem: (msg: Messages) => string,
    ext: string,
    json: (s: Session) => Promise<JsonValue>,
  ): EditorCommand => ({
    id,
    title,
    enabled: filesChangeable,
    disabledReason: stopPlay,
    run: shown(async (s) => {
      const view = assetView(s.assets);
      const path = await s.assets.create(newIn(view), stem(m()), ext, await json(s));
      await s.assets.select(path);
      view.renaming.set({ kind: "file", path });
    }),
  });

  const { profiler } = ctx;
  /** Where the selected frame is among the Profiler's frames; -1 with none selected. */
  const selectedFrame = () => profiler.frames().findIndex((f) => f.step === profiler.selected());
  const hasFrames = () => profiler.frames().length > 0;
  /** Selects the frame `by` after the selected one, which the command's `enabled` has made sure of. */
  const selectBy = (by: number) => () =>
    profiler.select(profiler.frames()[selectedFrame() + by]?.step);

  const setTheme = (theme: Theme): EditorCommand => ({
    id: themeId(theme),
    title: themeTitles[theme],
    checked: () => ctx.theme.get() === theme,
    radio: true,
    run: () => ctx.theme.choose(theme),
  });
  /** The ops moving the Selection of the Session shown by `how`; none when nothing moves. */
  const moveOpsOf = (how: Move) => {
    const s = apps.session();
    return s && moveOps(how, s.inspect.selection(), s.tree.entities(), s.tree.order());
  };
  const moveSelection = ({ how, id, key, title }: (typeof moves)[number]): EditorCommand => ({
    id,
    title,
    keys: [key],
    scope: ["tree"],
    enabled: () => moveOpsOf(how) !== undefined,
    run: shown(async ({ undo }) => {
      const ops = moveOpsOf(how);
      if (ops) await undo.apply(ops);
    }),
  });

  const { language } = ctx;
  const preference = state(language?.preference ?? "system");
  const setLanguage = (choice: LanguagePreference): EditorCommand => ({
    id: languageIds[choice],
    title: languageTitles[choice],
    visible: () => language !== undefined,
    checked: () => preference.get() === choice,
    radio: true,
    async run() {
      if (!language) return;
      preference.set(choice);
      await setLocale(choice === "system" ? matchLocale(language.system) : choice);
      await language.save(choice);
    },
  });

  const list: EditorCommand[] = [
    {
      id: "project.open",
      title: (msg) => msg.commands.projectOpen,
      visible: () => shell?.pickProject !== undefined && shell?.openProject !== undefined,
      async run() {
        const dir = await shell?.pickProject?.({
          title: m().start.pickProjectTitle,
          filterName: m().start.projectFilter,
        });
        if (dir === undefined) return;
        await apps.edit()?.scene.flush();
        await shell?.openProject?.(dir);
      },
    },
    {
      id: "project.close",
      title: (msg) => msg.commands.projectClose,
      visible: () => shell?.openProject !== undefined,
      async run() {
        await apps.edit()?.scene.flush();
        await shell?.openProject?.(undefined);
      },
    },
    {
      id: "scene.new",
      title: (msg) => msg.commands.sceneNew,
      keys: ["Mod+N"],
      scope: "global",
      enabled: () => apps.edit() !== undefined,
      run: edit((s) => replace(s, s.scene.create)),
    },
    {
      id: "scene.open",
      title: (msg) => msg.commands.sceneOpen,
      keys: ["Mod+O"],
      scope: "global",
      enabled: () => apps.edit() !== undefined,
      visible: () => pickScene !== undefined,
      run: edit(async (s) => {
        const path = await pick("open");
        if (path !== undefined) await replace(s, () => s.scene.open(path));
      }),
    },
    {
      id: "scene.save",
      title: (msg) => msg.commands.sceneSave,
      keys: ["Mod+S"],
      scope: "global",
      enabled: () => {
        const s = apps.edit();
        return s !== undefined && (s.scene.path() !== undefined || pickScene !== undefined);
      },
      run: edit((s) => (s.scene.path() === undefined ? saveAs(s) : s.scene.save())),
    },
    {
      id: "scene.saveAs",
      title: (msg) => msg.commands.sceneSaveAs,
      keys: ["Mod+Shift+S"],
      scope: "global",
      enabled: () => apps.edit() !== undefined,
      visible: () => pickScene !== undefined,
      run: edit(saveAs),
    },
    {
      id: "edit.undo",
      title: (msg) => msg.commands.editUndo,
      keys: ["Mod+Z"],
      enabled: () => {
        const material = ctx.focusedMaterial();
        return material ? material.undoable() : (apps.session()?.undo.undoable() ?? false);
      },
      run: async () => {
        const material = ctx.focusedMaterial();
        await (material ? material.undo() : (apps.session() as Session).undo.undo());
      },
    },
    {
      id: "edit.redo",
      title: (msg) => msg.commands.editRedo,
      keys: ["Mod+Shift+Z", "Ctrl+Y"],
      mac: ["Mod+Shift+Z"],
      enabled: () => {
        const material = ctx.focusedMaterial();
        return material ? material.redoable() : (apps.session()?.undo.redoable() ?? false);
      },
      run: async () => {
        const material = ctx.focusedMaterial();
        await (material ? material.redo() : (apps.session() as Session).undo.redo());
      },
    },
    {
      id: "entity.spawn",
      title: (msg) => msg.commands.entitySpawn,
      keys: ["Mod+Shift+N"],
      enabled: () => apps.session() !== undefined,
      run: shown(async ({ tree, undo, inspect }) => {
        const sceneId = tree.freshSceneId("Transform");
        const { results } = await undo.apply([
          { op: "spawn", components: { "icicle.Transform": {} }, sceneId },
        ]);
        await inspect.select(results[0]?.entity);
      }),
    },
    {
      id: "entity.duplicate",
      title: (msg) => msg.commands.entityDuplicate,
      keys: ["Mod+D"],
      enabled: () => selected() !== undefined,
      run: shown(async ({ client, inspect, undo, tree }) => {
        const copies: number[] = [];
        const inverses: (readonly WorldOp[])[] = [];
        try {
          for (const root of topmost(inspect.selection(), tree.entities())) {
            const copy = await client.call("world.duplicate", { entity: entityRef(root) });
            copies.push(copy.entity);
            inverses.unshift(copy.inverse);
          }
        } finally {
          // The copies made before a failure still go back in one Undo Group.
          if (inverses.length) undo.record(inverses.flat());
        }
        await inspect.select(copies);
      }),
    },
    {
      id: "entity.despawn",
      title: (msg) => msg.commands.entityDespawn,
      keys: ["Delete"],
      mac: ["Delete", "Backspace"],
      scope: ["tree", "viewport"],
      enabled: () => selected() !== undefined,
      run: shown(async ({ undo, inspect, tree }) => {
        const roots = topmost(inspect.selection(), tree.entities());
        if (roots.length)
          await undo.apply(roots.map((e) => ({ op: "despawn", entity: entityRef(e) })));
      }),
    },
    ...moves.map(moveSelection),
    // Only in the inspector, so Mod+C and Mod+V copy and paste text everywhere else.
    {
      id: "inspector.copyComponents",
      title: (msg) => msg.commands.inspectorCopyComponents,
      keys: ["Mod+C"],
      scope: ["inspector"],
      enabled: () => selected() !== undefined,
      run: shown((s) => {
        const focused = ctx.focusedComponent();
        return ctx.clipboard.copy(s, focused === undefined ? undefined : [focused]);
      }),
    },
    {
      id: "inspector.pasteComponents",
      title: (msg) => msg.commands.inspectorPasteComponents,
      keys: ["Mod+V"],
      scope: ["inspector"],
      enabled: () => selected() !== undefined,
      run: shown((s) => ctx.clipboard.paste(s)),
    },
    {
      id: "palette.open",
      title: (msg) => msg.commands.paletteOpen,
      keys: ["Mod+Shift+P", "F1"],
      scope: "global",
      run: () => ctx.palette.open(),
    },
    ...panelIds.map(showPanel),
    {
      id: "view.focusSelection",
      title: (msg) => msg.commands.viewFocusSelection,
      keys: ["F"],
      scope: ["viewport", "tree"],
      enabled: () => selected() !== undefined,
      run: () => ctx.viewport()?.focusSelection(),
    },
    {
      id: "view.localAxes",
      title: (msg) => msg.commands.viewLocalAxes,
      keys: ["X"],
      scope: ["viewport"],
      checked: () => axes.get() === "local",
      run: () => axes.set(axes.get() === "local" ? "world" : "local"),
    },
    ...gizmoModes.map(setGizmo),
    {
      id: "view.snap",
      title: (msg) => msg.commands.viewSnap,
      checked: () => ctx.viewportSettings.snap(),
      run: () => ctx.viewportSettings.set({ snap: !ctx.viewportSettings.snap() }),
    },
    ...snapKinds.flatMap((kind) => snapPresets[kind].map((step) => setSnapStep(kind, step))),
    {
      id: "view.grid",
      title: (msg) => msg.commands.viewGrid,
      checked: () => ctx.viewportSettings.grid(),
      run: () => ctx.viewportSettings.set({ grid: !ctx.viewportSettings.grid() }),
    },
    ...viewModes.map(setViewMode),
    ...splits.map(setSplit),
    ...presets.map(setPreset),
    {
      id: "view.toggleHidden",
      title: (msg) => msg.commands.viewToggleHidden({ hidden: allHidden() }),
      keys: ["H"],
      scope: ["tree", "viewport"],
      enabled: () => hiding() !== undefined && selected() !== undefined,
      disabledReason: editOnly,
      run: () => {
        const h = hiding();
        const hide = !allHidden();
        for (const r of selectedRefs()) if (h && h.hidden().has(r) !== hide) h.toggle(r);
      },
    },
    {
      id: "view.toggleIsolate",
      title: (msg) => msg.commands.viewToggleIsolate,
      keys: ["Shift+H"],
      scope: ["tree", "viewport"],
      enabled: () => {
        const h = hiding();
        return h !== undefined && (selected() !== undefined || h.isolated() !== undefined);
      },
      disabledReason: editOnly,
      checked: () => hiding()?.isolated() !== undefined,
      run: () => {
        const h = hiding();
        h?.isolate(h.isolated() === undefined ? selectedRefs() : undefined);
      },
    },
    {
      id: "view.showAll",
      title: (msg) => msg.commands.viewShowAll,
      keys: ["Alt+H"],
      scope: ["tree", "viewport"],
      enabled: () => {
        const h = hiding();
        return h !== undefined && (h.hidden().size > 0 || h.isolated() !== undefined);
      },
      disabledReason: editOnly,
      run: () => hiding()?.showAll(),
    },
    {
      id: "view.stats",
      title: (msg) => msg.commands.viewStats,
      checked: () => stats.get(),
      run: () => stats.set(!stats.get()),
    },
    {
      id: "view.maximizePanel",
      title: (msg) => msg.commands.viewMaximizePanel,
      enabled: dock.hasActiveGroup,
      checked: dock.maximized,
      run: () => dock.toggleMaximize(),
    },
    {
      id: "view.popOut",
      title: (msg) => msg.commands.viewPopOut({ popped: dock.popped() }),
      enabled: dock.canPopOut,
      disabledReason: (msg) => (dock.hasActiveGroup() ? msg.dock.popOutCanvas : undefined),
      run: () => dock.togglePopout(),
    },
    {
      id: "view.resetLayout",
      title: (msg) => msg.commands.viewResetLayout,
      run: () => dock.applyPreset(layoutPresets[0] as LayoutPreset),
    },
    {
      id: "layout.apply",
      title: (msg) => msg.commands.layoutApply,
      run: async () => {
        // Another Editor may have saved one since.
        await layouts.load();
        ctx.quickPick.open({
          label: m().commands.layoutApply,
          placeholder: m().dock.layoutApplyPlaceholder,
          items: (query) =>
            matching(query, [
              ...layoutPresets.map((p) => ({
                id: `preset:${p.id}`,
                label: p.title(m()),
                detail: m().dock.layoutBuiltIn,
              })),
              ...userLayouts(),
            ]),
          onPick: ({ id, label }) => {
            const preset = layoutPresets.find((p) => `preset:${p.id}` === id);
            if (preset) dock.applyPreset(preset);
            else if (!dock.restore(layouts.get(label) ?? "")) {
              ctx.report(new Error(m().dock.layoutNotRestorable({ name: label })));
            }
          },
        });
      },
    },
    {
      id: "layout.save",
      title: (msg) => msg.commands.layoutSave,
      run: async () => {
        await layouts.load();
        ctx.quickPick.open({
          label: m().commands.layoutSave,
          placeholder: m().dock.layoutSavePlaceholder,
          items: (query) => {
            const name = layoutName(query);
            if (name === undefined) {
              const tooLong = query.trim() !== "";
              return tooLong
                ? [{ id: "long", label: m().dock.layoutNameTooLong, disabled: true }]
                : [];
            }
            const title = layouts.names().includes(name)
              ? m().dock.layoutReplace
              : m().dock.layoutSaveNew;
            return [{ id: "save", label: title({ name }) }];
          },
          onPick: (_, query) => {
            const name = layoutName(query);
            const text = dock.layout();
            if (name !== undefined && text !== undefined) void layouts.save(name, text);
          },
        });
      },
    },
    {
      id: "layout.delete",
      title: (msg) => msg.commands.layoutDelete,
      enabled: () => layouts.names().length > 0,
      run: async () => {
        await layouts.load();
        ctx.quickPick.open({
          label: m().commands.layoutDelete,
          placeholder: m().dock.layoutDeletePlaceholder,
          items: (query) => matching(query, userLayouts()),
          onPick: ({ label: name }) => {
            void layouts.remove(name).then(() => ctx.notify(m().dock.layoutDeleted({ name })));
          },
        });
      },
    },
    ...themes.map(setTheme),
    ...languagePreferences.map(setLanguage),
    {
      id: "run.toggle",
      title: (msg) => msg.commands.runToggle({ playing: play() !== undefined }),
      keys: ["F5", "Mod+P"],
      scope: "global",
      enabled: () => apps.edit() !== undefined && !starting.get(),
      busy: starting.get,
      run: async () => {
        starting.set(true);
        try {
          await (play() ? apps.stop() : apps.play());
        } finally {
          starting.set(false);
        }
      },
    },
    {
      id: "run.togglePause",
      title: (msg) => msg.commands.runTogglePause({ paused: play()?.status === "paused" }),
      keys: ["F6"],
      scope: "global",
      enabled: () => play() !== undefined && !starting.get(),
      run: () => apps.control(play()?.status === "paused" ? "app.resume" : "app.pause"),
    },
    {
      id: "run.step",
      title: (msg) => msg.commands.runStep,
      keys: ["F7"],
      scope: "global",
      enabled: () => play()?.status === "paused" && !starting.get(),
      run: () => apps.control("app.step"),
    },
    {
      id: "assets.refresh",
      title: (msg) => msg.commands.assetsRefresh,
      enabled: () => apps.session() !== undefined,
      run: shown((s) => s.assets.load()),
    },
    newFile(
      "assets.newMaterial",
      (msg) => msg.commands.assetsNewMaterial,
      (msg) => msg.assets.newMaterialName,
      ".imaterial",
      async (s) => {
        const models = (await s.client.call("render.shading_models", {})) as { default: string };
        return { shadingModel: models.default };
      },
    ),
    newFile(
      "assets.newScene",
      (msg) => msg.commands.assetsNewScene,
      (msg) => msg.assets.newSceneName,
      ".iscene",
      async () => ({
        format: "icicle.scene@1",
        entities: [],
      }),
    ),
    {
      id: "assets.newFolder",
      title: (msg) => msg.commands.assetsNewFolder,
      enabled: filesChangeable,
      disabledReason: stopPlay,
      // An empty folder is the panel's alone until a file goes into it: the files list none.
      run: shown(async (s) => {
        const view = assetView(s.assets);
        const at = newIn(view);
        const taken = namesIn([...s.assets.paths(), ...view.folders.get()], at);
        const base = m().assets.newFolderName;
        let name = base;
        for (let n = 2; taken.has(name); n++) name = `${base} ${n}`;
        const path = at === "" ? name : `${at}/${name}`;
        view.folders.set(new Set(view.folders.get()).add(path));
        view.renaming.set({ kind: "folder", path });
      }),
    },
    {
      id: "assets.rename",
      title: (msg) => msg.commands.assetsRename,
      keys: ["F2"],
      scope: ["assets"],
      enabled: () => filesChangeable() && named(assetTarget()) !== undefined,
      disabledReason: stopPlay,
      run: () => {
        const s = apps.session();
        if (s) assetView(s.assets).renaming.set(named(assetTarget()));
      },
    },
    {
      id: "assets.duplicate",
      title: (msg) => msg.commands.assetsDuplicate,
      // Only an authored file reads as a document to copy.
      visible: () => {
        const t = assetTarget();
        const claim = t?.kind === "file" ? apps.session()?.assets.claim(t.path) : undefined;
        return claim !== undefined && "kind" in claim;
      },
      enabled: filesChangeable,
      disabledReason: stopPlay,
      run: shown(async (s) => {
        const t = assetTarget() as AssetTarget;
        await s.assets.select(await s.assets.duplicate(t.path));
      }),
    },
    {
      id: "assets.delete",
      title: (msg) => msg.commands.assetsDelete,
      keys: ["Delete"],
      mac: ["Delete", "Backspace"],
      scope: ["assets"],
      enabled: () => {
        const t = named(assetTarget());
        return filesChangeable() && t !== undefined && !holdsOpenScene(t);
      },
      disabledReason: (msg) => {
        const t = named(assetTarget());
        return (
          stopPlay(msg) ?? (t && holdsOpenScene(t) ? msg.assets.openSceneUndeletable : undefined)
        );
      },
      run: shown(async (s) => {
        const view = assetView(s.assets);
        const t = named(view.target.get()) as AssetTarget;
        const under = `${t.path}/`;
        if (t.kind === "folder" && !s.assets.paths().some((p) => p.startsWith(under))) {
          const kept = [...view.folders.get()].filter((f) => f !== t.path && !f.startsWith(under));
          view.folders.set(new Set(kept));
          return;
        }
        view.deleting.set({ ...t, ...(await s.assets.remove(t.path, true)) });
      }),
    },
    {
      id: "assets.cut",
      title: (msg) => msg.commands.assetsCut,
      keys: ["Mod+X"],
      scope: ["assets"],
      enabled: () => filesChangeable() && named(assetTarget()) !== undefined,
      disabledReason: stopPlay,
      run: () => {
        const s = apps.session();
        if (s) assetView(s.assets).cut.set(named(assetTarget()));
      },
    },
    {
      id: "assets.paste",
      title: (msg) => msg.commands.assetsPaste,
      keys: ["Mod+V"],
      scope: ["assets"],
      enabled: () => filesChangeable() && pasteTo() !== undefined,
      disabledReason: stopPlay,
      run: shown(async (s) => {
        const view = assetView(s.assets);
        const [cut, to] = [view.cut.get() as AssetTarget, pasteTo() as string];
        view.cut.set(undefined);
        await moveAsset(s, cut, to, ctx.notify);
      }),
    },
    {
      id: "assets.extract",
      title: (msg) => msg.commands.assetsExtract,
      visible: () => {
        const t = assetTarget();
        const assets = apps.session()?.assets;
        return t?.kind === "asset" && assets?.canExtract(t.assetKind as string) === true;
      },
      enabled: filesChangeable,
      disabledReason: stopPlay,
      run: shown(async (s) => {
        const t = assetTarget() as AssetTarget;
        const path = await s.assets.extract(t.assetKind as string, t.path);
        await s.assets.select(path);
        assetView(s.assets).renaming.set({ kind: "file", path });
      }),
    },
    {
      id: "assets.reimport",
      title: (msg) => msg.commands.assetsReimport,
      visible: () => {
        const t = assetTarget();
        const claim = t?.kind === "file" ? apps.session()?.assets.claim(t.path) : undefined;
        return claim !== undefined && "importer" in claim;
      },
      run: shown((s) => s.assets.reimport((assetTarget() as AssetTarget).path)),
    },
    {
      id: "assets.showBrokenRefs",
      title: (msg) => msg.commands.assetsShowBrokenRefs,
      visible: () => {
        const assets = apps.session()?.assets;
        return assets !== undefined && assets.brokenRefs().length > 0;
      },
      run: () => {
        const s = apps.session();
        if (s) assetView(s.assets).showingBroken.set(true);
      },
    },
    {
      id: "asset.place",
      title: (msg) => msg.commands.assetPlace,
      // Only the Edit App has a viewport to place in.
      enabled: () =>
        apps.shown() === "edit" && ctx.viewport() !== undefined && selectedAsset() !== undefined,
      disabledReason: editOnly,
      run: () => ctx.viewport()?.place(selectedAsset() as DroppedAsset),
    },
    {
      id: "asset.applyToSelection",
      title: (msg) => msg.commands.assetApplyToSelection,
      enabled: () => selected() !== undefined && selectedAsset() !== undefined,
      run: shown(async ({ inspect, tree, undo, schemas }) => {
        const asset = selectedAsset() as DroppedAsset;
        const entities = tree.entities();
        // An Entity a Scene Instance makes would not keep the change.
        const ops = inspect.selection().flatMap((s) => {
          const e = entities.get(s.entity);
          return (e && !derived(e, entities) && assetMutation(asset, e, schemas)) || [];
        });
        if (ops.length === 0) throw new Error(m().assets.dropNoTarget);
        await undo.apply(ops);
      }),
    },
    {
      id: "console.clear",
      title: (msg) => msg.commands.consoleClear,
      enabled: () => ctx.console.entries().length > 0,
      run: () => ctx.console.clear(),
    },
    {
      id: "profiler.toggleRecord",
      title: (msg) => msg.commands.profilerToggleRecord({ recording: profiler.recording.get() }),
      enabled: () => apps.session() !== undefined,
      checked: () => profiler.recording.get(),
      run: () => profiler.recording.set(!profiler.recording.get()),
    },
    {
      id: "profiler.toggleLive",
      title: (msg) => msg.commands.profilerToggleLive,
      enabled: hasFrames,
      checked: () => profiler.live.get(),
      // Leaving it keeps the frame selected where it is.
      run: () =>
        profiler.live.get() ? profiler.select(profiler.selected()) : profiler.live.set(true),
    },
    {
      id: "profiler.togglePassTiming",
      title: (msg) => msg.commands.profilerTogglePassTiming,
      enabled: () => profiler.gpu() === undefined,
      checked: () => profiler.passTiming.get(),
      run: () => profiler.passTiming.set(!profiler.passTiming.get()),
    },
    {
      id: "profiler.previousFrame",
      title: (msg) => msg.commands.profilerPreviousFrame,
      keys: ["ArrowLeft"],
      scope: ["profiler"],
      enabled: () => selectedFrame() > 0,
      run: selectBy(-1),
    },
    {
      id: "profiler.nextFrame",
      title: (msg) => msg.commands.profilerNextFrame,
      keys: ["ArrowRight"],
      scope: ["profiler"],
      enabled: () => {
        const i = selectedFrame();
        return i >= 0 && i < profiler.frames().length - 1;
      },
      run: selectBy(1),
    },
    {
      id: "profiler.latestFrame",
      title: (msg) => msg.commands.profilerLatestFrame,
      keys: ["End"],
      scope: ["profiler"],
      enabled: hasFrames,
      run: () => profiler.live.set(true),
    },
    {
      id: "profiler.clear",
      title: (msg) => msg.commands.profilerClear,
      enabled: hasFrames,
      run: () => profiler.clear(),
    },
    {
      id: "profiler.export",
      title: (msg) => msg.commands.profilerExport,
      enabled: hasFrames,
      run: () => {
        const app = apps.shown() === "play" ? "play" : "edit";
        const json = JSON.stringify(chromeTrace(profiler.frames(), app));
        // biome-ignore lint/style/noRestrictedGlobals: the file is named by when the user saved it.
        const name = traceFileName(app, new Date());
        ctx.saveFile(name, new Blob([json], { type: "application/json" }));
      },
    },
    {
      id: "console.clearOnPlay",
      title: (msg) => msg.commands.consoleClearOnPlay,
      checked: () => ctx.console.clearOnPlay.get(),
      run: () => ctx.console.clearOnPlay.set(!ctx.console.clearOnPlay.get()),
    },
    {
      ...onTimeline(
        "timeline.playPause",
        (msg) => msg.commands.timelinePlayPause,
        ["Space"],
        (t) => (t.playing() ? t.pause() : t.play()),
      ),
      checked: () => timeline()?.playing() ?? false,
    },
    onTimeline(
      "timeline.stepBack",
      (msg) => msg.commands.timelineStepBack,
      ["ArrowLeft", ","],
      (t) => t.step(-1),
    ),
    onTimeline(
      "timeline.stepForward",
      (msg) => msg.commands.timelineStepForward,
      ["ArrowRight", "."],
      (t) => t.step(1),
    ),
    onTimeline(
      "timeline.previousKey",
      (msg) => msg.commands.timelinePreviousKey,
      ["Shift+ArrowLeft"],
      (t) => t.previousKey(),
    ),
    onTimeline(
      "timeline.nextKey",
      (msg) => msg.commands.timelineNextKey,
      ["Shift+ArrowRight"],
      (t) => t.nextKey(),
    ),
    onTimeline(
      "timeline.toStart",
      (msg) => msg.commands.timelineToStart,
      ["Home"],
      (t) => t.toStart(),
    ),
    onTimeline(
      "timeline.toEnd",
      (msg) => msg.commands.timelineToEnd,
      ["End"],
      (t) => t.toEnd(),
    ),
    {
      id: "timeline.toggleLoop",
      title: (msg) => msg.commands.timelineToggleLoop,
      scope: ["timeline"],
      enabled: () => timeline() !== undefined,
      disabledReason: editOnly,
      checked: () => timeline()?.settings.loop.get() ?? false,
      run: () => {
        const loop = timeline()?.settings.loop;
        loop?.set(!loop.get());
      },
    },
    {
      id: "help.toggleDevTools",
      title: (msg) => msg.commands.helpToggleDevTools,
      keys: ["Ctrl+Shift+I"],
      mac: ["Mod+Alt+I"],
      scope: "global",
      visible: () => shell?.toggleDevTools !== undefined,
      run: () => shell?.toggleDevTools?.(),
    },
    {
      id: "shell.focusMenuBar",
      title: (msg) => msg.commands.shellFocusMenuBar,
      keys: ["F10"],
      mac: [],
      scope: "global",
      run: () => ctx.menuBar.focus(),
    },
  ];

  const byId = new Map(list.map((c) => [c.id, c]));
  const get = (id: CommandId): EditorCommand => {
    const command = byId.get(id);
    if (!command) throw new Error(`No Editor Command ${id}.`);
    return command;
  };
  return {
    list,
    get,
    chords: (id) => chordsOf(get(id), ctx.mac, ctx.keyOverrides.get()),
    execute(id) {
      const c = get(id);
      if (!(c.visible?.() ?? true) || !(c.enabled?.() ?? true)) return;
      // A throw in `run` rejects the promise too.
      new Promise<void>((resolve) => resolve(c.run())).catch(ctx.report);
    },
  };
}

/**
 * The visible commands whose menu, title and id hold every word of `query`, each labelled as the
 * Command Palette shows it: labels that start with the query first, the rest in the list's order.
 */
export function filterCommands(
  list: readonly EditorCommand[],
  query: string,
  msg: Messages,
  locale: string,
): { command: EditorCommand; label: string }[] {
  const lower = (text: string) => text.toLocaleLowerCase(locale);
  const words = lower(query).split(/\s+/).filter(Boolean);
  const found = list
    .filter((c) => c.visible?.() ?? true)
    .map((command) => {
      const menu = menus.find((menu) => menu.items.includes(command.id));
      const title = command.title(msg);
      const category = menu?.title(msg);
      const label = category === undefined ? title : msg.shell.paletteItem({ category, title });
      return { command, label, text: lower(`${category ?? ""} ${title} ${command.id}`) };
    })
    .filter(({ text }) => words.every((w) => text.includes(w)));
  const start = lower(query.trim());
  const first = ({ label }: { label: string }) => (lower(label).startsWith(start) ? 0 : 1);
  return found
    .sort((a, b) => first(a) - first(b))
    .map(({ command, label }) => ({ command, label }));
}
