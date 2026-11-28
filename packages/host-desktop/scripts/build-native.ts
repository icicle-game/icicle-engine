import { execFileSync } from "node:child_process";
import { existsSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const scriptDir = dirname(fileURLToPath(import.meta.url));
const nativeDir = resolve(scriptDir, "../native");
const buildDir = join(nativeDir, "build");
const nodeIncludeDir =
  process.env.NODE_INCLUDE_DIR ?? resolve(process.execPath, "../../include/node");

if (!existsSync(join(nodeIncludeDir, "node_api.h"))) {
  throw new Error(
    `node_api.h not found in "${nodeIncludeDir}". Set NODE_INCLUDE_DIR to the Node.js headers directory.`,
  );
}

const cmakeArgs = [
  "-S",
  nativeDir,
  "-B",
  buildDir,
  "-G",
  "Ninja",
  `-DNODE_INCLUDE_DIR=${nodeIncludeDir}`,
  "-DCMAKE_BUILD_TYPE=Release",
];

if (process.platform === "win32" && process.env.NODE_LIB_PATH) {
  cmakeArgs.push(`-DNODE_LIB_PATH=${process.env.NODE_LIB_PATH}`);
}

execFileSync("cmake", cmakeArgs, { stdio: "inherit" });
execFileSync("cmake", ["--build", buildDir], { stdio: "inherit" });

const output = join(buildDir, "icicle-desktop.node");
if (!existsSync(output)) {
  throw new Error(`Native build finished without producing "${output}".`);
}
process.stdout.write(`Built native desktop addon: ${output}\n`);
