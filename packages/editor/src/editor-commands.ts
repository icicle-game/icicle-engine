import type { EntityRef } from "@icicle-engine/core/protocol-client";
import type { AppSessions, Session } from "./app-sessions.ts";
import { duplicateOps } from "./entity-tree.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { m } from "./i18n/i18n.ts";
import type { KeyScope } from "./keymap.ts";
import type { PanelId } from "./layout.ts";
import { type PickScene, replace } from "./scene-bar.tsx";
import { type State, state } from "./state.ts";
import type { GizmoAxes } from "./viewport.ts";

/** An action of the Editor that menus, buttons, the Command Palette and key chords all run. */
export interface EditorCommand {
  /** Stable and untranslated, `<subject>.<verb>`; the title's message key is its camelCase. */
  readonly id: string;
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
  /** Reactive; false hides it from menus, buttons and the palette, and frees its keys. */
  readonly visible?: () => boolean;
  /** Reactive; a checkbox item in menus and `aria-pressed` on its button. */
  readonly checked?: () => boolean;
  /** Reactive; while true, what it started is under way and its button says so. */
  readonly busy?: () => boolean;
  readonly run: () => Promise<void> | void;
}

export interface EditorCommands {
  readonly list: readonly EditorCommand[];
  /** Throws for an id no command has. */
  get(id: string): EditorCommand;
  /** Runs the command if it is visible and enabled, reporting what went wrong. */
  execute(id: string): void;
}

/** The Dock as commands work it. */
export interface DockControl {
  /** Opens the panel where it goes by default, or activates it, and focuses it. */
  showPanel(id: PanelId): void;
  resetLayout(): void;
  /** Maximizes the active group, or restores it. */
  toggleMaximize(): void;
  readonly maximized: () => boolean;
  readonly hasActiveGroup: () => boolean;
}

/** What the commands act on: Sessions and the Host through the Apps, the Shell, and UI state. */
export interface CommandContext {
  readonly apps: AppSessions;
  readonly layout: DockControl;
  readonly axes: State<GizmoAxes>;
  /** The Edit App's viewport, once set up. */
  readonly viewport: () => { focusSelection(): Promise<void> } | undefined;
  readonly console: { readonly entries: () => readonly unknown[]; clear(): void };
  readonly palette: { open(): void };
  readonly menuBar: { focus(): void };
  /** Without it, there is no opening another file or saving to a new one. */
  readonly pickScene?: PickScene | undefined;
  readonly shell?: { toggleDevTools(): void } | undefined;
  readonly report: (error: Error) => void;
}

/** A menu of the menu bar: command ids, and "-" between groups. */
export interface Menu {
  readonly id: string;
  readonly title: (msg: Messages) => string;
  readonly items: readonly string[];
}

export const menus: readonly Menu[] = [
  {
    id: "file",
    title: (msg) => msg.shell.menuFile,
    items: ["scene.new", "scene.open", "-", "scene.save", "scene.saveAs"],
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
      "view.showPanel.tree",
      "view.showPanel.viewport",
      "view.showPanel.inspector",
      "view.showPanel.assets",
      "view.showPanel.console",
      "-",
      "view.focusSelection",
      "view.localAxes",
      "-",
      "view.maximizePanel",
      "view.resetLayout",
    ],
  },
  {
    id: "run",
    title: (msg) => msg.shell.menuRun,
    items: ["run.toggle", "run.togglePause", "run.step"],
  },
  { id: "help", title: (msg) => msg.shell.menuHelp, items: ["help.toggleDevTools"] },
];

/** The context menu of a row of the Entity tree, which selects its Entity first. */
export const treeRowMenu: readonly string[] = [
  "view.focusSelection",
  "-",
  "entity.duplicate",
  "entity.despawn",
];
/** The context menu of the Entity tree outside its rows. */
export const treeBackgroundMenu: readonly string[] = ["entity.spawn"];

/** Entities are named by Scene Id where they have one. */
const ref = ({ entity, sceneId }: { entity: number; sceneId?: string }): EntityRef =>
  sceneId ?? entity;

/**
 * The Editor's commands. Each runs through Inspection Methods on a Session, Host Methods, the
 * Shell, or the UI's own state: the Scene file commands on the Edit App's Session, the rest on the
 * Session of the App shown.
 */
