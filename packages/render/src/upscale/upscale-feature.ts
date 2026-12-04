import type { Optional } from "@icicle-engine/core";
import type { Access, GpuSession, ViewFeature } from "@icicle-engine/gpu";
import { cameraView, type NativeUpscaler, type NativeUpscalerContext } from "../extract/camera.ts";
import { createWgslFsr } from "./wgsl-fsr.ts";
import { createWgslFsr1, createWgslRcas } from "./wgsl-fsr1.ts";
import { createWgslTsr } from "./wgsl-tsr.ts";

/** Options for constructing the `icicle.upscale` Render Feature directly. */
export interface UpscaleFeatureOptions {
  readonly session: GpuSession;
  readonly upscaler?: Optional<NativeUpscaler>;
  readonly deltaTimeMs?: Optional<() => number>;
}

/** Recovers `(near, far, fovY)` from a right-handed Reversed-Z column-major perspective matrix. */
function cameraParamsFromProjection(projection: readonly number[]): {
  readonly near: number;
  readonly far: number;
  readonly fovY: number;
} {
  const m5 = projection[5] ?? 1;
  const m10 = projection[10] ?? 0;
  const m14 = projection[14] ?? 0.1;
  const fovY = m5 > 1e-6 ? 2 * Math.atan(1 / m5) : Math.PI / 4;
  const near = m14 > 0 ? m14 / Math.max(1 + m10, 1e-6) : 0.1;
  const far = m10 > 1e-7 && m14 > 0 ? m14 / m10 : 1000;
  return { near, far, fovY };
}

/** A View's native upscaler context: none when making one for `key` failed, or using it did. */
interface NativeUpscaling {
  key: string;
  context: Optional<NativeUpscalerContext>;
  destroy(): void;
}

const nativeUpscaling = (): NativeUpscaling => ({
  key: "",
  context: undefined,
  destroy() {
    this.context?.destroy();
    this.context = undefined;
  },
});

/**
 * Creates the `icicle.upscale` Render Feature, anchored after 3D shading, motion vectors and
 * particles, and before `icicle.tonemap`.
 *
 * - Zero overhead when upscaling is disabled on a View (adds no passes and publishes nothing).
 * - Uses `Host.upscaler` via `graph.externalPass` when supported and selected. A redraw runs `tsr`
 *   from no history in its place: a native context keeps its own, which every evaluation advances.
 * - Defaults to pure WGSL `tsr` (or runs `wgsl-fsr` / `wgsl-fsr1` when requested) on pure WebGPU Hosts.
 */
