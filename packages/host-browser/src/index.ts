export { fetchAssetSource } from "./fetch-asset-source.ts";
export {
  type ConnectOptions,
  connect,
  type MountedApp,
  type MountOptions,
  mount,
  writeProjectFile,
} from "./page-bridge.ts";

// The real-time Driver in each App Worker adds these.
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
