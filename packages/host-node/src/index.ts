// Run Script files are read where the Host reads files; the MCP server reaches core only through the protocol.
export { readRunScript } from "@icicle-engine/core";
export {
  type NativeArtifactFile,
  type WebGpuNativeArtifacts,
  webGpuNativeArtifacts,
} from "@icicle-engine/webgpu-node";
export {
  type AppFlagValues,
  appFlags,
  type BooleanFlag,
  defined,
  type Flag,
  flagsUsage,
  formatCliError,
  httpFlags,
  httpPort,
  type ListFlag,
  numberIn,
  oneOf,
  parseAppInputs,
  parseHttpFlags,
  type StringFlag,
  seconds,
  startFlags,
  usageError,
  wholeNumber,
  withHttpDefault,
} from "./app-flags.ts";
export {
  type AppConnectOptions,
  type AppHost,
  type AppHostOptions,
  type CreateAppOptions,
  createAppHost,
  createSharedGpuDevice,
  createWindowTextures,
  type HostWindowTextures,
  type LentHostFields,
} from "./app-host.ts";
export { type BakeResult, bake } from "./bake.ts";
export { type ConnectHttpOptions, connectHttp } from "./endpoint.ts";
export {
  type BundledEngineExport,
  bundledEngineExports,
  engineTsconfig,
} from "./engine-resolve.ts";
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
  openBundledProject,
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
export {
  createNodeGpu,
  type NativeCanvasContext,
  type NativeGpu,
  type NativeGpuCommandEncoder,
  type NativeGpuDevice,
  type NativeGpuTexture,
  type NativeGpuTextureView,
  type NativeVulkanHandles,
  type NodeGpuOptions,
} from "./node-gpu.ts";
export { type NodeHostOptions, nodeHost } from "./node-host.ts";
export { decodePng, encodePng, type RgbaImage } from "./png.ts";
export {
  assignProjectIds,
  checkProjectIds,
  listAssetIds,
  type ProjectIdsResult,
} from "./project-ids.ts";
export {
  containsPath,
  type PublishStage,
  type PublishStageOptions,
  withPublishTarget,
} from "./publish-stage.ts";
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
  untilSignal,
} from "./serve.ts";
export {
  createNodeStorage,
  defaultStorageDir,
  type NodeStorageOptions,
} from "./storage.ts";
export { type Launch, type SystemFiles, systemFiles } from "./system-files.ts";
