import { execFileSync } from "node:child_process";
import { existsSync } from "node:fs";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";

const nativeDir = resolve(fileURLToPath(new URL("../native", import.meta.url)));
const buildDir = resolve(nativeDir, "build");
const libName =
  process.platform === "win32"
    ? "icicle_desktop.dll"
    : process.platform === "darwin"
      ? "libicicle_desktop.dylib"
      : "libicicle_desktop.so";

const configureArgs = ["-S", nativeDir, "-B", buildDir, "-DCMAKE_BUILD_TYPE=Release"];
execFileSync("cmake", configureArgs, { stdio: "inherit" });
execFileSync("cmake", ["--build", buildDir, "--config", "Release", "--parallel"], {
  stdio: "inherit",
});

const candidates = [resolve(buildDir, libName), resolve(buildDir, "Release", libName)];
const output = candidates.find((p) => existsSync(p));
if (!output) {
  throw new Error(`Native build finished without producing "${libName}" in "${buildDir}".`);
}
process.stdout.write(`Built native desktop library: ${output}\n`);