export function createUpscaleFeature(options: UpscaleFeatureOptions): ViewFeature {
  const { session, upscaler } = options;
  const { device } = session;
  const adapterInfo = (device as GPUDevice & { readonly adapterInfo?: GPUAdapterInfo }).adapterInfo;
  const rcas = createWgslRcas(session);
  const fsr1 = createWgslFsr1(session, rcas);
  const fsr = createWgslFsr(session, rcas);
  const tsr = createWgslTsr(session, rcas);

  return {
    id: "icicle.upscale",
    after: [
      "icicle.opaque",
      "icicle.outline",
      "icicle.visResolve",
      "icicle.visOutline",
      "icicle.transparent2d",
      "icicle.motion_vectors",
      "icicle.particles.render",
      "icicle.particles.render2d",
    ],
    before: ["icicle.tonemap"],
    publishes: ["icicle.upscaledColor"],
    setup(graph, context) {
      const view = cameraView(context);
      const cfg = view.upscaling;
      if (!cfg || cfg.backend === "none") return;

      const sceneColor = graph.tryPublished("icicle.sceneColor");
      if (!sceneColor) return;
      const sceneDepth = graph.tryPublished("icicle.sceneDepth");
      const motionVectors = graph.tryPublished("icicle.motionVectors");
      const reactiveMask = graph.tryPublished("icicle.reactiveMask");

      const displaySize: readonly [number, number] = [view.viewport[2], view.viewport[3]];
      const renderSize: readonly [number, number] = view.renderSize ?? displaySize;

      const useNative =
        graph.advances && upscaler?.kind === cfg.backend && upscaler.isSupported(adapterInfo);
      if (useNative && sceneDepth && motionVectors) {
        const nativeKey = `${renderSize[0]}x${renderSize[1]}:${displaySize[0]}x${displaySize[1]}:${cfg.quality}`;
        const native = graph.perView("icicle.upscale.native", nativeUpscaling);
        const contextReset = native.key !== nativeKey;
        if (contextReset) {
          native.destroy();
          native.key = nativeKey;
          try {
            native.context = upscaler.createContext(device, {
              renderSize,
              displaySize,
              colorFormat: "rgba16float",
              depthFormat: "depth32float",
              motionFormat: "rg16float",
              quality: cfg.quality,
              hdr: true,
              depthInverted: true,
            });
          } catch {
            // Without a context for its key, the View falls back below until the key changes.
          }
          tsr.warmUp();
        }

        const activeCtx = native.context;
        if (activeCtx) {
          const output = graph.createTexture("icicle.upscaledColor", {
            format: "rgba16float",
            size: [displaySize[0], displaySize[1]],
          });
          const reads: Access[] = [
            [sceneColor, "sampled"],
            [sceneDepth, "sampled"],
            [motionVectors, "sampled"],
            ...(reactiveMask ? ([[reactiveMask, "sampled"]] as Access[]) : []),
          ];
          const { near, far, fovY } = cameraParamsFromProjection(view.projection);
          const deltaTimeMs = options.deltaTimeMs?.() ?? 1000 / 60;
          const resetHistory = Boolean(view.resetHistory) || contextReset;

          graph.externalPass(
            "upscale.native",
            {
              reads,
              writes: [
                [output, "storage"],
                [output, "attachment"],
              ],
            },
            (r) => {
              let executed = false;
              try {
                const result = activeCtx.evaluate({
                  color: r.texture(sceneColor),
                  depth: r.texture(sceneDepth),
                  motionVectors: r.texture(motionVectors),
                  ...(reactiveMask ? { reactiveMask: r.texture(reactiveMask) } : {}),
                  output: r.texture(output),
                  renderSize,
                  displaySize,
                  jitterPx: view.jitterPx ?? [0, 0],
                  motionVectorScale: [1, 1],
                  deltaTimeMs,
                  preExposure: 1,
                  exposureScale: 1,
                  resetHistory,
                  cameraNear: near,
                  cameraFar: far,
                  cameraFovY: fovY,
                  sharpness: cfg.sharpness,
                });
                executed = result !== false;
              } catch {
                executed = false;
              }
              if (!executed) {
                native.destroy();
                tsr.warmUp();
                fsr1.dispatchFallback(
                  r.texture(sceneColor),
                  r.texture(output),
                  renderSize,
                  displaySize,
                );
              }
            },
          );
          graph.publish("icicle.upscaledColor", output);
          return;
        }
      }

      // Spatial FSR 1 also stands in when a custom path published no temporal inputs.
      if (cfg.backend === "wgsl-fsr1" || !sceneDepth || !motionVectors || !reactiveMask) {
        const out = fsr1.encode(graph, sceneColor, renderSize, displaySize, cfg.sharpness);
        graph.publish("icicle.upscaledColor", out);
        return;
      }

      const temporal = cfg.backend === "wgsl-fsr" ? fsr : tsr;
      const out = temporal.encode(graph, {
        color: sceneColor,
        depth: sceneDepth,
        motionVectors,
        reactiveMask,
        renderSize,
        displaySize,
        jitterPx: view.jitterPx ?? [0, 0],
        resetHistory: Boolean(view.resetHistory),
        sharpness: cfg.sharpness,
      });
      graph.publish("icicle.upscaledColor", out);
    },
  };
}
