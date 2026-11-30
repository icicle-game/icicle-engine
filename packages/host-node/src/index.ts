// Run Script files are read where the Host reads files; the MCP server reaches core only through the protocol.
export { readRunScript } from "@icicle-engine/core";
export {
  type AppFlagValues,
  appFlags,
  type BooleanFlag,
  type Flag,
  flagsUsage,
  httpPort,
  type ListFlag,
  oneOf,
  parseAppInputs,
  type StringFlag,
  startFlags,
  usageError,
  wholeNumber,
} from "./app-flags.ts";
export {
  type AppConnectOptions,
  type AppHost,
  type AppHostOptions,
  type AppRole,
  type CreateAppOptions,
  createAppHost,
  createSharedGpuDevice,
  createWindowTextures,
  type HostWindowTextures,
  type LentHostFields,
} from "./app-host.ts";
export { type BakeResult, bake } from "./bake.ts";
export { type ConnectHttpOptions, connectHttp } from "./endpoint.ts";
export { engineTsconfig } from "./engine-resolve.ts";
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
  type LaunchInputs,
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
  type HttpServeOptions,
  type HttpServing,
  type InProcessServing,
  type ServeInProcessOptions,
  type ServeOptions,
  type Serving,
  serve,
  serveHttp,
  serveInProcess,
} from "./serve.ts";
export { type Launch, type SystemFiles, spawnLaunch, systemFiles } from "./system-files.ts";
