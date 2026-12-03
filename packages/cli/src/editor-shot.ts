import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { parseArgs } from "node:util";
import {
  createInspectionClient,
  IcicleError,
  InputModifier,
  type InspectionClient,
  type JsonObject,
  materialSuffix,
  type Optional,
  vfxSuffix,
} from "@icicle-engine/core";
import {
  type EditorPluginOptions,
  type EditorState,
  type EditorUiNode,
  editorPlugin,
  LOCALES,
  type Locale,
  type UserPreferenceStore,
} from "@icicle-engine/editor";
import {
  type BooleanFlag,
  createAppHost,
  oneOf,
  type StringFlag,
  usageError,
} from "@icicle-engine/host-node";
import {
  createUserPreferenceStore,
  projectEditorFile,
  userConfigDir,
} from "@icicle-engine/node-io";
import { BUILTIN_THEMES } from "@icicle-engine/ui";
import { uiScaleOf } from "./launch.ts";
import { projectSession, shippedTemplates, startTemplates } from "./project-session.ts";
import { themeIds } from "./theme.ts";

/** The Asset Paths of the files in `main`. */
const filesOf = async (main: InspectionClient) =>
  (await main.call("asset.list", {})).files.map((f) => f.path);

/** The 3D Project Template, which `--demo` shoots. */
export const demoProject: string = fileURLToPath(new URL("../../../templates/3d", import.meta.url));

/** Puts the Editor App into a named state only by protocol calls to it, to `main` and to `play`. */
const states: Readonly<
  Record<
    string,
    (editor: InspectionClient, main: InspectionClient, play: InspectionClient) => Promise<unknown>
  >
