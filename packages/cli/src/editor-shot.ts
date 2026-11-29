import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { parseArgs } from "node:util";
import {
  type App,
  addressedInspectionPlugin,
  bakedAssetSource,
  createInspectionClient,
  definePlugin,
  type Entity,
  type Host,
  IcicleError,
  type Optional,
  parseDocument,
  type Scene,
  SceneId,
  serveInspection,
} from "@icicle-engine/core";
import { loadDesktopNativeAddon } from "@icicle-engine/host-desktop";
import {
  type AppInputs,
  fileAssetSource,
  loadGame,
  nodeHost,
  projectInputs,
} from "@icicle-engine/host-node";
import { BUILTIN_THEMES, createPieEditorSession, type GpuEditorState } from "@icicle-engine/ui";

/** The 3D Project Template, which `--demo` shoots. */
export const demoProject: string = fileURLToPath(new URL("../../../templates/3d", import.meta.url));

/** Puts the Editor into a named state through its state, never through UI node ids. */
const states: Readonly<
  Record<string, (state: GpuEditorState, app: App, scene: Optional<Scene>) => void>
> = {
  default: () => {},
  /** Selects the start Scene's last Entity that has a Scene Id. */
  selected: (state, app, scene) => {
    const id = scene?.entities.findLast((e) => !e.id.startsWith("~"))?.id;
    const entity = id === undefined ? undefined : findBySceneId(app, id);
    if (entity === undefined) {
      throw new IcicleError(
        "icicle.invalid_input",
        'The "selected" state needs a start Scene with an Entity that has a Scene Id.',
      );
    }
    state.selectedEntity = entity;
  },
  menu: (state) => {
    state.openMenuId = "file";
  },
  settings: (state) => {
    state.settingsOpen = true;
  },
  palette: (state) => {
    state.commandPaletteOpen = true;
  },
};
export const editorShotStates: readonly string[] = Object.keys(states);

export const editorShotUsage: string = `Usage: icicle editor-shot <projectDir> | --demo --out <dir> [options]
Renders the GPU Editor headless, text by FreeType from system fonts, to <out>/<theme>-<state>.png.
  --demo                       shoot the 3D Project Template
  --theme <id>[,<id>]|all      default all; built-in ids: ${BUILTIN_THEMES.map((t) => t.id).join(", ")}
  --size <width>x<height>      default 1600x900
  --state <state>[,<state>]    default default; one of ${editorShotStates.join(", ")}
  --adapter software|hardware  default software
Unlike a real window: no pointer (so no hover), scale factor 1, and the FPS readout varies.`;

function findBySceneId(app: App, id: string): Optional<Entity> {
  const stack = [...app.world.roots()];
  for (let e = stack.pop(); e !== undefined; e = stack.pop()) {
    if (app.world.get(e, SceneId) === id) return e;
    stack.push(...app.world.children(e));
  }
  return undefined;
}

function checkStates(names: readonly string[]): void {
  const unknown = names.filter((s) => !Object.hasOwn(states, s));
  if (unknown.length > 0) {
    throw new IcicleError(
      "icicle.invalid_input",
      `Unknown editor state "${unknown.join('", "')}"; use ${editorShotStates.join(", ")}.`,
    );
  }
}

export interface EditorShotOptions {
  readonly project: string;
  readonly out: string;
  /** Built-in Theme ids. */
  readonly themes: readonly string[];
  readonly states: readonly string[];
  readonly width: number;
  readonly height: number;
  readonly host: Host;
}

