// Run Script files are read where the Host reads files; the MCP server reaches core only through the protocol.
export { readRunScript } from "@icicle-engine/core";
export { type AppFlagValues, appFlags, parseAppInputs, serveAppFlags } from "./app-flags.ts";
export {
  createSharedGpuDevice,
  createWindowTextures,
  type HostWindowTextures,
} from "./app-host.ts";
export { type BakeResult, bake } from "./bake.ts";
export { type ConnectHttpOptions, connectHttp } from "./endpoint.ts";
export { fileAssetSource } from "./file-asset-source.ts";
export {
  type Comparison,
  compareImages,
  expectGolden,
  type GoldenOptions,
  type GoldenResult,
  type Tolerance,
} from "./golden.ts";
export {
  type AppInputs,
  diffRuns,
  exitCodeOf,
  loadGame,
  openProject,
  projectInputs,
  type RunDivergence,
  type RunError,
  type RunInputs,
  type RunOptions,
  type RunResult,
  runHeadless,
  toRunError,
} from "./headless.ts";
export { type Migration, migrateProject } from "./migrate.ts";
export { createNodeGpu, type NodeGpuOptions } from "./node-gpu.ts";
export { type NodeHostOptions, nodeHost } from "./node-host.ts";
export { decodePng, encodePng, type RgbaImage } from "./png.ts";
export {
  type InProcessServing,
  type ServeInProcessOptions,
  type ServeOptions,
  type Serving,
  serve,
  serveInProcess,
} from "./serve.ts";