> = {
  default: async () => {},
  /** Selects the start Scene's last Entity that has a Scene Id. */
  async selected(editor, main) {
    const { scene } = await main.call("scene.save", {});
    const id = scene?.entities.findLast((e) => !e.id.startsWith("~"))?.id;
    if (id === undefined) {
      throw new IcicleError(
        "icicle.invalid_input",
        'The "selected" state needs a start Scene with an Entity that has a Scene Id.',
      );
    }
    return editor.call("editor.run_command", { id: "selection.set", args: { entities: [id] } });
  },
  /** The pointer rests on the Viewport. */
  async hover(editor) {
    const [x, y] = await centerOf(editor, "image");
    return editor.call("editor.input", { events: [{ kind: "pointer", phase: "move", x, y }] });
  },
  /** The pointer rests on the Viewport's Maximize button until its Tooltip has faded in. */
  async tooltip(editor) {
    const [x, y] = await centerOf(editor, "button", (nodes) => {
      // The rightmost button with a command's Shortcut in its Tooltip above the Viewport's picture.
      const picture = nodes.find((n) => n.role === "image")?.rect;
      return nodes.findLast(
        (n) =>
          n.role === "button" &&
          n.tooltip?.shortcut !== undefined &&
          picture !== undefined &&
          n.rect.x > picture.x &&
          n.rect.x < picture.x + picture.width &&
          n.rect.y < picture.y,
      );
    });
    await editor.call("editor.input", { events: [{ kind: "pointer", phase: "move", x, y }] });
    await editor.call("app.step", {});
    // The Tooltip's delay, then frames for it to fade in.
    await editor.call("app.step", { dt: 0.5 });
    return editor.call("app.step", { frames: 12, dt: 1 / 60 });
  },
  /** F6 moves the keyboard focus to the first Panel, so its focus ring shows. */
  focus: (editor) => editor.call("editor.input", { events: [{ kind: "key", key: "F6" }] }),
  /** F6 focuses the Viewport, Ctrl+K opens the Command Palette over it, and "view" is typed. */
  async palette(editor) {
    const ctrlK = {
      kind: "key" as const,
      key: "k",
      code: "KeyK",
      modifiers: InputModifier.Control,
    };
    await editor.call("editor.input", { events: [{ kind: "key", key: "F6" }, ctrlK] });
    // Frames for the command to open the Palette, and for its input to take the focus.
    for (let i = 0; i < 3; i++) await editor.call("app.step", {});
    return editor.call("editor.input", { events: [{ kind: "text", text: "view" }] });
  },
  /** The Console Panel is the bottom group's tab, showing what main logged. */
  console: (editor) => editor.call("editor.run_command", { id: "panel.focus.console" }),
  /** An Entity the Editor made, changed by another client, and twice an undo that conflicts. */
  async toast(editor, main) {
    const { result } = await editor.call("editor.run_command", { id: "entity.create-empty" });
    const { sceneId } = result as { sceneId: string };
    await main.call("world.apply", {
      ops: [
        { op: "mutate", entity: sceneId, components: { "icicle.Transform": { scale: [2, 2, 2] } } },
      ],
    });
    for (let i = 0; i < 2; i++) {
      await editor.call("editor.run_command", { id: "edit.undo" }).catch(() => {});
    }
  },
  /** The Animate Layout preset: the Timeline large at the bottom. */
  animate: (editor) =>
    editor.call("editor.run_command", { id: "layout.apply", args: { id: "animate" } }),
  /** The VFX Layout preset: the VFX Graph large at the bottom. */
  vfx: (editor) => editor.call("editor.run_command", { id: "layout.apply", args: { id: "vfx" } }),
  /**
   * The VFX Layout with the Project's first VFX asset that has sub-emitters, or else its first,
   * open in the VFX Graph, and the first emitter's Spawn node selected.
   */
  async "vfx-graph"(editor, main) {
    await editor.call("editor.run_command", { id: "layout.apply", args: { id: "vfx" } });
    const paths = (await filesOf(main)).filter((p) => p.endsWith(vfxSuffix));
    const docs = await Promise.all(paths.map((path) => main.call("asset.read", { path })));
    const path = paths[docs.findIndex((d) => JSON.stringify(d.json).includes("subEmitter"))];
    if (paths[0] === undefined) {
      throw new IcicleError(
        "icicle.invalid_input",
        'The "vfx-graph" state needs a Project with a .vfx asset.',
      );
    }
    await editor.call("editor.run_command", {
      id: "vfx.open",
      args: { path: path ?? paths[0] },
    });
    const spawn = (nodes: readonly EditorUiNode[]) =>
      nodes.find((n) => n.id.endsWith("/node:0:spawn"));
    // Steps while main loads the asset and the Editor reads it.
    for (let i = 0; i < 100; i++) {
      await main.call("app.step", {});
      await editor.call("app.step", {});
      const { nodes } = await editor.call("editor.ui_tree", {});
      const flat = (list: readonly EditorUiNode[]): EditorUiNode[] =>
        list.flatMap((n) => [n, ...flat(n.children ?? [])]);
      if (spawn(flat(nodes))) break;
      await delay(10);
    }
    // Frames for the Panel's focus to land on the graph before the press.
    await editor.call("app.step", { frames: 3 });
    const [x, y] = await centerOf(editor, "group", spawn);
    return editor.call("editor.input", {
      events: [
        { kind: "pointer", phase: "down", x, y },
        { kind: "pointer", phase: "up", x, y },
      ],
    });
  },
  /** menu.open opens the Main Menu from the keyboard on its View submenu, its first item highlighted. */
  menu: (editor) =>
    editor.call("editor.run_command", { id: "menu.open", args: { path: ["view"] } }),
  /** The Window submenu on its last item, scrolled to it when the window is too short for it. */
  async "menu-scroll"(editor) {
    await editor.call("editor.run_command", { id: "menu.open", args: { path: ["window"] } });
    await editor.call("app.step", { frames: 2 });
    await editor.call("editor.input", { events: [{ kind: "key", key: "ArrowUp" }] });
    return editor.call("app.step", { frames: 2 });
  },
  /** The Palette after `#`: the Project's Assets. */
  "palette-assets": (editor) =>
    editor.call("editor.run_command", { id: "palette.open", args: { query: "#" } }),
  /** The Palette after `?`: its prefixes. */
  "palette-help": (editor) =>
    editor.call("editor.run_command", { id: "palette.open", args: { query: "?" } }),
  /** A click on the header's Layout switcher: its Quick Pick below it. */
  async "layout-pick"(editor) {
    const [x, y] = await centerOf(editor, "button", (nodes) =>
      nodes.find((n) => n.role === "button" && n.id.endsWith("/header/right/layout")),
    );
    return editor.call("editor.input", {
      events: [
        { kind: "pointer", phase: "down", x, y },
        { kind: "pointer", phase: "up", x, y },
      ],
    });
  },
  /** The Console tab dragged over the bottom of Hierarchy: its capsule and the drop zone it shows. */
  async drag(editor) {
    const tab = (nodes: readonly EditorUiNode[], panel: string) =>
      nodes.find((n) => n.role === "tab" && n.id.endsWith(`/tab-${panel}`));
    const [x, y] = await centerOf(editor, "tab", (nodes) => tab(nodes, "console"));
    const { scale } = await editor.call("editor.ui_tree", { depth: 0 });
    const [hx, hy] = await centerOf(editor, "group", (nodes) => {
      const hierarchy = tab(nodes, "hierarchy");
      return nodes.find((n) => n.role === "group" && hierarchy?.id.startsWith(`${n.id}/`));
    });
    // The bottom band of Hierarchy, where a drop splits it.
    const to = { x: hx, y: hy + 340 * scale };
    await editor.call("editor.input", {
      events: [
        { kind: "pointer", phase: "down", x, y },
        { kind: "pointer", phase: "move", x: x + 10 * scale, y, buttons: 1 },
        { kind: "pointer", phase: "move", ...to, buttons: 1 },
      ],
    });
    // A frame to take the drag, then frames for the drop preview to slide in.
    return editor.call("app.step", { frames: 12, dt: 1 / 60 });
  },
  /** The first Hierarchy row dragged over the top of the last: its capsule and insertion line. */
  async "drag-row"(editor) {
    const [x, y] = await centerOf(editor, "treeitem");
    const [lx, ly] = await centerOf(editor, "treeitem", (nodes) =>
      nodes.findLast((n) => n.role === "treeitem"),
    );
    const { scale } = await editor.call("editor.ui_tree", { depth: 0 });
    const to = { x: lx, y: ly - 9 * scale };
    await editor.call("editor.input", {
      events: [
        { kind: "pointer", phase: "down", x, y },
        { kind: "pointer", phase: "move", x, y: y + 6 * scale, buttons: 1 },
        { kind: "pointer", phase: "move", ...to, buttons: 1 },
      ],
    });
    return editor.call("app.step", { frames: 3, dt: 1 / 60 });
  },
  /** Closes the Project: the Start Screen, its Recent Projects the examples and one gone. */
  start: (editor) => editor.call("editor.run_command", { id: "project.close" }),
  /** The field gallery, maximized: every Inspector field in every state. */
  async fields(editor) {
    await editor.call("editor.run_command", { id: "panel.focus.field-gallery" });
    return editor.call("editor.run_command", {
      id: "dock.toggle-maximize",
      args: { panel: "field-gallery" },
    });
  },
  /**
   * The Animate Layout on the Timeline of the first Entity with an Animation Player, its playhead
   * pressed 40% along the ruler and its first track picked.
   */
  async timeline(editor, main) {
    const { entities } = await main.call("world.query", {
      with: ["icicle.AnimationPlayer"],
      limit: 1,
    });
    const id = entities[0]?.sceneId;
    if (id === undefined) {
      throw new IcicleError(
        "icicle.invalid_input",
        'The "timeline" state needs an Entity with an Animation Player and a Scene Id.',
      );
    }
    await editor.call("editor.run_command", { id: "layout.apply", args: { id: "animate" } });
    await editor.call("editor.run_command", { id: "panel.focus.timeline" });
    await editor.call("editor.run_command", { id: "selection.set", args: { entities: [id] } });
    const flat = (list: readonly EditorUiNode[]): EditorUiNode[] =>
      list.flatMap((n) => [n, ...flat(n.children ?? [])]);
    // The Timeline's own ruler, whatever the locale calls it: the Inspector's number fields are
    // sliders too, and come and go as it reads the selected Entity.
    const rulerOf = (nodes: readonly EditorUiNode[]) =>
      nodes.find((n) => n.role === "slider" && n.id.endsWith("/timeline-ruler"));
    // Frames for the clip to load and the Timeline to lay out its ruler, 10 s at most.
    let tree = await editor.call("editor.ui_tree", {});
    for (let i = 0; i < 500 && !rulerOf(flat(tree.nodes)); i++) {
      await main.call("app.step", {});
      await editor.call("app.step", {});
      await delay(20);
      tree = await editor.call("editor.ui_tree", {});
    }
    // Frames for the view to frame the clip.
    for (let i = 0; i < 3; i++) await editor.call("app.step", {});
    const [x, y] = await centerOf(editor, "slider", rulerOf);
    const { scale, nodes } = await editor.call("editor.ui_tree", {});
    const ruler = rulerOf(flat(nodes))?.rect;
    const at = ruler ? (ruler.x + ruler.width * 0.4) * scale : x;
    const track = flat(nodes).find((n) => n.role === "listitem")?.rect;
    const name = track && { x: (track.x + 40) * scale, y: (track.y + track.height / 2) * scale };
    return editor.call("editor.input", {
      events: [
        { kind: "pointer", phase: "down", x: at, y },
        { kind: "pointer", phase: "up", x: at, y },
        ...(name
          ? [
              { kind: "pointer" as const, phase: "down" as const, ...name },
              { kind: "pointer" as const, phase: "up" as const, ...name },
            ]
          : []),
      ],
    });
  },
  /** The Inspector on the Project's first Material file, once its preview has been drawn. */
  async material(editor, main) {
    const paths = await filesOf(main);
    const path = paths.find((p) => p.endsWith(materialSuffix));
    if (path === undefined) {
      throw new IcicleError("icicle.invalid_input", 'The "material" state needs a .material file.');
    }
    await editor.call("editor.run_command", { id: "assets.select", args: { paths: [path] } });
    // Frames for the file to be read and its Thumbnail drawn, which waits for edits to pause.
    for (let i = 0; i < 40; i++) {
      await editor.call("app.step", { dt: 1 / 30 });
      await delay(25);
    }
    return main.call("render.ready", {});
  },
  /** The Theme Editor, open on the Theme in use. */
  "theme-editor": (editor) => editor.call("editor.run_command", { id: "view.edit-theme" }),
  /**
   * Play: Game in front of the Viewport, the Play App 12.4 s in holding the input, and the pointer
   * on Stop until its Tooltip has faded in.
   */
  async play(editor, _main, play) {
    await editor.call("editor.run_command", { id: "play.toggle" });
    // The shot's frames are app.step calls, so the Play App runs paused, stepped by hand; Steps of
    // no time while its assets load, then 12.4 s of them.
    await play.call("app.pause", {});
    for (let i = 0; i < 40; i++) {
      await play.call("app.step", { dt: 0 });
      await delay(25);
    }
    await play.call("render.ready", {});
    await play.call("app.step", { frames: 745 });
    await editor.call("app.step", {});
    const [gx, gy] = await centerOf(editor, "image", (nodes) =>
      nodes.find((n) => n.role === "image" && n.id.endsWith("/game-picture")),
    );
    await editor.call("editor.input", {
      events: [
        { kind: "pointer", phase: "down", x: gx, y: gy },
        { kind: "pointer", phase: "up", x: gx, y: gy },
      ],
    });
    await editor.call("app.step", {});
    const [x, y] = await centerOf(editor, "button", (nodes) =>
      nodes.find((n) => n.role === "button" && n.id.endsWith("/play/play.toggle")),
    );
    await editor.call("editor.input", { events: [{ kind: "pointer", phase: "move", x, y }] });
    await editor.call("app.step", {});
    await editor.call("app.step", { dt: 0.5 });
    return editor.call("app.step", { frames: 12, dt: 1 / 60 });
  },
  /** settings.open opens Settings on its Appearance page. */
  settings: (editor) => editor.call("editor.run_command", { id: "settings.open" }),
  /** keymap.open opens Settings on its Keymap page. */
  keymap: (editor) => editor.call("editor.run_command", { id: "keymap.open" }),
  /** Settings open on its Viewport page, whose defaults settings.toml keeps. */
  "settings-viewport": (editor) =>
    editor.call("editor.run_command", { id: "settings.open", args: { page: "viewport" } }),
  /** The selected state with the context menu of the Inspector's first number field open. */
  async "field-menu"(editor, main, play) {
    await states.selected?.(editor, main, play);
    for (let i = 0; i < 20; i++) {
      await editor.call("app.step", {});
      await delay(10);
    }
    const [x, y] = await centerOf(editor, "slider", (nodes) =>
      nodes.find((n) => n.role === "slider" && n.id.includes("/inspector-body/")),
    );
    const { scale } = await editor.call("editor.ui_tree", { depth: 0 });
    // A right click on the field's label, left of its box.
    const at = { x: x - 80 * scale, y, button: 2 };
    return editor.call("editor.input", {
      events: [
        { kind: "pointer", phase: "down", ...at },
        { kind: "pointer", phase: "up", ...at },
      ],
    });
  },
  /** The Assets Panel open on the Project's first folder, with time for main to draw its Thumbnails. */
  async assets(editor, main) {
    const paths = await filesOf(main);
    const first = paths.find((p) => p.split("/").length > 2 && !p.startsWith("@"));
    await editor.call("editor.run_command", {
      id: "assets.open",
      args: { path: first?.split("/", 2).join("/") ?? "" },
    });
    for (let i = 0; i < 80; i++) {
      await main.call("app.step", {});
      await editor.call("app.step", {});
      await delay(50);
    }
  },
  /** The Assets Panel open on the directory of the Project's code, the Game's file selected. */
  async code(editor, main) {
    const { code, gamePath } = await main.call("host.project");
    await editor.call("editor.run_command", { id: "assets.open", args: { path: code } });
    return editor.call("editor.run_command", {
      id: "assets.select",
      args: { paths: gamePath === undefined ? [] : [gamePath] },
    });
  },
  /**
   * The prototype's default shot: the selected state, the Assets Panel on the first folder, and the
   * pointer on the Move tool until its Tooltip has faded in.
   */
  async prototype(editor, main, play) {
    // Selected first, so the wait for the Assets' Thumbnails draws the Inspector's too.
    await states.selected?.(editor, main, play);
    await states.assets?.(editor, main, play);
    const [x, y] = await centerOf(editor, "button", (nodes) =>
      nodes.find((n) => n.role === "button" && n.id.endsWith("/tool-move")),
    );
    await editor.call("editor.input", { events: [{ kind: "pointer", phase: "move", x, y }] });
    await editor.call("app.step", {});
    await editor.call("app.step", { dt: 0.5 });
    return editor.call("app.step", { frames: 12, dt: 1 / 60 });
  },
  /** The Console showing the Editor App's own log, which holds the error Toast of a failed command. */
  async "console-editor"(editor) {
    await editor
      .call("editor.run_command", {
        id: "scene.open",
        args: { path: "assets/scenes/missing.scene" },
      })
      .catch(() => {});
    await editor.call("editor.run_command", { id: "panel.focus.console" });
    return editor.call("editor.run_command", { id: "console.source", args: { source: "editor" } });
  },
  /**
   * Play with the Viewport in front: the Play App 12.4 s in, its viewport Window from the Editor's
   * camera with the selected Entity outlined and its Gizmo, paused with the Editor's Pause so its
   * paused color shows.
   */
  async "play-viewport"(editor, main, play) {
    await states.selected?.(editor, main, play);
    await editor.call("editor.run_command", { id: "play.toggle" });
    await editor.call("editor.run_command", { id: "play.pause" });
    for (let i = 0; i < 40; i++) {
      await play.call("app.step", { dt: 0 });
      await delay(25);
    }
    await play.call("render.ready", {});
    await play.call("app.step", { frames: 745 });
    return editor.call("editor.run_command", { id: "panel.focus.viewport" });
  },
};

