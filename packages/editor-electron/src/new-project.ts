import { cp, mkdir, readdir, stat } from "node:fs/promises";
import { isAbsolute, join, relative, sep } from "node:path";
import { fileURLToPath } from "node:url";
import type { Optional } from "@icicle-engine/core";
import { engineRoot } from "./engine-resolve.ts";

const isDirectory = async (path: string): Promise<boolean> =>
  (await stat(path).catch(() => undefined))?.isDirectory() ?? false;

/**
 * Whether a file is the template's own, by its path within the template: not what the Editor or a
 * release build left there. Only within it counts, as the templates may lie under such a directory.
 */
const templateFile = (within: string): boolean =>
  !within
    .split(sep)
    .some((part) => part === ".icicle" || part === "dist" || part === "node_modules");

/**
 * The directory of the Project Template `name` under `templates`, which `name` names directly:
 * undefined for any other, such as one that would lead out of the templates.
 */
async function templateDir(templates: URL, name: string): Promise<Optional<string>> {
  if (name === "" || name === "." || name === ".." || /[\\/]/.test(name)) return undefined;
  const path = join(fileURLToPath(templates), name);
  return (await isDirectory(path)) ? path : undefined;
}

/**
 * Whether `name`, trimmed, is a folder name on Windows too: 1 to 64 characters, none a Windows
 * file name cannot hold, nor a control character, nor a dot or a space at its end.
 */
function isFolderName(name: string): boolean {
  const characters = [...name];
  return (
    characters.length >= 1 &&
    characters.length <= 64 &&
    name !== "." &&
    name !== ".." &&
    !/[<>:"/\\|?*]/.test(name) &&
    !characters.some((c) => c.charCodeAt(0) < 32) &&
    !/[. ]$/.test(name)
  );
}

/** What comes of creating a Project: where it is, or why it was not, or what stopped it. */
export type CreateProjectResult =
  | { dir: string }
  | { error: "bad-template" | "bad-name" | "bad-parent" | "exists" }
  | { error: "failed"; message: string };

/**
 * Creates a Project named `request.name` (trimmed) in the existing directory `request.parent`, by
 * copying the Project Template `request.template` of `templates` there. Nothing is written unless
 * the request passes every check: the template, the name, the location, then the folder itself.
 */
export async function createProject(
  request: { parent: string; name: string; template: string },
  templates: URL = new URL("templates/", engineRoot),
): Promise<CreateProjectResult> {
  const template = await templateDir(templates, request.template);
  if (template === undefined) return { error: "bad-template" };
  const name = request.name.trim();
  if (!isFolderName(name)) return { error: "bad-name" };
  const { parent } = request;
  if (!isAbsolute(parent) || !(await isDirectory(parent))) return { error: "bad-parent" };
  const dir = join(parent, name);
  if ((await readdir(dir).catch(() => [])).length > 0) return { error: "exists" };
  try {
    await mkdir(dir, { recursive: true });
    // Never overwrites: the directory was empty a moment ago.
    await cp(template, dir, {
      recursive: true,
      force: false,
      filter: (src) => templateFile(relative(template, src)),
    });
  } catch (e) {
    // What was written stays: the directory was new, or empty.
    return { error: "failed", message: (e as Error).message };
  }
  return { dir };
}
