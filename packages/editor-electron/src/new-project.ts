import { stat } from "node:fs/promises";
import { isAbsolute, join } from "node:path";
import { fileURLToPath } from "node:url";
import { copyProjectTemplate, listProjectTemplates } from "@icicle-engine/node-io";
import { engineRoot } from "./engine-resolve.ts";

const isDirectory = async (path: string): Promise<boolean> =>
  (await stat(path).catch(() => undefined))?.isDirectory() ?? false;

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

const defaultTemplateRoots = (): readonly string[] => [
  fileURLToPath(new URL("templates/", engineRoot)),
  fileURLToPath(new URL("examples/", engineRoot)),
];

/**
 * Creates a Project named `request.name` (trimmed) in the existing directory `request.parent`, by
 * copying the Project Template `request.template` of `templates` there. Nothing is written unless
 * the request passes every check: the template, the name, the location, then the folder itself.
 */
export async function createProject(
  request: { parent: string; name: string; template: string },
  templates?: URL | readonly URL[],
): Promise<CreateProjectResult> {
  const roots =
    templates === undefined
      ? defaultTemplateRoots()
      : templates instanceof URL
        ? fileURLToPath(templates)
        : templates.map((u) => fileURLToPath(u));
  if (!(await listProjectTemplates(roots)).includes(request.template)) {
    return { error: "bad-template" };
  }
  const name = request.name.trim();
  if (!isFolderName(name)) return { error: "bad-name" };
  const { parent } = request;
  if (!isAbsolute(parent) || !(await isDirectory(parent))) return { error: "bad-parent" };
  const dir = join(parent, name);
  try {
    const result = await copyProjectTemplate(roots, request.template, dir);
    if (!result.ok) return { error: result.reason === "bad-template" ? "bad-template" : "exists" };
    return { dir: result.dir };
  } catch (e) {
    // What was written stays: the directory was new, or empty.
    return { error: "failed", message: (e as Error).message };
  }
}