/**
 * The middle of the first UI node of `role`, or the one `pick` finds, in Window pixels, where
 * `editor.input` points at it.
 */
async function centerOf(
  editor: InspectionClient,
  role: string,
  pick: (nodes: readonly EditorUiNode[]) => Optional<EditorUiNode> = (nodes) =>
    nodes.find((n) => n.role === role),
): Promise<readonly [number, number]> {
  const { scale, nodes } = await editor.call("editor.ui_tree", {});
  const flat = (list: readonly EditorUiNode[]): EditorUiNode[] =>
    list.flatMap((n) => [n, ...flat(n.children ?? [])]);
  const rect = pick(flat(nodes))?.rect;
  if (!rect)
    throw new IcicleError("icicle.not_found", `No UI node of role "${role}" in the Editor.`);
  return [(rect.x + rect.width / 2) * scale, (rect.y + rect.height / 2) * scale];
}
export const editorShotStates: readonly string[] = Object.keys(states);

const examples = fileURLToPath(new URL("../../../examples/", import.meta.url));
const DAY = 86_400_000;

/**
 * Preferences in memory whose Recent Projects are the examples, opened hours to weeks ago, with a
 * gone one among them; Themes from `themes`.
 */
function recentPreferences(themes: Optional<UserPreferenceStore>): UserPreferenceStore {
  const ago = (days: number) => new Date(Date.now() - days * DAY).toISOString();
  const recent = [
    ["realtime-gi", 2 / 24],
    ["showcase", 3],
    ["particles", 6],
    ["virtual-geometry", 17],
    ["old-project", 58],
    ["hello", 62],
    ["ui-upscale", 87],
  ] as const;
  const files = new Map<string, JsonObject>([
    [
      "recent",
      {
        projects: recent.map(([name, days]) => ({ path: join(examples, name), opened: ago(days) })),
      },
    ],
  ]);
  return {
    readSettings: async (file = "settings") => structuredClone(files.get(file) ?? {}),
    writeSetting: async () => true,
    async writeSettings(doc, file) {
      files.set(file, doc);
      return true;
    },
    listThemes: async () => (await themes?.listThemes()) ?? [],
    writeTheme: async (id, text) => (themes ? themes.writeTheme(id, text) : id),
    deleteTheme: async (id) => themes?.deleteTheme(id),
  };
}

