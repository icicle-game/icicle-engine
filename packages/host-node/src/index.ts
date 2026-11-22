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
  exitCodeOf,
  loadGame,
  type RunError,
  type RunOptions,
  type RunResult,
  runHeadless,
  toRunError,
} from "./headless.ts";
export { createNodeGpu, type NodeGpuOptions } from "./node-gpu.ts";
export { type NodeHostOptions, nodeHost } from "./node-host.ts";
export { decodePng, encodePng, type RgbaImage } from "./png.ts";
export { type ServeOptions, type Serving, serve } from "./serve.ts";

// The Driver of each served App adds these.
declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "app.pause": { params: Record<never, never>; result: { frame: number } };
    "app.resume": { params: Record<never, never>; result: { frame: number } };
    "app.step": {
      /** `frames` is 1 and `dt` 1/60 by default. */
      params: { frames?: number | undefined; dt?: number | undefined; hash?: boolean | undefined };
      /** `time` is the seconds elapsed over every Step; `worldHash` is there only with `hash`. */
      result: { frame: number; time: number; worldHash?: string };
    };
  }
}
