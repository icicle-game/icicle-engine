import { readFile } from "node:fs/promises";
import { join, resolve } from "node:path";
import type { Optional } from "@icicle-engine/core";
import { writeWhole } from "@icicle-engine/node-io";
import { parse, stringify } from "smol-toml";

/** The recent Projects kept, the oldest beyond them dropped. */
const maxProjects = 10;
const file = (userDir: string) => join(userDir, "recent.toml");
const isPaths = (value: unknown): value is string[] =>
  Array.isArray(value) && value.every((path) => typeof path === "string");

/**
 * The Projects opened lately as their file lists them, the latest first: none without the file,
 * undefined for a file that is no list of paths, which is never written over.
 */
async function listed(userDir: string): Promise<Optional<string[]>> {
  const path = file(userDir);
  const none = (why?: string) => {
    console.warn(
      `${path} is no list of recent Projects, ${why}; none are listed, and the file is left as it is.`,
    );
    return undefined;
  };
  let projects: unknown;
  try {
    ({ projects } = parse(await readFile(path, "utf8")));
  } catch (e) {
    if ((e as NodeJS.ErrnoException).code === "ENOENT") return [];
    // The first line of the message says what is wrong; the rest shows where.
    const [what] = (e as Error).message.split("\n");
    return none(what);
  }
  return isPaths(projects) ? projects : none('"projects" is no array of paths');
}

/** The Projects opened lately, the latest first, no more than the Editor keeps. */
export async function recentProjects(userDir: string): Promise<string[]> {
  return ((await listed(userDir)) ?? []).slice(0, maxProjects);
}

/** Puts `dir` first among the recent Projects, where it is listed once. */
export async function rememberProject(userDir: string, dir: string): Promise<void> {
  const projects = await listed(userDir);
  if (projects === undefined) return;
  const path = resolve(dir);
  await save(userDir, [path, ...projects.filter((p) => p !== path)]);
}

/** Drops `path` from the recent Projects. */
export async function forgetProject(userDir: string, path: string): Promise<void> {
  const projects = await listed(userDir);
  if (projects === undefined) return;
  await save(
    userDir,
    projects.filter((p) => p !== path),
  );
}

const save = (userDir: string, projects: readonly string[]): Promise<void> =>
  writeWhole(file(userDir), Buffer.from(stringify({ projects: projects.slice(0, maxProjects) })));