export const editorShotFlags: Record<
  "theme" | "size" | "ui-scale" | "locale" | "state" | "adapter",
  StringFlag & { readonly default: string }
> &
  Record<"out" | "scale", StringFlag> &
  Record<"demo" | "hide-stats", BooleanFlag> = {
  demo: { type: "boolean", help: "Shoots the 3D Project Template" },
  out: { type: "string", value: "<dir>", help: "Where to write the screenshots" },
  theme: {
    type: "string",
    default: "all",
    value: "<id>[,<id>]|all",
    help: `User Theme ids, or built-in ones, all of these by default: ${BUILTIN_THEMES.map((t) => t.id).join(", ")}`,
  },
  size: {
    type: "string",
    default: "1600x900",
    value: "<width>x<height>",
    help: "1600x900 by default",
  },
  "ui-scale": {
    type: "string",
    default: "1",
    value: "<factor>",
    help: "The Editor's UI scale, 0.75 to 2; 1 by default",
  },
  scale: {
    type: "string",
    value: "<s>[,<s>]",
    help: "Instead of --ui-scale: shoots <size> logical pixels at each UI scale, <size> times s device pixels, to <out>/<theme>-<state>@<s>x.png",
  },
  locale: {
    type: "string",
    default: "en-US",
    value: "<tag>[,<tag>]|all",
    help: `en-US by default; one of ${LOCALES.join(", ")}`,
  },
  state: {
    type: "string",
    default: "default",
    value: "<state>[,<state>]",
    help: `default by default; one of ${editorShotStates.join(", ")}`,
  },
  adapter: {
    type: "string",
    default: "software",
    value: "software|hardware",
    help: "The GPU; software by default",
  },
  "hide-stats": {
    type: "boolean",
    help: "Hides the Viewport's frame stats, which differ per shot",
  },
};

