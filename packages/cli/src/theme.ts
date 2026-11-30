import { readFile } from "node:fs/promises";
import { basename, resolve } from "node:path";
import { parseArgs } from "node:util";
import { IcicleError } from "@icicle-engine/core";
import { availableTheme, themeInfo } from "@icicle-engine/editor";
import { createUserPreferenceStore, userConfigDir } from "@icicle-engine/node-io";
import { BUILTIN_THEMES, resolveThemeCatalog, type ThemeEntry } from "@icicle-engine/ui";

/**
 * The Theme ids `--theme` may name for `named`, comma-separated: the built-in Themes, then, when
 * it names another, the user's.
 */
export async function themeIds(named: string): Promise<string[]> {
  const builtins = BUILTIN_THEMES.map((t) => t.id);
  if (named.split(",").every((id) => builtins.includes(id))) return builtins;
  const files = await createUserPreferenceStore(userConfigDir())
    .listThemes()
    .catch(() => []);
  return [...builtins, ...files.map((f) => f.id)];
}

const usage = (message: string) =>
  new IcicleError(
    "icicle.invalid_input",
    `${message}\nUsage: icicle theme list [--json] | icicle theme check <id|file.toml> [--json]`,
  );

const diagnosticLines = (entry: ThemeEntry) =>
  entry.diagnostics.map((d) => `${d.severity} ${d.path === "" ? "" : `${d.path}: `}${d.message}`);

/** The contrast report of a Theme that loads, failures first. */
function reportLines(entry: ThemeEntry): string[] {
  const { contrast = [] } = themeInfo(entry);
  return [...contrast]
    .sort((a, b) => Number(a.pass) - Number(b.pass))
    .map((c) => {
      const measure = `${c.ratio.toFixed(2)}:1 ${c.pass ? "≥" : "<"} ${c.floor}:1`;
      return `${c.pass ? "pass" : "FAIL"}  ${measure.padEnd(16)}${c.fg} on ${c.bg}`;
    });
}

/**
 * `icicle theme list` and `icicle theme check <id|file>`: the built-in and user Themes of the user
 * config directory, their diagnostics and contrast report, without an Editor running.
 */
export async function themeCommand(
  args: readonly string[],
  io: { readonly stdout: { write(text: string): unknown } },
): Promise<number> {
  const { values, positionals } = parseArgs({
    args: [...args],
    allowPositionals: true,
    options: { json: { type: "boolean" } },
  });
  const [action, target, ...extra] = positionals;
  const files = await createUserPreferenceStore(userConfigDir()).listThemes();
  if (action === "list" && target === undefined) {
    const catalog = resolveThemeCatalog(BUILTIN_THEMES, files);
    if (values.json) {
      io.stdout.write(`${JSON.stringify({ ok: true, themes: catalog.map(availableTheme) })}\n`);
      return 0;
    }
    const width = Math.max(...catalog.map((e) => e.id.length)) + 2;
    for (const e of catalog) {
      io.stdout.write(`${e.id.padEnd(width)}${e.status.padEnd(8)}${e.source.padEnd(9)}${e.name}\n`);
    }
    return 0;
  }
  if (action !== "check" || target === undefined || extra.length > 0) {
    throw usage("Name list, or check and one Theme id or file.");
  }
  const isFile = target.endsWith(".toml");
  let id = target;
  let catalogFiles = files;
  if (isFile) {
    const path = resolve(target);
    id = basename(path, ".toml");
    const text = await readFile(path, "utf8");
    catalogFiles = [...files.filter((f) => f.id !== id), { id, path, text }];
  }
  const catalog = resolveThemeCatalog(BUILTIN_THEMES, catalogFiles);
  // A file is checked as the user Theme it is, even when it reuses a built-in id.
  const entry = catalog.find((e) => e.id === id && (!isFile || e.source === "user"));
  if (!entry) throw usage(`No Theme "${id}"; icicle theme list lists them.`);
  if (values.json) {
    io.stdout.write(`${JSON.stringify(themeInfo(entry))}\n`);
  } else {
    const where = entry.path === undefined ? "" : ` · ${entry.path}`;
    const lines = [
      `${entry.id}: ${entry.status}${where}`,
      ...diagnosticLines(entry),
      ...reportLines(entry),
    ];
    io.stdout.write(`${lines.join("\n")}\n`);
  }
  return entry.status === "broken" ? 1 : 0;
}
