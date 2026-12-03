import { readdir, realpath, stat } from "node:fs/promises";
import { homedir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { IcicleError } from "@icicle-engine/core";
import type { OpenedProject, ProjectSession } from "@icicle-engine/editor";
import { type AppHost, systemFiles } from "@icicle-engine/host-node";
import {
  copyProjectTemplate,
  listProjectTemplates,
  projectEditorFile,
  type TemplateRoots,
} from "@icicle-engine/node-io";
import { writeProjectTsconfig } from "./project-tsconfig.ts";
import { publishProject } from "./publish.ts";

export { writeProjectTsconfig } from "./project-tsconfig.ts";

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
  options?: { readonly reveal?: boolean },
): ProjectSession {
  const expand = (path: string) => (/^~(?=$|[\\/])/.test(path) ? home + path.slice(1) : path);
  let lastPublishedDir: string | undefined;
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
    async publish(request) {
      const root = host.project?.root;
      if (root === undefined) {
        throw new IcicleError("icicle.bad_state", "No Project is open to publish.");
      }
      const result = await publishProject({
        projectDir: root,
        target: request.target,
        outDir: resolve(expand(request.outDir)),
        name: request.name,
        bake: request.bake,
      });
      lastPublishedDir = resolve(result.outputDir);
      return result;
    },
    ...(options?.reveal !== false && {
      async revealPath(path: string) {
        const at = resolve(expand(path));
        if (lastPublishedDir === undefined || at !== lastPublishedDir) {
          throw new IcicleError(
            "icicle.forbidden",
            "Only the most recently published output directory can be revealed.",
          );
        }
        await systemFiles(process.platform).reveal(at, true);
      },
    }),
  };
}
