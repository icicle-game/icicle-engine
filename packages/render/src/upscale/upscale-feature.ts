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
      const view = views.views.find((v) => v.id === context.id);
      const cfg = view?.upscaling;
      if (!view || !cfg || cfg.backend === "none") return;

      let sceneColor: GraphTexture;
      try {
        sceneColor = graph.published("icicle.sceneColor") as GraphTexture;
      } catch {
        return;
      }

      const displaySize: readonly [number, number] = [view.viewport[2], view.viewport[3]];
      const renderSize: readonly [number, number] = view.renderSize ?? displaySize;

      const useNative = Boolean(
        upscaler && upscaler.kind === cfg.backend && upscaler.isSupported(adapterInfo),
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

        const key = `${session.generation}:${upscaler.kind}:${renderSize[0]}x${renderSize[1]}:${displaySize[0]}x${displaySize[1]}:${cfg.quality}`;
        let entry = nativeContexts.get(view.id);
        let contextReset = false;
        if (entry?.key !== key) {
          entry?.context.destroy();
          entry = {
            key,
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
        }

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
        const mvScale: readonly [number, number] =
          upscaler.kind === "dlss"
            ? [1 / Math.max(1, renderSize[0]), 1 / Math.max(1, renderSize[1])]
            : [1, 1];
        const activeCtx = entry.context;
        const deltaTimeMs = options.deltaTimeMs?.() ?? 1000 / 60;
        const resetHistory = Boolean(view.resetHistory) || contextReset;

        graph.externalPass("upscale.native", { reads, writes: [[output, "storage"]] }, (r) => {
          activeCtx.evaluate({
            color: r.texture(sceneColor),
            depth: r.texture(sceneDepth),
            motionVectors: r.texture(motionVectors),
            ...(reactiveMask ? { reactiveMask: r.texture(reactiveMask) } : {}),
            output: r.texture(output),
            renderSize,
            displaySize,
            jitterPx: view.jitterPx ?? [0, 0],
            motionVectorScale: mvScale,
            deltaTimeMs,
            preExposure: 1,
            exposureScale: 1,
            resetHistory,
            cameraNear: near,
            cameraFar: far,
            cameraFovY: fovY,
            sharpness: cfg.sharpness,
          });
        });
        graph.publish("icicle.upscaledColor", output);
        return;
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
