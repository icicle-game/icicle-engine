import { mkdir, readdir, readFile, realpath, stat, writeFile } from "node:fs/promises";
import { homedir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { IcicleError } from "@icicle-engine/core";
import type { OpenedProject, ProjectSession } from "@icicle-engine/editor";
import { type AppHost, engineTsconfig } from "@icicle-engine/host-node";
import {
  copyProjectTemplate,
  listProjectTemplates,
  projectEditorFile,
  type TemplateRoots,
} from "@icicle-engine/node-io";

/**
 * The Project Template roots the engine ships, beside its packages as in the release bundle:
 * `templates/`, then the Project examples, which a copy strips to a standalone Project.
 */
export const shippedTemplates: readonly string[] = [
  fileURLToPath(new URL("../../../templates/", import.meta.url)),
  fileURLToPath(new URL("../../../examples/", import.meta.url)),
];

/** The Project Templates the Start Screen and `icicle new` offer, in the order they show. */
export const projectTemplates: readonly string[] = [
  "3d",
  "2d",
  "virtual-geometry",
  "realtime-gi",
  "particles",
  "showcase",
  "crowd",
  "orrery",
  "swarm",
  "physics-pile",
];

/** The Editor's files of the Project at `root`, in its `.icicle/editor/`. */
export const projectFiles = (root: string): OpenedProject => ({
  path: root,
  layout: projectEditorFile(root, "layout.toml"),
  hierarchy: projectEditorFile(root, "hierarchy.toml"),
  vfxGraph: projectEditorFile(root, "vfx-graph.toml"),
  assets: projectEditorFile(root, "assets.toml"),
  recovery: projectEditorFile(root, "recovery.json"),
});

/**
 * Writes the `.icicle/tsconfig.json` the Project's own `tsconfig.json` extends, which types its Game
 * against this engine, unless the same text is there; a failure only warns, as typing is no reason
 * to keep a Project from opening.
 */
export async function writeProjectTsconfig(root: string): Promise<void> {
  const file = join(root, ".icicle", "tsconfig.json");
  try {
    const tsconfig = engineTsconfig();
    if ((await readFile(file, "utf8").catch(() => undefined)) === tsconfig) return;
    await mkdir(dirname(file), { recursive: true });
    await writeFile(file, tsconfig);
  } catch (e) {
    console.warn(`Could not write ${file}: ${(e as Error).message}`);
  }
}

/** The templates of `offered` found under `roots`, in the order of `offered`. */
export async function startTemplates(
  roots: TemplateRoots,
  offered: readonly string[] = projectTemplates,
): Promise<string[]> {
  const all = await listProjectTemplates(roots);
  return offered.filter((t) => all.includes(t));
}

const isDirectory = async (path: string) =>
  (await stat(path).catch(() => undefined))?.isDirectory() ?? false;

/**
 * The `icicle editor` side of opening, making and closing Projects: `open` points `host` at the
 * Project and starts its `main`, `create` copies a template from `roots` as `icicle new` does.
 */
export function projectSession(
  host: AppHost,
  roots: TemplateRoots,
  templates: readonly string[],
  home: string = homedir(),
): ProjectSession {
  const expand = (path: string) => (/^~(?=$|[\\/])/.test(path) ? home + path.slice(1) : path);
  return {
    templates,
    home,
    async open(dir) {
      const root = await realpath(expand(dir)).catch(() => resolve(expand(dir)));
      const before = host.project?.root;
      try {
        await host.open(root);
      } catch (e) {
        // main of the new Project failed to start after the old one's went: open the old one again.
        if (host.project?.root !== before)
          await host.open(before).catch(() => host.open(undefined));
        throw e;
      }
      await writeProjectTsconfig(root);
      return projectFiles(root);
    },
    async create({ template, name, location }) {
      const copied = await copyProjectTemplate(roots, template, join(expand(location), name));
      if (copied.ok) return copied.dir;
      if (copied.reason === "not-empty") return undefined;
      throw new IcicleError("icicle.invalid_input", `Unknown template "${template}".`, {
        candidates: [...copied.available],
      });
    },
    close: () => host.open(undefined),
    exists: (paths) => Promise.all(paths.map(isDirectory)),
    async browse(dir) {
      const at = resolve(expand(dir));
      const entries = await readdir(at, { withFileTypes: true }).catch(() => []);
      const folders = entries
        .filter((e) => e.isDirectory() && !e.name.startsWith("."))
        .map((e) => join(at, e.name))
        .sort();
      return { parent: dirname(at) === at ? undefined : dirname(at), folders };
    },
  };
}
