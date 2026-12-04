import {
  type NativeUpscaler,
  type NativeUpscalerConfig,
  type NativeUpscalerContext,
  type Optional,
  queryDefaultUpscaleResolution,
  type UpscalerCapabilities,
  type UpscalerKind,
} from "@icicle-engine/core";
import type {
  NativeGpuCommandEncoder,
  NativeGpuDevice,
  NativeGpuTexture,
  NativeGpuTextureView,
} from "@icicle-engine/host-node";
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

/** Diagnostic summary for a requested upscaler backend against the live desktop probe. */
export interface DesktopUpscalerDiagnostic {
  readonly requested: "auto" | UpscalerKind;
  readonly available: boolean;
  readonly resolved?: Optional<UpscalerKind>;
  readonly availableBackends: readonly UpscalerKind[];
  readonly reason?: Optional<string>;
  readonly libraryName?: Optional<string>;
  readonly hardwareSummary?: Optional<string>;
}

export interface DesktopNativeUpscalerOptions {
  /** Preferred backend; `auto` picks the highest-priority available native backend. */
  readonly preference?: Optional<"auto" | UpscalerKind>;
  /** Optional preloaded native addon instance (primarily for testing). */
  readonly addon?: Optional<DesktopNativeAddon>;
}

const BUILTIN_VULKAN_COMPUTE_LIB = "builtin-vulkan-compute";

function isWgslOrNone(
  preference: "auto" | UpscalerKind,
): preference is "none" | "tsr" | "wgsl-fsr" | "wgsl-fsr1" {
  return (
    preference === "none" ||
    preference === "tsr" ||
    preference === "wgsl-fsr" ||
    preference === "wgsl-fsr1"
  );
}