/** Shoots each theme in each state, each in a fresh Editor session, and lists the PNGs. */
export async function shootEditor(
  options: EditorShotOptions,
): Promise<{ theme: string; state: string; path: string }[]> {
  checkStates(options.states);
  const inputs = await projectInputs<AppInputs>({ game: options.project });
  const game = await loadGame(inputs.game);
  const scene =
    typeof inputs.scene === "string"
      ? (parseDocument(await readFile(inputs.scene, "utf8")) as unknown as Scene)
      : inputs.scene;
  const assets =
    inputs.assets === undefined
      ? []
      : [
          definePlugin({
            name: inputs.baked ? "icicle.baked" : "icicle.files",
            register: [
              inputs.baked
                ? bakedAssetSource(
                    "icicle.baked",
                    fileAssetSource("icicle.baked", resolve(inputs.assets)).read,
                  )
                : fileAssetSource("icicle.files", resolve(inputs.assets)),
            ],
          }),
        ];
  const shots = [];
  for (const theme of options.themes) {
    for (const name of options.states) {
      const path = resolve(options.out, `${theme}-${name}.png`);
      const session = createPieEditorSession({
        plugins: [addressedInspectionPlugin, ...assets, game],
        host: options.host,
        ...(scene !== undefined ? { scene } : {}),
        configure: { "icicle.render": { width: options.width, height: options.height } },
        editor: { window: "main", theme },
      });
      try {
        await session.start();
        const app = session.editApp;
        await app.assets.settled();
        await session.tick(1 / 60);
        states[name]?.(session.state, app, scene);
        session.state.dirty = true;
        for (let i = 0; i < 3; i++) await session.tick(1 / 60);
        await app.assets.settled();
        await session.tick(1 / 60);
        const client = createInspectionClient(serveInspection(app));
        await client.call("render.ready", {});
        await client.call("render.screenshot", { path });
      } finally {
        await session.dispose();
      }
      shots.push({ theme, state: name, path });
    }
  }
  return shots;
}

/** A Node Host whose glyphs come from the desktop addon's FreeType rasterizer. */
function freetypeHost(adapter: "software" | "hardware", root: string): Host {
  const addon = loadDesktopNativeAddon();
  const fonts = addon.getFontStatus?.();
  if (!fonts?.available || !addon.rasterizeGlyph) {
    throw new IcicleError(
      "icicle.gpu",
      "The desktop addon found no fonts for FreeType, so text would fall back to the 5x7 bitmap font.",
    );
  }
  const rasterizeGlyph = addon.rasterizeGlyph.bind(addon);
  return { ...nodeHost({ adapter, root }), input: { drain: () => [] }, rasterizeGlyph };
}

/** `icicle editor-shot`: writes Editor screenshots and prints what it wrote. */
export async function editorShot(
  args: readonly string[],
  io: { readonly stdout: { write(text: string): unknown } },
): Promise<number> {
  const { values, positionals } = parseArgs({
    args: [...args],
    allowPositionals: true,
    options: {
      demo: { type: "boolean" },
      out: { type: "string" },
      theme: { type: "string", default: "all" },
      size: { type: "string", default: "1600x900" },
      state: { type: "string", default: "default" },
      adapter: { type: "string", default: "software" },
      help: { type: "boolean" },
    },
  });
  if (values.help) {
    io.stdout.write(`${editorShotUsage}\n`);
    return 0;
  }
  const bad = (message: string) =>
    new IcicleError("icicle.invalid_input", `${message}\n${editorShotUsage}`);
  const project = values.demo ? demoProject : positionals[0];
  if (project === undefined || positionals.length > (values.demo ? 0 : 1)) {
    throw bad("Name one Project directory or --demo.");
  }
  if (values.out === undefined) throw bad("Name the output directory with --out.");
  const size = /^(\d+)x(\d+)$/.exec(values.size);
  if (!size) throw bad(`--size takes <width>x<height>, not "${values.size}".`);
  const ids = BUILTIN_THEMES.map((t) => t.id);
  const themes = values.theme === "all" ? ids : values.theme.split(",");
  const unknown = themes.find((id) => !ids.includes(id));
  if (unknown !== undefined) {
    throw bad(`--theme takes all or built-in theme ids (${ids.join(", ")}), not "${unknown}".`);
  }
  const adapter = values.adapter;
  if (adapter !== "software" && adapter !== "hardware") {
    throw bad(`--adapter must be software or hardware, not "${adapter}".`);
  }
  const names = values.state.split(",");
  checkStates(names);
  // The Host's root holds the Import Cache and Editor preferences: a scratch one keeps the Project
  // untouched and the shots free of local preferences.
  const root = await mkdtemp(join(tmpdir(), "icicle-editor-shot-"));
  const shots = await shootEditor({
    project,
    out: values.out,
    themes,
    states: names,
    width: Number(size[1]),
    height: Number(size[2]),
    host: freetypeHost(adapter, root),
  }).finally(() => rm(root, { recursive: true, force: true }));
  io.stdout.write(`${JSON.stringify({ ok: true, shots })}\n`);
  return 0;
}
