import { existsSync } from "node:fs";
import { readdir, rm } from "node:fs/promises";
import { basename, resolve, sep } from "node:path";
import { IcicleError, type OpenedProject, type Optional } from "@icicle-engine/core";
import { bake } from "./bake.ts";
import { openProject } from "./headless.ts";

/** Whether `parent` is `child` or an ancestor directory of `child`. */
export function containsPath(parent: string, child: string): boolean {
  return child === parent || child.startsWith(`${parent}${sep}`);
}

export interface PublishStageOptions {
  readonly projectDir: string;
  readonly outDir: string;
  /** Target suffix appended to `<name>-<suffix>`, such as `"web"` or `"linux-x64"`. */
  readonly suffix: string;
  /** Output bundle name; the Project directory name by default. */
  readonly name?: Optional<string>;
  /** Bakes Assets and validates references; true by default. */
  readonly bake?: Optional<boolean>;
}

/** Validated staging target passed to a Desktop or Web publisher with rollback on error. */
export interface PublishStage {
  readonly projectDir: string;
  readonly opened: OpenedProject;
  readonly name: string;
  readonly outRoot: string;
  readonly outputDir: string;
  readonly shouldBake: boolean;
  /** Runs `bake(projectDir, { out: destDir })`, throwing `icicle.invalid_input` on any problem. */
  bakeInto(destDir: string): Promise<number>;
}

/**
 * Validates `projectDir` as a Project, resolves `<outDir>/<name>-<suffix>`, rejects outputs that
 * contain the Project, and cleans up partial `outputDir` (and a newly created empty `outRoot`) on
 * any error thrown by `run`.
 */
export async function withPublishTarget<T>(
  options: PublishStageOptions,
  run: (stage: PublishStage) => Promise<T>,
): Promise<T> {
  const projectDir = resolve(options.projectDir);
  const opened = await openProject(projectDir, { baked: false });
  if (!opened) {
    throw new IcicleError("icicle.invalid_input", `"${projectDir}" is not a Project.`);
  }
  const name = options.name ?? basename(projectDir);
  const outRoot = resolve(options.outDir);
  const outputDir = resolve(outRoot, `${name}-${options.suffix}`);
  if (containsPath(outputDir, projectDir)) {
    throw new IcicleError(
      "icicle.invalid_input",
      `Output directory "${outputDir}" cannot contain the Project directory.`,
    );
  }
  const hadOutRoot = existsSync(outRoot);
  const shouldBake = options.bake ?? true;
  const stage: PublishStage = {
    projectDir,
    opened,
    name,
    outRoot,
    outputDir,
    shouldBake,
    async bakeInto(destDir) {
      const result = await bake(projectDir, { out: destDir });
      if (result.problems.length > 0) {
        throw new IcicleError("icicle.invalid_input", result.problems.join("\n"));
      }
      return result.assets;
    },
  };
  try {
    return await run(stage);
  } catch (e) {
    await rm(outputDir, { recursive: true, force: true }).catch(() => {});
    if (!hadOutRoot) {
      const remaining = await readdir(outRoot).catch(() => undefined);
      if (remaining?.length === 0) {
        await rm(outRoot, { recursive: true, force: true }).catch(() => {});
      }
    }
    throw e;
  }
}
