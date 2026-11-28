import type { Optional } from "@icicle-engine/core";
import type { Access, GpuSession, GraphTexture, ViewFeature } from "@icicle-engine/gpu";
import type { CameraView, NativeUpscaler, NativeUpscalerContext } from "../extract/camera.ts";
import { createWgslFsr } from "./wgsl-fsr.ts";
import { createWgslFsr1, createWgslRcas } from "./wgsl-fsr1.ts";

/** Options for constructing the `icicle.upscale` Render Feature directly. */
export interface UpscaleFeatureOptions {
  readonly session: GpuSession;
  readonly views: { readonly views: readonly CameraView[] };
  readonly upscaler?: Optional<NativeUpscaler>;
  readonly deltaTimeMs?: Optional<() => number>;
}

/** Recovers `(near, far, fovY)` from a right-handed Reversed-Z column-major perspective matrix. */
export function cameraParamsFromProjection(projection: readonly number[]): {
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

/**
 * Creates the `icicle.upscale` Render Feature, anchored after 3D shading, motion vectors and
 * particles, and before `icicle.tonemap`.
 *
 * - Zero overhead when upscaling is disabled on a View (adds no passes and publishes nothing).
 * - Uses `Host.upscaler` via `graph.externalPass` when supported and selected.
 * - Falls back seamlessly to `wgsl-fsr` (or runs `wgsl-fsr1` when requested) on pure WebGPU Hosts.
 */
export function createUpscaleFeature(options: UpscaleFeatureOptions): ViewFeature {
  const { session, views, upscaler } = options;
  const { device } = session;
  const adapterInfo = (device as GPUDevice & { readonly adapterInfo?: GPUAdapterInfo }).adapterInfo;
  const rcas = createWgslRcas(session);
  const fsr1 = createWgslFsr1(session, rcas);
  const fsr = createWgslFsr(session, rcas);
  const nativeContexts = new Map<
    string,
    { readonly key: string; readonly context: NativeUpscalerContext }
  >();
  const failedNativeKeys = new Map<string, string>();

  const destroyNativeFor = (viewId: string): void => {
    const entry = nativeContexts.get(viewId);
    if (entry) {
      entry.context.destroy();
      nativeContexts.delete(viewId);
    }
  };

  const pruneInactiveContexts = (): void => {
    if (nativeContexts.size === 0 && failedNativeKeys.size === 0) return;
    const activeIds = new Set(views.views.map((v) => v.id));
    for (const [id, entry] of nativeContexts) {
      if (!activeIds.has(id)) {
        entry.context.destroy();
        nativeContexts.delete(id);
      }
    }
    for (const id of failedNativeKeys.keys()) {
      if (!activeIds.has(id)) failedNativeKeys.delete(id);
    }
  };

  return {
    id: "icicle.upscale",
    after: [
      "icicle.opaque",
      "icicle.outline",
      "icicle.visResolve",
      "icicle.visOutline",
      "icicle.motion_vectors",
      "icicle.particles.render",
    ],
    before: ["icicle.tonemap"],
    publishes: ["icicle.upscaledColor"],
    setup(graph, context) {
      pruneInactiveContexts();
      const view = views.views.find((v) => v.id === context.id);
      const cfg = view?.upscaling;
      if (!view || !cfg || cfg.backend === "none") {
        destroyNativeFor(context.id);
        failedNativeKeys.delete(context.id);
        return;
      }

      let sceneColor: GraphTexture;
      try {
        sceneColor = graph.published("icicle.sceneColor") as GraphTexture;
      } catch {
        return;
      }

      const displaySize: readonly [number, number] = [view.viewport[2], view.viewport[3]];
      const renderSize: readonly [number, number] = view.renderSize ?? displaySize;

      const nativeKey = upscaler
        ? `${session.generation}:${upscaler.kind}:${renderSize[0]}x${renderSize[1]}:${displaySize[0]}x${displaySize[1]}:${cfg.quality}`
        : "";
      const useNative = Boolean(
        upscaler &&
          upscaler.kind === cfg.backend &&
          upscaler.isSupported(adapterInfo) &&
          failedNativeKeys.get(view.id) !== nativeKey,
      );
      if (useNative && upscaler) {
        let sceneDepth: GraphTexture;
        let motionVectors: GraphTexture;
        let reactiveMask: Optional<GraphTexture>;
        try {
          sceneDepth = graph.published("icicle.sceneDepth") as GraphTexture;
          motionVectors = graph.published("icicle.motionVectors") as GraphTexture;
        } catch {
          return;
        }
        try {
          reactiveMask = graph.published("icicle.reactiveMask") as GraphTexture;
        } catch {
          reactiveMask = undefined;
        }

        let entry = nativeContexts.get(view.id);
        let contextReset = false;
        let createdOk = true;
        if (entry?.key !== nativeKey) {
          entry?.context.destroy();
          nativeContexts.delete(view.id);
          try {
            entry = {
              key: nativeKey,
              context: upscaler.createContext(device, {
                renderSize,
                displaySize,
                colorFormat: "rgba16float",
                depthFormat: "depth32float",
                motionFormat: "rg16float",
                quality: cfg.quality,
                hdr: true,
                depthInverted: true,
              }),
            };
            nativeContexts.set(view.id, entry);
            contextReset = true;
          } catch {
            failedNativeKeys.set(view.id, nativeKey);
            createdOk = false;
          }
        }

        if (createdOk && entry) {
          const output = graph.createTexture("icicle.upscaledColor", {
            format: "rgba16float",
            size: [displaySize[0], displaySize[1]],
          });
          const reads: Access[] = [
            [sceneColor, "sampled"],
            [sceneColor, "copy-src"],
            [sceneDepth, "sampled"],
            [motionVectors, "sampled"],
            ...(reactiveMask ? ([[reactiveMask, "sampled"]] as Access[]) : []),
          ];
          const { near, far, fovY } = cameraParamsFromProjection(view.projection);
          const activeCtx = entry.context;
          const deltaTimeMs = options.deltaTimeMs?.() ?? 1000 / 60;
          const resetHistory = Boolean(view.resetHistory) || contextReset;
          const viewId = view.id;

          graph.externalPass(
            "upscale.native",
            {
              reads,
              writes: [
                [output, "storage"],
                [output, "copy-dst"],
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
                failedNativeKeys.set(viewId, nativeKey);
                if (nativeContexts.get(viewId)?.context === activeCtx) {
                  destroyNativeFor(viewId);
                }
                fsr.warmUp();
                fsr1.dispatchFallback(
                  r.device,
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
      } else {
        destroyNativeFor(view.id);
      }

      if (cfg.backend === "wgsl-fsr1") {
        const out = fsr1.encode(graph, sceneColor, renderSize, displaySize, cfg.sharpness);
        graph.publish("icicle.upscaledColor", out);
        return;
      }

      let sceneDepth: GraphTexture;
      let motionVectors: GraphTexture;
      let reactiveMask: GraphTexture;
      try {
        sceneDepth = graph.published("icicle.sceneDepth") as GraphTexture;
        motionVectors = graph.published("icicle.motionVectors") as GraphTexture;
        reactiveMask = graph.published("icicle.reactiveMask") as GraphTexture;
      } catch {
        // Fallback to spatial FSR 1 if temporal inputs were not published by a custom path.
        const out = fsr1.encode(graph, sceneColor, renderSize, displaySize, cfg.sharpness);
        graph.publish("icicle.upscaledColor", out);
        return;
      }

      const out = fsr.encode(graph, {
        viewId: view.id,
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
