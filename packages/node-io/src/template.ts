import { existsSync } from "node:fs";
import { cp, mkdir, readdir, writeFile } from "node:fs/promises";
import { dirname, join, relative, resolve, sep } from "node:path";
import { projectManifestFile } from "@icicle-engine/core";

/** One or more root directories holding Project Template subdirectories (earlier roots win). */
export type TemplateRoots = string | readonly string[];

const rootList = (roots: TemplateRoots): readonly string[] =>
  typeof roots === "string" ? [roots] : roots;

/** Root-level files/directories that belong only to a monorepo example package, not a standalone Project. */
const monorepoOnly = new Set([
  "package.json",
  "vite.config.ts",
  "tsconfig.json",
  "tsconfig.workspace.json",
  "scripts",
  "__golden__",
  ".tsbuild",
]);

/** The standalone Project `tsconfig.json` written when copying a monorepo example into a new Project. */
const standaloneTsconfig = `${JSON.stringify(
  { extends: "./.icicle/tsconfig.json", include: ["src"] },
  null,
  2,
)}\n`;

/** The engine's files, which are TOML. */
const tomlFiles = ["project.icicle", "*.scene", "*.material", "*.vfx", "*.anim", "*.run"];
/** Those that hold another file's Asset Id. */
const sidecars = ["*.import", "*.uid"];

const gitattributes = `# The engine's files are TOML. Two branches that each give a file its id conflict instead of merging
# to two ids in one file.
${tomlFiles.map((f) => `${f} text eol=lf linguist-language=TOML\n`).join("")}${sidecars
  .map((f) => `${f} text eol=lf linguist-language=TOML -merge\n`)
  .join("")}`;

const vscodeSettings = {
  "files.associations": Object.fromEntries([...tomlFiles, ...sidecars].map((f) => [f, "toml"])),
};

/** Files a Project Template has that a monorepo example leaves to its repository. */
const standaloneFiles: Readonly<Record<string, string>> = {
  ".gitattributes": gitattributes,
  ".gitignore": ".icicle/\ndist/\nnode_modules/\n",
  ".vscode/settings.json": `${JSON.stringify(vscodeSettings, null, 2)}\n`,
  "tsconfig.json": standaloneTsconfig,
};

/**
 * Whether a path within a Project Template belongs to the template itself: excludes build and
 * tooling directories left by the Editor or a release build, ignoring directories above the template.
 */
function isTemplateFile(within: string, stripMonorepo: boolean): boolean {
  const parts = within.split(sep);
  if (parts.some((part) => part === ".icicle" || part === "dist" || part === "node_modules")) {
    return false;
  }
  if (stripMonorepo && parts[0] !== undefined && monorepoOnly.has(parts[0])) return false;
  return true;
}

/** Whether `dir` is a valid template candidate: either a plain template or a monorepo example with a Project Manifest. */
const isTemplateDir = (dir: string): boolean =>
  !existsSync(join(dir, "package.json")) || existsSync(join(dir, projectManifestFile));

/** Resolves available template names to their source directories across `roots` (earlier roots win). */
async function templateSources(roots: TemplateRoots): Promise<Map<string, string>> {
  const found = new Map<string, string>();
  for (const dir of rootList(roots)) {
    const entries = await readdir(dir, { withFileTypes: true }).catch(
      (e: NodeJS.ErrnoException) => {
        if (e.code === "ENOENT") return [];
        throw e;
      },
    );
    for (const entry of entries) {
      if (!entry.isDirectory() || found.has(entry.name)) continue;
      const source = join(dir, entry.name);
      if (isTemplateDir(source)) found.set(entry.name, source);
    }
  }
  return found;
}

/** Lists the Project Template names (direct subdirectories) under `roots`, sorted. */
export async function listProjectTemplates(roots: TemplateRoots): Promise<string[]> {
  return [...(await templateSources(roots)).keys()].sort();
}

export type CopyProjectTemplateResult =
  | { readonly ok: true; readonly dir: string }
  | { readonly ok: false; readonly reason: "bad-template"; readonly available: readonly string[] }
  | { readonly ok: false; readonly reason: "not-empty" };

/**
 * Copies Project Template `template` from `roots` into `targetDir`, creating missing parent
 * directories. Returns `bad-template` with sorted available names when `template` is not found
 * under `roots`, or `not-empty` when `targetDir` already holds files. When copying a monorepo
 * example (one with a `package.json`), strips monorepo scaffolding and writes the files
 * of a standalone Project: `.gitattributes`, `.gitignore`, `.vscode/settings.json` and a
 * `tsconfig.json` extending `./.icicle/tsconfig.json`.
 */
export async function copyProjectTemplate(
  roots: TemplateRoots,
  template: string,
  targetDir: string,
): Promise<CopyProjectTemplateResult> {
  const sources = await templateSources(roots);
  const source = sources.get(template);
  if (source === undefined) {
    return { ok: false, reason: "bad-template", available: [...sources.keys()].sort() };
  }
  const dest = resolve(targetDir);
  const existing = await readdir(dest).catch(() => []);
  if (existing.length > 0) return { ok: false, reason: "not-empty" };
  const stripMonorepo = existsSync(join(source, "package.json"));
  await mkdir(dest, { recursive: true });
  // Never overwrites: the directory was empty a moment ago.
  await cp(source, dest, {
    recursive: true,
    force: false,
    filter: (src) => isTemplateFile(relative(source, src), stripMonorepo),
  });
  if (stripMonorepo) {
    for (const [file, text] of Object.entries(standaloneFiles)) {
      await mkdir(dirname(join(dest, file)), { recursive: true });
      await writeFile(join(dest, file), text);
    }
  }
  return { ok: true, dir: dest };
}