export function createEditorCommands(ctx: CommandContext): EditorCommands {
  const { apps, layout, axes, pickScene, shell } = ctx;
  const play = () => apps.apps().find((a) => a.appId === "play");
  /** Whether a Play App is being created or disposed. */
  const starting = state(false);
  const selected = () => apps.session()?.inspect.selected();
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
    id: `view.showPanel.${id}`,
    title: panelTitles[id],
    keys: [`Mod+${panelIds.indexOf(id) + 1}`],
    scope: "global",
    run: () => layout.showPanel(id),
  });

  const list: EditorCommand[] = [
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
      enabled: () => apps.session()?.undo.undoable() ?? false,
      run: shown((s) => s.undo.undo()),
    },
    {
      id: "edit.redo",
      title: (msg) => msg.commands.editRedo,
      keys: ["Mod+Shift+Z", "Ctrl+Y"],
      mac: ["Mod+Shift+Z"],
      enabled: () => apps.session()?.undo.redoable() ?? false,
      run: shown((s) => s.undo.redo()),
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
      run: shown(async ({ client, tree, inspect, undo, schemas }) => {
        const root = inspect.selected();
        if (!root) return;
        const entities = [...tree.entities().values()];
        const reads = [await client.call("world.get_components", { entity: root.entity })];
        // Parents before children; a Scene Instance's descendants are derived, so not read.
        for (let i = 0; i < reads.length; i++) {
          const read = reads[i] as (typeof reads)[number];
          if ("icicle.SceneInstance" in read.components) continue;
          const children = entities.filter((e) => e.parent === read.entity);
          reads.push(
            ...(await Promise.all(
              children.map((c) => client.call("world.get_components", { entity: c.entity })),
            )),
          );
        }
        const { results } = await undo.apply(duplicateOps(reads, schemas, tree.freshSceneId));
        await inspect.select(results[0]?.entity);
      }),
    },
    {
      id: "entity.despawn",
      title: (msg) => msg.commands.entityDespawn,
      keys: ["Delete"],
      mac: ["Delete", "Backspace"],
      scope: ["tree", "viewport"],
      enabled: () => selected() !== undefined,
      run: shown(async ({ undo, inspect }) => {
        const entity = inspect.selected();
        if (entity) await undo.apply([{ op: "despawn", entity: ref(entity) }]);
      }),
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
      // Only the Edit App has an editor camera.
      enabled: () => selected() !== undefined && apps.shown() === "edit",
      run: () => ctx.viewport()?.focusSelection(),
    },
    {
      id: "view.localAxes",
      title: (msg) => msg.commands.viewLocalAxes,
      keys: ["X"],
      scope: ["viewport"],
      // Only the Edit App has a Gizmo.
      enabled: () => apps.shown() === "edit",
      checked: () => axes.get() === "local",
      run: () => axes.set(axes.get() === "local" ? "world" : "local"),
    },
    {
      id: "view.maximizePanel",
      title: (msg) => msg.commands.viewMaximizePanel,
      enabled: layout.hasActiveGroup,
      checked: layout.maximized,
      run: () => layout.toggleMaximize(),
    },
    {
      id: "view.resetLayout",
      title: (msg) => msg.commands.viewResetLayout,
      run: () => layout.resetLayout(),
    },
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
    {
      id: "console.clear",
      title: (msg) => msg.commands.consoleClear,
      enabled: () => ctx.console.entries().length > 0,
      run: () => ctx.console.clear(),
    },
    {
      id: "help.toggleDevTools",
      title: (msg) => msg.commands.helpToggleDevTools,
      keys: ["Ctrl+Shift+I"],
      mac: ["Mod+Alt+I"],
      scope: "global",
      visible: () => shell !== undefined,
      run: () => shell?.toggleDevTools(),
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
  const get = (id: string): EditorCommand => {
    const command = byId.get(id);
    if (!command) throw new Error(`No Editor Command ${id}.`);
    return command;
  };
  return {
    list,
    get,
    execute(id) {
      const c = get(id);
      if (!(c.visible?.() ?? true) || !(c.enabled?.() ?? true)) return;
      // A throw in `run` rejects the promise too.
      new Promise<void>((resolve) => resolve(c.run())).catch(ctx.report);
    },
  };
}

const panelIds: readonly PanelId[] = ["tree", "viewport", "inspector", "assets", "console"];
const panelTitles: Readonly<Record<PanelId, (msg: Messages) => string>> = {
  tree: (msg) => msg.commands.viewShowPanelTree,
  viewport: (msg) => msg.commands.viewShowPanelViewport,
  inspector: (msg) => msg.commands.viewShowPanelInspector,
  assets: (msg) => msg.commands.viewShowPanelAssets,
  console: (msg) => msg.commands.viewShowPanelConsole,
};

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
