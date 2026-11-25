import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { parse, stringify } from "smol-toml";
import { writeWhole } from "./write-whole.ts";

const file = (userDir: string) => join(userDir, "recent.toml");
const isPaths = (value: unknown): value is string[] =>
  Array.isArray(value) && value.every((path) => typeof path === "string");

/**
 * The Projects opened lately as their file lists them, the latest first: none without the file,
 * undefined for a file that is no list of paths, which is never written over.
 */
async function listed(userDir: string): Promise<string[] | undefined> {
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

/** The Projects opened lately, the latest first. */
export async function recentProjects(userDir: string): Promise<string[]> {
  return (await listed(userDir)) ?? [];
}

/** Drops `path` from the recent Projects. */
export async function forgetProject(userDir: string, path: string): Promise<void> {
  const projects = await listed(userDir);
  if (projects === undefined) return;
  await writeWhole(
    file(userDir),
    Buffer.from(stringify({ projects: projects.filter((p) => p !== path) })),
  );
}