function checkStates(names: readonly string[]): void {
  const unknown = names.filter((s) => !editorShotStates.includes(s));
  if (unknown.length > 0) {
    throw usageError(
      `Unknown editor state "${unknown.join('", "')}"; use ${editorShotStates.join(", ")}.`,
    );
  }
}

interface ShotOptions {
  readonly project: string;
  readonly out: string;
  /** Built-in Theme ids. */
  readonly themes: readonly string[];
  readonly states: readonly string[];
  readonly width: number;
  readonly height: number;
  /** The Editor's UI scale; 1 by default. */
  readonly uiScale?: Optional<number>;
  /**
   * Instead of `uiScale`: one shot per UI scale of `width` x `height` logical pixels, named
   * `<theme>-<state>@<scale>x.png`.
   */
  readonly scales?: Optional<readonly number[]>;
  /** Hides the Viewport's frame stats, which differ from shot to shot. */
  readonly hideStats?: Optional<boolean>;
}

/** Each UI scale to shoot at, with its file name suffix and its size in device pixels. */
function runsOf({ width, height, uiScale = 1, scales }: ShotOptions) {
  return (
    scales?.map((s) => ({
      uiScale: s,
      suffix: `@${s}x`,
      size: { width: Math.round(width * s), height: Math.round(height * s) },
    })) ?? [{ uiScale, suffix: "", size: { width, height } }]
  );
}

