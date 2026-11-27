// What the Editor window opens: node builtins only at runtime, as the main process imports no engine module.
import { statSync } from "node:fs";
import { dirname, resolve } from "node:path";
import type { Optional } from "@icicle-engine/core";
import { editorPath } from "./editor-paths.ts";

/**
 * The Project directory on the Editor's command line, or undefined for none: the first argument
 * that is no switch (after the main file, when `defaultApp` says Electron runs one), relative to
 * `cwd`; a file stands for the directory it is in.
 */
export function projectArg(
  argv: readonly string[],
  defaultApp: Optional<boolean>,
  cwd: string,
): Optional<string> {
  const args = argv.slice(1).filter((arg) => !arg.startsWith("-"));
  const arg = args[defaultApp ? 1 : 0];
  if (arg === undefined) return undefined;
  const path = resolve(cwd, arg);
  return statSync(path, { throwIfNoEntry: false })?.isFile() ? dirname(path) : path;
}

/** Why the window shows the start screen in place of a Project; `{}` when none was asked for. */
export type StartReason =
  | Record<string, never>
  | { error: "not-a-project" | "old-project"; path: string }
  | { error: "server-exited"; code: number };

/**
 * The Editor page on the dev server at `origin`: the Project's, or with `start`, the start screen
 * and why. `pageQuery` is added for tests, such as `record&locale=en-US`.
 */
export function editorUrl(origin: string, start: Optional<StartReason>, pageQuery: string): string {
  const query = [
    ...(start ? ["start"] : []),
    ...Object.entries(start ?? {}).map(([key, value]) => `${key}=${encodeURIComponent(value)}`),
    ...(pageQuery ? [pageQuery] : []),
  ];
  return `${origin}${editorPath}${query.length ? `?${query.join("&")}` : ""}`;
}
