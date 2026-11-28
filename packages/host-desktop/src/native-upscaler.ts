import {
  type NativeUpscaler,
  type NativeUpscalerConfig,
  type NativeUpscalerContext,
  type Optional,
  queryDefaultUpscaleResolution,
  type UpscalerCapabilities,
  type UpscalerKind,
} from "@icicle-engine/core";
import {
  type DesktopNativeAddon,
  loadDesktopNativeAddon,
  type NativeUpscalerProbeEntry,
  type UpscalerProbeReport,
  type VulkanProbeResult,
} from "./native-addon.ts";

export interface DesktopUpscalerProbeSummary {
  readonly vulkan: VulkanProbeResult;
  readonly upscalers: UpscalerProbeReport;
}

export interface DesktopNativeUpscalerOptions {
  /** Preferred backend; `auto` picks the highest-priority available native backend. */
  readonly preference?: Optional<"auto" | UpscalerKind>;
  /** Optional preloaded native addon instance (primarily for testing). */
  readonly addon?: Optional<DesktopNativeAddon>;
}

const autoPriority: readonly UpscalerKind[] = [
  "dlss",
  "xess",
  "fsr4",
  "fsr3",
  "directsr",
  "metalfx",
];

const fallbackCapabilities: UpscalerCapabilities = {
  kind: "none",
  displayName: "Unavailable Native Upscaler",
  temporal: true,
  supportsDynamicResolution: true,
  supportsReactiveMask: true,
  supportsExposureTexture: true,
  supportsAutoExposure: true,
  supportsSharpness: false,
  preservesAlpha: false,
  requiresCameraParams: false,
};

function capabilitiesFromEntry(entry: NativeUpscalerProbeEntry): UpscalerCapabilities {
  return {
    kind: entry.kind,
    displayName: entry.displayName,
    temporal: entry.temporal,
    supportsDynamicResolution: entry.supportsDynamicResolution,
    supportsReactiveMask: entry.supportsReactiveMask,
    supportsExposureTexture: entry.supportsExposureTexture,
    supportsAutoExposure: entry.supportsAutoExposure,
    supportsSharpness: entry.supportsSharpness,
    preservesAlpha: entry.preservesAlpha,
    requiresCameraParams: entry.requiresCameraParams,
  };
}

function adapterMatchesVendor(kind: UpscalerKind, info: Optional<GPUAdapterInfo>): boolean {
  if (!info) return true;
  if (info.isFallbackAdapter) return false;
  const vendor = (info.vendor ?? "").toLowerCase();
  if (kind === "dlss") return vendor.includes("nvidia");
  if (kind === "fsr4") return vendor.includes("amd") || vendor.includes("ati");
  if (kind === "directsr") return process.platform === "win32";
  if (kind === "metalfx") return process.platform === "darwin";
  return true;
}

/** Probes Vulkan hardware capabilities and all registered native upscaler backends. */
export function probeDesktopUpscalers(addon?: DesktopNativeAddon): DesktopUpscalerProbeSummary {
  const native = addon ?? loadDesktopNativeAddon();
  return {
    vulkan: native.probeVulkan(),
    upscalers: native.probeUpscalers(),
  };
}

/**
 * Creates a `NativeUpscaler` backed by the desktop native addon.
 * When no matching vendor SDK is available on this machine, `isSupported()` returns `false`
 * so the renderer automatically falls back to built-in WGSL FSR.
 */
export function createDesktopNativeUpscaler(
  options: DesktopNativeUpscalerOptions = {},
): NativeUpscaler {
  const preference = options.preference ?? "auto";
  const addon = options.addon ?? loadDesktopNativeAddon();
  const report = addon.probeUpscalers();
  const byKind = new Map(report.backends.map((b) => [b.kind, b]));

  let selected: Optional<NativeUpscalerProbeEntry>;
  if (preference === "auto") {
    selected =
      autoPriority.map((k) => byKind.get(k)).find((entry) => entry?.available === true) ??
      autoPriority.map((k) => byKind.get(k)).find((entry) => entry !== undefined);
  } else {
    selected = byKind.get(preference);
  }

  const kind: UpscalerKind = selected?.kind ?? "none";
  const capabilities: UpscalerCapabilities = selected
    ? capabilitiesFromEntry(selected)
    : fallbackCapabilities;

  return {
    kind,
    capabilities,
    isSupported(adapterInfo?: GPUAdapterInfo): boolean {
      if (!selected?.available) return false;
      if (preference === "none" || preference === "wgsl-fsr" || preference === "wgsl-fsr1") {
        return false;
      }
      return adapterMatchesVendor(selected.kind, adapterInfo);
    },
    queryOptimalResolution(query) {
      return queryDefaultUpscaleResolution(query, kind);
    },
    createContext(_device: GPUDevice, config: NativeUpscalerConfig): NativeUpscalerContext {
      const contextId = addon.createUpscalerContext({
        kind,
        renderWidth: config.renderSize[0],
        renderHeight: config.renderSize[1],
        displayWidth: config.displaySize[0],
        displayHeight: config.displaySize[1],
        quality: config.quality,
        hdr: config.hdr,
        depthInverted: config.depthInverted,
      });
      let destroyed = false;
      return {
        evaluate(inputs) {
          if (destroyed) return false;
          const [rw, rh] = inputs.renderSize;
          const [dw, dh] = inputs.displaySize;
          // Forward canonical jitter and MV scale verbatim; each C++ backend applies its own convention once.
          const res = addon.evaluateUpscaler(contextId, {
            renderWidth: rw,
            renderHeight: rh,
            displayWidth: dw,
            displayHeight: dh,
            jitterX: inputs.jitterPx[0],
            jitterY: inputs.jitterPx[1],
            motionScaleX: inputs.motionVectorScale[0],
            motionScaleY: inputs.motionVectorScale[1],
            deltaTimeMs: inputs.deltaTimeMs,
            preExposure: inputs.preExposure,
            exposureScale: inputs.exposureScale,
            resetHistory: inputs.resetHistory,
            cameraNear: inputs.cameraNear,
            cameraFar: inputs.cameraFar,
            cameraFovY: inputs.cameraFovY,
            sharpness: inputs.sharpness ?? 0,
          });
          return res.ok && res.executed;
        },
        destroy() {
          if (destroyed) return;
          destroyed = true;
          addon.destroyUpscalerContext(contextId);
        },
      };
    },
  };
}