export interface EditorShotOptions extends ShotOptions {
  /** The locales to shoot in; en-US by default. */
  readonly locales?: Optional<readonly Locale[]>;
  readonly adapter: "software" | "hardware";
  /** The Host root, which holds the Import Cache. */
  readonly root: string;
  /** Where user Themes come from, so `themes` may name them; none shoots built-in Themes only. */
  readonly preferences?: Optional<UserPreferenceStore>;
}

export interface EditorShot {
  readonly locale: Locale;
  readonly theme: string;
  readonly state: string;
  readonly uiScale: number;
  readonly path: string;
  /** The Selection `editor.state` reports as the shot is taken. */
  readonly selection: readonly string[];
  /** Play's state as `editor.state` reports it then. */
  readonly play: EditorState["play"];
}

/** The Project's Editor files a shot reads, and never writes, so a shot leaves the Project as it was. */
export function shotFiles(project: string): Pick<EditorPluginOptions, "hierarchy"> {
  const hierarchy = projectEditorFile(project, "hierarchy.toml");
  return { hierarchy: { read: () => hierarchy.read(), write: async () => {} } };
}

/**
 * Shoots each state at each UI scale in each locale on an App Host of its own, running `main` in
 * Edit Mode and the Editor App, switching Themes with `view.theme`, and lists the PNGs. Every Step,
 * state and shot is a protocol call, as an agent makes it.
 */
