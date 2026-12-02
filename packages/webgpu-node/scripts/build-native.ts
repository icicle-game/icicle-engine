import { execFileSync } from "node:child_process";
import { existsSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

// Builds wgpu-native (a checkout at WGPU_NATIVE_DIR, tag v29.0.1.1 with native/wgpu-native.patch
// applied) with cargo, then the addon with CMake into native/build.
const nativeDir = resolve(dirname(fileURLToPath(import.meta.url)), "../native");
const buildDir = join(nativeDir, "build");
const wgpuDir = process.env.WGPU_NATIVE_DIR;
if (!wgpuDir) throw new Error("Set WGPU_NATIVE_DIR to a patched wgpu-native v29.0.1.1 checkout.");

execFileSync("cargo", ["build", "--release"], {
  cwd: wgpuDir,
  stdio: "inherit",
  env: { ...process.env, RUSTUP_TOOLCHAIN: process.env.RUSTUP_TOOLCHAIN ?? "stable" },
});
execFileSync(
  "cmake",
  [
    "-S",
    nativeDir,
    "-B",
    buildDir,
    "-G",
    "Ninja",
    "-DCMAKE_BUILD_TYPE=Release",
    `-DWGPU_NATIVE_DIR=${wgpuDir}`,
  ],
  { stdio: "inherit" },
);
execFileSync("cmake", ["--build", buildDir], { stdio: "inherit" });
const output = join(buildDir, "icicle-webgpu.node");
if (!existsSync(output)) throw new Error(`Native build finished without producing "${output}".`);
process.stdout.write(`Built WebGPU addon: ${output}\n`);
