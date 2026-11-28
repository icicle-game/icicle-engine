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
 * `"auto"` always succeeds by selecting the preferred available native backend or `"wgsl-fsr"`.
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
  availableBackends.push("wgsl-fsr", "wgsl-fsr1");
  const hardwareSummary = summarizeHardware(probe.vulkan);

  if (preference === "none" || preference === "wgsl-fsr" || preference === "wgsl-fsr1") {
    return {
      requested: preference,
      available: true,
      resolved: preference,
      availableBackends,
      ...(hardwareSummary ? { hardwareSummary } : {}),
    };
  }
  if (preference === "auto") {
    const preferred = isSoftwareAdapter
      ? undefined
      : availableBackends.find((k) => k === probe.upscalers.preferredNative);
    return {
      requested: "auto",
      available: true,
      resolved: preferred ?? "wgsl-fsr",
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

const f32Scratch = new Float32Array(1);
const u32Scratch = new Uint32Array(f32Scratch.buffer);

function f16ToF32(h: number): number {
  const s = (h & 0x8000) << 16;
  const e = (h >> 10) & 0x1f;
  const m = h & 0x03ff;
  if (e === 0) {
    if (m === 0) {
      u32Scratch[0] = s;
      return f32Scratch[0] ?? 0;
    }
    let exp = -14;
    let mant = m;
    while ((mant & 0x0400) === 0) {
      mant <<= 1;
      exp -= 1;
    }
    u32Scratch[0] = s | ((exp + 127) << 23) | ((mant & 0x03ff) << 13);
    return f32Scratch[0] ?? 0;
  }
  if (e === 31) {
    u32Scratch[0] = s | 0x7f800000 | (m << 13);
    return f32Scratch[0] ?? 0;
  }
  u32Scratch[0] = s | ((e + 112) << 23) | (m << 13);
  return f32Scratch[0] ?? 0;
}

function f32ToF16(val: number): number {
  if (!Number.isFinite(val)) return val > 0 ? 0x7c00 : val < 0 ? 0xfc00 : 0x7e00;
  const clamped = Math.max(-65504, Math.min(65504, val));
  f32Scratch[0] = clamped;
  const x = u32Scratch[0] ?? 0;
  const sign = (x >> 16) & 0x8000;
  const exp = ((x >> 23) & 0xff) - 112;
  const mant = x & 0x007fffff;
  if (exp <= 0) {
    if (exp < -10) return sign;
    const m = (mant | 0x00800000) >> (1 - exp + 13);
    return sign | m;
  }
  if (exp >= 31) return sign | 0x7bff;
  return sign | (exp << 10) | (mant >> 13);
}

interface WarmupBlitPipe {
  readonly pipeline: GPUComputePipeline;
  readonly sampler: GPUSampler;
}

const warmupBlitCache = new WeakMap<GPUDevice, WarmupBlitPipe>();

const warmupBlitWgsl = /* wgsl */ `
@group(0) @binding(0) var src_tex: texture_2d<f32>;
@group(0) @binding(1) var src_samp: sampler;
@group(0) @binding(2) var dst_tex: texture_storage_2d<rgba16float, write>;

@compute @workgroup_size(8, 8, 1)
fn main(@builtin(global_invocation_id) gid: vec3<u32>) {
  let dims = textureDimensions(dst_tex);
  if (gid.x >= dims.x || gid.y >= dims.y) { return; }
  let uv = (vec2<f32>(gid.xy) + vec2<f32>(0.5, 0.5)) / vec2<f32>(dims);
  let c = textureSampleLevel(src_tex, src_samp, uv, 0.0);
  textureStore(dst_tex, vec2<i32>(gid.xy), c);
}
`;

function dispatchWarmupBlit(device: GPUDevice, src: GPUTexture, dst: GPUTexture): void {
  let cached = warmupBlitCache.get(device);
  if (!cached) {
    const module = device.createShaderModule({
      label: "native-upscaler-warmup",
      code: warmupBlitWgsl,
    });
    cached = {
      pipeline: device.createComputePipeline({
        label: "native-upscaler-warmup",
        layout: "auto",
        compute: { module, entryPoint: "main" },
      }),
      sampler: device.createSampler({ magFilter: "linear", minFilter: "linear" }),
    };
    warmupBlitCache.set(device, cached);
  }
  const bg = device.createBindGroup({
    layout: cached.pipeline.getBindGroupLayout(0),
    entries: [
      { binding: 0, resource: src.createView() },
      { binding: 1, resource: cached.sampler },
      { binding: 2, resource: dst.createView() },
    ],
  });
  const enc = device.createCommandEncoder({ label: "native-upscaler-warmup" });
  const pass = enc.beginComputePass();
  pass.setPipeline(cached.pipeline);
  pass.setBindGroup(0, bg);
  pass.dispatchWorkgroups(Math.ceil(dst.width / 8), Math.ceil(dst.height / 8), 1);
  pass.end();
  device.queue.submit([enc.finish()]);
}

function align256(n: number): number {
  return (n + 255) & ~255;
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
    createContext(device: GPUDevice, config: NativeUpscalerConfig): NativeUpscalerContext {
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
      const hasRealGpu =
        typeof device?.createBuffer === "function" &&
        typeof device?.createCommandEncoder === "function" &&
        typeof device?.queue?.writeTexture === "function";

      interface ReadbackSlot {
        buffer: GPUBuffer;
        byteSize: number;
        busy: boolean;
      }
      const slots: ReadbackSlot[] = [];
      let latestColorF32 = new Float32Array(0);
      let latestRw = 0;
      let latestRh = 0;
      let latestJitterX = 0;
      let latestJitterY = 0;
      let hasLatestColor = false;
      let outputF32 = new Float32Array(0);
      let outputF16 = new Uint16Array(0);
      let destroyed = false;

      const scheduleColorReadback = (
        colorTex: GPUTexture,
        rw: number,
        rh: number,
        jitterX: number,
        jitterY: number,
      ): void => {
        if (colorTex.format !== "rgba16float") return;
        const bytesPerRow = align256(rw * 8);
        const neededBytes = bytesPerRow * rh;
        let slot = slots.find((s) => !s.busy);
        if (!slot && slots.length < 2) {
          slot = {
            buffer: device.createBuffer({
              label: "native-upscaler-readback",
              size: neededBytes,
              usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
            }),
            byteSize: neededBytes,
            busy: false,
          };
          slots.push(slot);
        }
        if (!slot) return;
        if (slot.byteSize < neededBytes) {
          slot.buffer.destroy();
          slot.buffer = device.createBuffer({
            label: "native-upscaler-readback",
            size: neededBytes,
            usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
          });
          slot.byteSize = neededBytes;
        }
        const enc = device.createCommandEncoder({ label: "native-upscaler-copy" });
        enc.copyTextureToBuffer(
          { texture: colorTex },
          { buffer: slot.buffer, bytesPerRow, rowsPerImage: rh },
          { width: rw, height: rh },
        );
        device.queue.submit([enc.finish()]);
        slot.busy = true;
        const activeSlot = slot;
        const rowStrideU16 = bytesPerRow >>> 1;
        void activeSlot.buffer
          .mapAsync(GPUMapMode.READ, 0, neededBytes)
          .then(() => {
            try {
              if (destroyed) return;
              const mapped = new Uint16Array(activeSlot.buffer.getMappedRange(0, neededBytes));
              const totalFloats = rw * rh * 4;
              if (latestColorF32.length !== totalFloats) {
                latestColorF32 = new Float32Array(totalFloats);
              }
              for (let y = 0; y < rh; y++) {
                const srcRow = y * rowStrideU16;
                const dstRow = y * rw * 4;
                const rowCount = rw * 4;
                for (let i = 0; i < rowCount; i++) {
                  latestColorF32[dstRow + i] = f16ToF32(mapped[srcRow + i] ?? 0);
                }
              }
              latestRw = rw;
              latestRh = rh;
              latestJitterX = jitterX;
              latestJitterY = jitterY;
              hasLatestColor = true;
            } finally {
              try {
                activeSlot.buffer.unmap();
              } catch {
                // Buffer may already have been destroyed on context disposal.
              }
              activeSlot.busy = false;
            }
          })
          .catch(() => {
            activeSlot.busy = false;
          });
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

          if (
            !hasRealGpu ||
            typeof inputs.color?.createView !== "function" ||
            typeof inputs.output?.createView !== "function"
          ) {
            // Forward canonical jitter and MV scale verbatim; each C++ backend applies its own convention once.
            const res = addon.evaluateUpscaler(contextId, baseParams);
            return res.ok && res.executed;
          }

          if (inputs.color.format !== "rgba16float" || inputs.output.format !== "rgba16float") {
            return false;
          }

          scheduleColorReadback(inputs.color, rw, rh, inputs.jitterPx[0], inputs.jitterPx[1]);

          if (!hasLatestColor || latestRw !== rw || latestRh !== rh) {
            dispatchWarmupBlit(device, inputs.color, inputs.output);
            return true;
          }

          const outFloats = dw * dh * 4;
          if (outputF32.length !== outFloats) {
            outputF32 = new Float32Array(outFloats);
            outputF16 = new Uint16Array(outFloats);
          }
          const res = addon.evaluateUpscaler(contextId, {
            ...baseParams,
            jitterX: latestJitterX,
            jitterY: latestJitterY,
            colorData: latestColorF32,
            outputData: outputF32,
          });
          if (!res.ok || !res.executed) return false;

          for (let i = 0; i < outFloats; i++) {
            outputF16[i] = f32ToF16(outputF32[i] ?? 0);
          }
          device.queue.writeTexture(
            { texture: inputs.output },
            outputF16,
            { bytesPerRow: dw * 8, rowsPerImage: dh },
            { width: dw, height: dh },
          );
          return true;
        },
        destroy() {
          if (destroyed) return;
          destroyed = true;
          for (const slot of slots) {
            slot.buffer.destroy();
          }
          slots.length = 0;
          addon.destroyUpscalerContext(contextId);
        },
      };
    },
  };
}