export async function shootEditor(options: EditorShotOptions): Promise<EditorShot[]> {
  checkStates(options.states);
  const templates = await startTemplates(shippedTemplates);
  const shots: EditorShot[] = [];
  for (const locale of options.locales ?? ["en-US"]) {
    const prefix = locale === "en-US" ? "" : `${locale}-`;
    for (const { uiScale, suffix, size } of runsOf(options)) {
      for (const name of options.states) {
        let inputFocus = { appId: "editor", window: "main" };
        const appHost = await createAppHost({
          game: options.project,
          mode: "edit",
          gpu: options.adapter,
          root: options.root,
          paused: true,
          configure: { "icicle.render": size },
          // Every frame is an app.step below.
          requestFrame: () => {},
          editor: (host) =>
            editorPlugin({
              connect: host.connect,
              project: resolve(options.project),
              ...shotFiles(resolve(options.project)),
              projects: projectSession(host, shippedTemplates, templates),
              uiScale,
              locale,
              ...(name === "start"
                ? { preferences: recentPreferences(options.preferences) }
                : options.preferences && { preferences: options.preferences }),
            }),
          // Shot as the desktop Editor's frameless window, with its window controls.
          nativeWindow: {
            window: () => ({
              width: size.width / uiScale,
              height: size.height / uiScale,
              scaleFactor: uiScale,
              maximized: false,
              minimized: false,
              fullscreen: false,
              focused: true,
              inputFocus,
            }),
            setInputFocus({ appId, window }) {
              inputFocus = { appId, window };
              return null;
            },
          },
        });
        try {
          const main = createInspectionClient(appHost.connect("main"));
          const editor = createInspectionClient(appHost.connect("editor"));
          const play = createInspectionClient(appHost.connect("play"));
          await editor.call("app.pause", {});
          /** Whether main is in the Host still: the Start Screen has none. */
          const hasMain = () => appHost.apps().some((a) => a.appId === "main");
          // The Game Apps Step first, so the Editor App shows their Window Textures of the same
          // frame; the Play App's clock stays where its state put it.
          const step = async (frames: number) => {
            for (let i = 0; i < frames; i++) {
              if (hasMain()) await main.call("app.step", {});
              if (appHost.apps().some((a) => a.appId === "play")) {
                await play.call("app.step", { dt: 0 });
              }
              await editor.call("app.step", {});
            }
          };
          const settle = async () => {
            const deadline = performance.now() + 30_000;
            for (;;) {
              if (!hasMain()) break;
              const [{ importing, baking }, { scene }] = await Promise.all([
                main.call("asset.jobs", {}),
                editor.call("editor.state", {}),
              ]);
              if (importing + baking === 0 && (appHost.project === undefined || scene !== null)) {
                break;
              }
              if (performance.now() > deadline) {
                throw new Error(
                  "Timed out waiting for editor-shot scene and asset jobs to settle.",
                );
              }
              await delay(10);
            }
            // Frames for the Editor to read what it draws from main, such as the selected
            // entities' Transforms, and send main its render-side state, whose pipelines main
            // then requests, such as the Highlight's and the Gizmo's.
            await step(3);
            if (hasMain()) await main.call("render.ready", {});
            if (appHost.apps().some((a) => a.appId === "play")) {
              await play.call("render.ready", {});
            }
            await editor.call("render.ready", {});
            // Frames for the answers to the Editor's protocol calls to rebuild its UI; the status
            // bar reads main at most 4 times a second, so a quarter second of them and then some.
            await step(18);
          };
          await step(1);
          await settle();
          await states[name]?.(editor, main, play);
          if (options.hideStats) {
            await editor.call("editor.run_command", {
              id: "viewport.toggle-stats",
              args: { visible: false },
            });
          }
          for (const theme of options.themes) {
            await editor.call("editor.run_command", {
              id: "view.theme",
              args: { theme, persist: false },
            });
            await settle();
            const path = resolve(options.out, `${prefix}${theme}-${name}${suffix}.png`);
            await editor.call("render.screenshot", { path });
            const { selection, play: playState } = await editor.call("editor.state", {});
            shots.push({
              locale,
              theme,
              state: name,
              uiScale,
              path,
              selection: selection.entities,
              play: playState,
            });
          }
        } finally {
          await appHost.close();
        }
      }
    }
  }
  return shots;
}

