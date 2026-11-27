import { cp, mkdir, readdir } from "node:fs/promises";
import { join, relative, resolve, sep } from "node:path";

/**
 * Whether a path within a Project Template belongs to the template itself: excludes build and
 * tooling directories left by the Editor or a release build, ignoring directories above the template.
 */
const isTemplateFile = (within: string): boolean =>
  !within
    .split(sep)
    .some((part) => part === ".icicle" || part === "dist" || part === "node_modules");

/** Lists the Project Template names (direct subdirectories) under `templatesDir`, sorted. */
export async function listProjectTemplates(templatesDir: string): Promise<string[]> {
  const entries = await readdir(templatesDir, { withFileTypes: true }).catch(
    (e: NodeJS.ErrnoException) => {
      if (e.code === "ENOENT") return [];
      throw e;
    },
  );
  return entries
    .filter((d) => d.isDirectory())
    .map((d) => d.name)
    .sort();
}

export type CopyProjectTemplateResult =
  | { readonly ok: true; readonly dir: string }
  | { readonly ok: false; readonly reason: "bad-template"; readonly available: readonly string[] }
  | { readonly ok: false; readonly reason: "not-empty" };

/**
 * Copies Project Template `template` from `templatesDir` into `targetDir`, creating missing parent
 * directories. Returns `bad-template` with sorted available names when `template` is not a direct
 * subdirectory of `templatesDir`, or `not-empty` when `targetDir` already holds files.
 */
export async function copyProjectTemplate(
  templatesDir: string,
  template: string,
  targetDir: string,
): Promise<CopyProjectTemplateResult> {
  const available = await listProjectTemplates(templatesDir);
  if (!available.includes(template)) {
    return { ok: false, reason: "bad-template", available };
  }
  const dest = resolve(targetDir);
  const existing = await readdir(dest).catch(() => []);
  if (existing.length > 0) return { ok: false, reason: "not-empty" };
  const source = join(templatesDir, template);
  await mkdir(dest, { recursive: true });
  // Never overwrites: the directory was empty a moment ago.
  await cp(source, dest, {
    recursive: true,
    force: false,
    filter: (src) => isTemplateFile(relative(source, src)),
  });
  return { ok: true, dir: dest };
}
