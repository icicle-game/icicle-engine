/**
 * Finds naga, the shader compiler of wgpu, for the gpu-node check that every shader the tests
 * create also compiles there; says once why the check is skipped when there is none.
 */
import { spawnSync } from "node:child_process";
import { homedir } from "node:os";
import { join } from "node:path";
import type { TestProject } from "vitest/node";

declare module "vitest" {
  export interface ProvidedContext {
    /** The naga executable, or "" when the check is skipped. */
    naga: string;
  }
}

export function setup(project: TestProject): void {
  const candidates = [process.env.ICICLE_NAGA, "naga", join(homedir(), ".cargo", "bin", "naga")];
  const naga = candidates.find((c) => c && spawnSync(c, ["--version"]).status === 0) ?? "";
  if (!naga) {
    console.warn(
      "naga not found, so shaders are not checked against wgpu's compiler: install it with `cargo install naga-cli --version 29.0.3 --locked`, or set ICICLE_NAGA to its path.",
    );
  }
  project.provide("naga", naga);
}