/** `icicle editor-shot`: writes Editor screenshots and prints what it wrote. */
export async function editorShot(
  args: readonly string[],
  io: { readonly stdout: { write(text: string): unknown } },
): Promise<number> {
  const { values, positionals } = parseArgs({
    args: [...args],
    allowPositionals: true,
    options: editorShotFlags,
  });
  const project = values.demo ? demoProject : positionals[0];
  if (project === undefined || positionals.length > (values.demo ? 0 : 1)) {
    throw usageError("Name one Project directory or --demo.");
  }
  if (values.out === undefined) throw usageError("Name the output directory with --out.");
  const size = /^(\d+)x(\d+)$/.exec(values.size);
  if (!size) throw usageError(`--size takes <width>x<height>, not "${values.size}".`);
  const named = values.theme === "all" ? BUILTIN_THEMES.map((t) => t.id).join(",") : values.theme;
  const ids = await themeIds(named);
  const themes = named.split(",");
  const unknown = themes.find((id) => !ids.includes(id));
  if (unknown !== undefined) {
    throw usageError(`--theme takes all or theme ids (${ids.join(", ")}), not "${unknown}".`);
  }
  // User Themes come from the user config directory; the rest of its preferences stay out of shots.
  const { watch: _, ...store } = createUserPreferenceStore(userConfigDir());
  const preferences =
    ids.length > BUILTIN_THEMES.length ? { ...store, readSettings: async () => ({}) } : undefined;
  const locales = (values.locale === "all" ? LOCALES : values.locale.split(",")) as Locale[];
  const badLocale = locales.find((tag) => !LOCALES.includes(tag));
  if (badLocale !== undefined) {
    throw usageError(
      `--locale takes all or Editor locales (${LOCALES.join(", ")}), not "${badLocale}".`,
    );
  }
  const uiScale = uiScaleOf("ui-scale", values["ui-scale"]);
  const scales = values.scale?.split(",").map((text) => uiScaleOf("scale", text));
  const adapter = oneOf("adapter", values.adapter, ["software", "hardware"]) ?? "software";
  const names = values.state.split(",");
  checkStates(names);
  // The Host's root holds the Import Cache and Editor preferences: a scratch one keeps the Project
  // untouched and the shots free of local preferences.
  const remove = () => {
    process.off("SIGINT", end).off("SIGTERM", end);
    rmSync(root, { recursive: true, force: true, maxRetries: 10 });
  };
  const end = (signal: NodeJS.Signals) => {
    remove();
    process.kill(process.pid, signal);
  };
  // Before there is a directory: no signal comes between the two without removing it.
  process.on("SIGINT", end).on("SIGTERM", end);
  const root = mkdtempSync(join(tmpdir(), "icicle-editor-shot-"));
  const common = {
    project,
    out: values.out,
    themes,
    states: names,
    width: Number(size[1]),
    height: Number(size[2]),
    uiScale,
    ...(scales ? { scales } : {}),
    hideStats: values["hide-stats"] === true,
  };
  const shots = await shootEditor({
    ...common,
    locales,
    adapter,
    root,
    ...(preferences && { preferences }),
  }).finally(remove);
  io.stdout.write(`${JSON.stringify({ ok: true, shots })}\n`);
  return 0;
}