/** True when a native entry is backed by an external vendor SDK rather than the built-in Vulkan compute fallback. */
function isExternalVendorSdk(entry: Optional<NativeUpscalerProbeEntry>): boolean {
  return Boolean(
    entry?.available && entry.hardwareMatch && entry.libraryName !== BUILTIN_VULKAN_COMPUTE_LIB,
  );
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

function summarizeHardware(vulkan: VulkanProbeResult): Optional<string> {
  const primary =
    vulkan.devices.find((d) => d.deviceType === "discrete") ??
    vulkan.devices.find((d) => d.deviceType === "integrated") ??
    vulkan.devices[0];
  if (!primary) return undefined;
  const caps: string[] = [];
  if (primary.cooperativeMatrix) {
    caps.push(`CooperativeMatrix(${primary.cooperativeMatrixConfigs.length})`);
  }
  if (primary.dp4a) caps.push("DP4a");
  return caps.length > 0 ? `${primary.deviceName} [${caps.join(", ")}]` : primary.deviceName;
}

/**
 * Evaluates whether `preference` can run on the current desktop host without silent fallback.
 * `"auto"` always succeeds by selecting an available external vendor SDK or defaulting to `"tsr"`.
 * Explicit native backends (`xess`, `dlss`, `fsr4`, `fsr3`, `directsr`, `metalfx`) fail with
 * hardware and library diagnostics when unavailable so callers can report the error and re-select.
 */
export function diagnoseDesktopUpscaler(
  preference: "auto" | UpscalerKind,
  probe: DesktopUpscalerProbeSummary,
  options?: { readonly adapter?: Optional<"hardware" | "software"> },
): DesktopUpscalerDiagnostic {
  const isSoftwareAdapter = options?.adapter === "software";
  const availableBackends: UpscalerKind[] = [];
  if (!isSoftwareAdapter) {
    for (const backend of probe.upscalers.backends) {
      if (backend.available && backend.hardwareMatch) availableBackends.push(backend.kind);
    }
  }
  availableBackends.push("tsr", "wgsl-fsr", "wgsl-fsr1");
  const hardwareSummary = summarizeHardware(probe.vulkan);

  if (isWgslOrNone(preference)) {
    return {
      requested: preference,
      available: true,
      resolved: preference,
      availableBackends,
      ...(hardwareSummary ? { hardwareSummary } : {}),
    };
  }
  if (preference === "auto") {
    const byKind = new Map(probe.upscalers.backends.map((b) => [b.kind, b]));
    const preferredEntry = isSoftwareAdapter
      ? undefined
      : ((probe.upscalers.preferredNative
          ? (() => {
              const candidate = byKind.get(probe.upscalers.preferredNative);
              return isExternalVendorSdk(candidate) ? candidate : undefined;
            })()
          : undefined) ?? autoPriority.map((k) => byKind.get(k)).find(isExternalVendorSdk));
    return {
      requested: "auto",
      available: true,
      resolved: preferredEntry?.kind ?? "tsr",
      availableBackends,
      ...(hardwareSummary ? { hardwareSummary } : {}),
    };
  }

  const entry = probe.upscalers.backends.find((b) => b.kind === preference);
  if (isSoftwareAdapter) {
    return {
      requested: preference,
      available: false,
      availableBackends,
      reason: `Upscaler "${preference}" requires a hardware GPU adapter and cannot run with --adapter software. Available backends: ${availableBackends.join(", ")}. Please choose another upscaler.`,
      ...(entry?.libraryName ? { libraryName: entry.libraryName } : {}),
      ...(hardwareSummary ? { hardwareSummary } : {}),
    };
  }
  if (entry?.available && entry.hardwareMatch) {
    return {
      requested: preference,
      available: true,
      resolved: entry.kind,
      availableBackends,
      ...(entry.libraryName ? { libraryName: entry.libraryName } : {}),
      ...(hardwareSummary ? { hardwareSummary } : {}),
    };
  }

  const baseReason =
    entry?.available && !entry.hardwareMatch
      ? `GPU hardware does not match "${preference}" requirements`
      : entry?.reason ||
        `Backend "${preference}" is not supported on platform "${probe.upscalers.platform}".`;
  const libDetail = entry?.libraryName ? ` (expected library: ${entry.libraryName})` : "";
  const hwDetail = hardwareSummary ? ` on ${hardwareSummary}` : "";
  return {
    requested: preference,
    available: false,
    availableBackends,
    reason: `Upscaler "${preference}" is unavailable${hwDetail}: ${baseReason}${libDetail}. Available backends: ${availableBackends.join(", ")}. Please choose another upscaler.`,
    ...(entry?.libraryName ? { libraryName: entry.libraryName } : {}),
    ...(hardwareSummary ? { hardwareSummary } : {}),
  };
}

interface CachedTextureView {
  readonly view: NativeGpuTextureView;
  readonly image: string;
  readonly viewHandle: string;
}

const kInFlightRingSize = 3;

/**
 * Creates a `NativeUpscaler` backed by the desktop native addon.
 * Uses zero-copy shared Vulkan handles from `@icicle-engine/webgpu-node` so native upscalers
 * execute directly on the WebGPU device's `VkQueue` without CPU readback or texture re-upload.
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
    selected = autoPriority.map((k) => byKind.get(k)).find(isExternalVendorSdk);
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
      if (isWgslOrNone(preference)) {
        return false;
      }
      return adapterMatchesVendor(selected.kind, adapterInfo);
    },
    queryOptimalResolution(query) {
      return queryDefaultUpscaleResolution(query, kind);
    },
    createContext(device: GPUDevice, config: NativeUpscalerConfig): NativeUpscalerContext {
      const nativeDevice = device as Partial<NativeGpuDevice>;
      const vulkan =
        typeof nativeDevice?.getNativeVulkanHandles === "function"
          ? (nativeDevice.getNativeVulkanHandles() ?? undefined)
          : undefined;
      const contextId = addon.createUpscalerContext({
        kind,
        renderWidth: config.renderSize[0],
        renderHeight: config.renderSize[1],
        displayWidth: config.displaySize[0],
        displayHeight: config.displaySize[1],
        quality: config.quality,
        hdr: config.hdr,
        depthInverted: config.depthInverted,
        ...(vulkan ? { vulkan } : {}),
      });

      const cachedViews = new WeakMap<GPUTexture, CachedTextureView>();
      const initializedOutputs = new WeakSet<GPUTexture>();
      const inFlightRing: Array<readonly unknown[]> = new Array(kInFlightRingSize);
      let frameIndex = 0;
      let destroyed = false;

      const destroyContext = (): void => {
        if (destroyed) return;
        destroyed = true;
        addon.destroyUpscalerContext(contextId);
        inFlightRing.fill([]);
      };

      if (device?.lost && typeof device.lost.then === "function") {
        void device.lost.then(() => {
          destroyContext();
        });
      }

      const resolveView = (texture: Optional<GPUTexture>): Optional<CachedTextureView> => {
        if (!texture) return undefined;
        const nativeTex = texture as Partial<NativeGpuTexture>;
        if (
          typeof nativeTex.getNativeVulkanImage !== "function" ||
          typeof texture.createView !== "function"
        ) {
          return undefined;
        }
        const image = nativeTex.getNativeVulkanImage();
        if (!image) return undefined;
        const existing = cachedViews.get(texture);
        if (existing && existing.image === image && existing.viewHandle) {
          return existing;
        }
        const view = texture.createView() as NativeGpuTextureView;
        const viewHandle =
          typeof view.getNativeVulkanImageView === "function"
            ? view.getNativeVulkanImageView()
            : "";
        if (!viewHandle) return undefined;
        const entry: CachedTextureView = { view, image, viewHandle };
        cachedViews.set(texture, entry);
        return entry;
      };

      return {
        evaluate(inputs) {
          if (destroyed) return false;
          const [rw, rh] = inputs.renderSize;
          const [dw, dh] = inputs.displaySize;
          const baseParams = {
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
          };

          if (!vulkan) {
            // Forward canonical jitter and MV scale verbatim; each C++ backend applies its own convention once.
            const res = addon.evaluateUpscaler(contextId, baseParams);
            return res.ok && res.executed;
          }

          if (inputs.color.format !== "rgba16float" || inputs.output.format !== "rgba16float") {
            return false;
          }

          const color = resolveView(inputs.color);
          const output = resolveView(inputs.output);
          if (!color || !output) return false;

          const depth = resolveView(inputs.depth);
          const motion = resolveView(inputs.motionVectors);
          const reactive = resolveView(inputs.reactiveMask);

          const enc = device.createCommandEncoder({
            label: "native-upscaler-transition",
          }) as NativeGpuCommandEncoder;

          // Mark a newly allocated output texture initialized in wgpu-core so later passes
          // do not clear away the external Vulkan dispatch result.
          if (
            !initializedOutputs.has(inputs.output) &&
            (inputs.output.usage &
              (typeof GPUTextureUsage !== "undefined"
                ? GPUTextureUsage.RENDER_ATTACHMENT
                : 0x10)) !==
              0
          ) {
            enc
              .beginRenderPass({
                label: "native-upscaler-init-output",
                colorAttachments: [
                  {
                    view: output.view,
                    loadOp: "clear",
                    storeOp: "store",
                    clearValue: [0, 0, 0, 0],
                  },
                ],
              })
              .end();
            initializedOutputs.add(inputs.output);
          }

          const readTextures: GPUTexture[] = [inputs.color];
          if (depth) readTextures.push(inputs.depth);
          if (motion) readTextures.push(inputs.motionVectors);
          if (reactive && inputs.reactiveMask) readTextures.push(inputs.reactiveMask);
          if (typeof enc.transitionTextures === "function") {
            enc.transitionTextures(readTextures, [inputs.output]);
          }
          device.queue.submit([enc.finish()]);

          // Retain texture and view wrappers while this frame's Vulkan command buffer is in flight.
          inFlightRing[frameIndex % kInFlightRingSize] = [
            inputs.color,
            color.view,
            inputs.depth,
            depth?.view,
            inputs.motionVectors,
            motion?.view,
            inputs.reactiveMask,
            reactive?.view,
            inputs.output,
            output.view,
          ];
          frameIndex += 1;

          const res = addon.evaluateUpscaler(contextId, {
            ...baseParams,
            vulkan: {
              colorImage: color.image,
              colorView: color.viewHandle,
              ...(depth ? { depthImage: depth.image, depthView: depth.viewHandle } : {}),
              ...(motion ? { motionImage: motion.image, motionView: motion.viewHandle } : {}),
              ...(reactive
                ? { reactiveImage: reactive.image, reactiveView: reactive.viewHandle }
                : {}),
              outputImage: output.image,
              outputView: output.viewHandle,
            },
          });
          return res.ok && res.executed;
        },
        destroy: destroyContext,
      };
    },
  };
}
