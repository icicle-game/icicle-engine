import { execFileSync } from "node:child_process";
import { existsSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

// CMake fetches wgpu-native, patches it and builds it with cargo, then builds the addon beside it.
const nativeDir = resolve(dirname(fileURLToPath(import.meta.url)), "../native");
const buildDir = join(nativeDir, "build");
const cmakeArgs = ["-S", nativeDir, "-B", buildDir, "-G", "Ninja", "-DCMAKE_BUILD_TYPE=Release"];
if (process.platform === "win32" && process.env.NODE_LIB_PATH) {
  cmakeArgs.push(`-DNODE_LIB_PATH=${process.env.NODE_LIB_PATH}`);
}
execFileSync("cmake", cmakeArgs, { stdio: "inherit" });
execFileSync("cmake", ["--build", buildDir], { stdio: "inherit" });
const output = join(buildDir, "icicle-webgpu.node");
if (!existsSync(output)) throw new Error(`Native build finished without producing "${output}".`);
process.stdout.write(`Built WebGPU addon: ${output}\n`);
