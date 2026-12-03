import type { Optional } from "@icicle-engine/types";

/** Canonical upscaler backend identifiers shared across WGSL and native desktop backends. */
export const UPSCALE_KINDS: readonly [
  "none",
  "wgsl-fsr1",
  "wgsl-fsr",
  "dlss",
  "fsr3",
  "fsr4",
  "xess",
  "directsr",
  "metalfx",
] = [
  "none",
  "wgsl-fsr1",
  "wgsl-fsr",
  "dlss",
  "fsr3",
  "fsr4",
  "xess",
  "directsr",
  "metalfx",
] as const;

/** Canonical upscaler backend identifier shared across WGSL and native desktop backends. */
export type UpscalerKind = (typeof UPSCALE_KINDS)[number];

/** Allowed upscaler preference values (`"auto"` plus every concrete `UpscalerKind`). */
export const UPSCALE_PREFERENCES: readonly ["auto", ...typeof UPSCALE_KINDS] = [
  "auto",
  ...UPSCALE_KINDS,
] as const;

/** Cross-vendor upscaling quality presets ordered from highest internal resolution to lowest. */
export const UPSCALE_QUALITIES: readonly [
  "nativeAA",
  "ultraQuality",
  "quality",
  "balanced",
  "performance",
  "ultraPerformance",
] = ["nativeAA", "ultraQuality", "quality", "balanced", "performance", "ultraPerformance"] as const;

/** Cross-vendor upscaling quality preset ordered from highest internal resolution to lowest. */
export type UpscaleQuality = (typeof UPSCALE_QUALITIES)[number];

/** Requested upscaling configuration for a 3D View. */
export interface UpscalingOptions {
  readonly enabled: boolean;
  /** Preferred backend; `auto` picks an available native upscaler before falling back to WGSL. */
  readonly backend?: Optional<"auto" | UpscalerKind>;
  readonly quality?: Optional<UpscaleQuality>;
  /** Explicit internal render scale override in `(0, 1]`; overrides `quality` when set. */
  readonly renderScale?: Optional<number>;
  /** Optional sharpening strength in `[0, 1]`. */
  readonly sharpness?: Optional<number>;
}

/** Query parameters for computing optimal internal render dimensions for a display size. */
export interface UpscaleResolutionQuery {
  readonly outputWidth: number;
  readonly outputHeight: number;
  readonly quality: UpscaleQuality;
}

/** Recommended internal render dimensions, mip bias and jitter cadence for a display size. */
export interface UpscaleResolutionResult {
  readonly renderWidth: number;
  readonly renderHeight: number;
  readonly minRenderWidth: number;
  readonly minRenderHeight: number;
  readonly maxRenderWidth: number;
  readonly maxRenderHeight: number;
  readonly recommendedMipBias: number;
  readonly jitterPhaseCount: number;
}

/** Capabilities advertised by an upscaler implementation. */
export interface UpscalerCapabilities {
  readonly kind: UpscalerKind;
  readonly displayName: string;
  readonly temporal: boolean;
  readonly supportsDynamicResolution: boolean;
  readonly supportsReactiveMask: boolean;
  readonly supportsExposureTexture: boolean;
  readonly supportsAutoExposure: boolean;
  readonly supportsSharpness: boolean;
  readonly preservesAlpha: boolean;
  readonly requiresCameraParams: boolean;
}

/** Immutable creation config for a native upscaler context bound to one View's dimensions. */
export interface NativeUpscalerConfig {
  readonly renderSize: readonly [number, number];
  readonly displaySize: readonly [number, number];
  readonly colorFormat: GPUTextureFormat;
  readonly depthFormat: GPUTextureFormat;
  readonly motionFormat: GPUTextureFormat;
  readonly quality: UpscaleQuality;
  readonly hdr: boolean;
  readonly depthInverted: boolean;
}

/** Per-frame canonical inputs passed to a native upscaler context. */
export interface NativeUpscalerDispatchInputs {
  readonly color: GPUTexture;
  readonly depth: GPUTexture;
  readonly motionVectors: GPUTexture;
  readonly reactiveMask?: Optional<GPUTexture>;
  readonly exposureTexture?: Optional<GPUTexture>;
  readonly output: GPUTexture;
  readonly renderSize: readonly [number, number];
  readonly displaySize: readonly [number, number];
  /**
   * Canonical geometry offset in render pixels (top-left origin, +X right, +Y down).
   * Each native backend applies its own sign.
   */
  readonly jitterPx: readonly [number, number];
  /** Motion vector convention is render-pixel `prevPx - currPx` (unjittered, undilated). */
  readonly motionVectorScale: readonly [number, number];
  readonly deltaTimeMs: number;
  readonly preExposure: number;
  readonly exposureScale: number;
  readonly resetHistory: boolean;
  readonly cameraNear: number;
  readonly cameraFar: number;
  readonly cameraFovY: number;
  readonly sharpness?: Optional<number>;
}

/** Active native upscaler instance owned by a View for one GPU Session. */
export interface NativeUpscalerContext {
  /**
   * Executes native upscaling into `inputs.output`. Returning `false` indicates native execution
   * did not run so the renderer falls back to WGSL upscaling without emitting a blank frame.
   */
  // biome-ignore lint/suspicious/noConfusingVoidType: native implementations may return void or boolean
  evaluate(inputs: NativeUpscalerDispatchInputs): boolean | void;
  destroy(): void;
}

/**
 * Host-provided native upscaler backend (DLSS, FSR 4, XeSS, DirectSR, MetalFX).
 * Pure browser Hosts omit this so the engine automatically falls back to WGSL upscaling.
 */
export interface NativeUpscaler {
  readonly kind: UpscalerKind;
  readonly capabilities: UpscalerCapabilities;
  isSupported(adapterInfo?: GPUAdapterInfo): boolean;
  queryOptimalResolution(query: UpscaleResolutionQuery): UpscaleResolutionResult;
  createContext(device: GPUDevice, config: NativeUpscalerConfig): NativeUpscalerContext;
}

const defaultRatios: Record<UpscaleQuality, number> = {
  nativeAA: 1.0,
  ultraQuality: 1.3,
  quality: 1.5,
  balanced: 1.7,
  performance: 2.0,
  ultraPerformance: 3.0,
};

const xessRatios: Record<UpscaleQuality, number> = {
  nativeAA: 1.0,
  ultraQuality: 1.5,
  quality: 1.7,
  balanced: 2.0,
  performance: 2.3,
  ultraPerformance: 3.0,
};

/** Returns the per-axis downscale divisor (`output / render >= 1`) for a quality preset. */
export function defaultScaleDivisor(
  quality: UpscaleQuality,
  kind: UpscalerKind = "wgsl-fsr",
): number {
  return kind === "xess" ? xessRatios[quality] : defaultRatios[quality];
}

/** Computes the recommended Halton jitter cycle length `ceil(8 * (outputWidth / renderWidth)^2)`. */
export function jitterPhaseCount(renderWidth: number, outputWidth: number): number {
  const ratio = Math.max(1, outputWidth / Math.max(1, renderWidth));
  return Math.max(8, Math.ceil(8 * ratio * ratio));
}

/**
 * Computes the recommended negative texture mip bias for a render-to-output scale ratio.
 * XeSS specifies `-log2(scale)` without the extra `-1.0` offset used by FSR and DLSS.
 */
export function recommendedMipBias(
  renderWidth: number,
  outputWidth: number,
  kind: UpscalerKind = "wgsl-fsr",
): number {
  const scale = Math.max(1, outputWidth / Math.max(1, renderWidth));
  if (scale <= 1) return 0;
  const base = -Math.log2(scale);
  return kind === "xess" || kind === "metalfx" || kind === "wgsl-fsr1" ? base : base - 1.0;
}

/**
 * Computes optimal internal render resolution and temporal metadata for a quality preset.
 */
export function queryDefaultUpscaleResolution(
  query: UpscaleResolutionQuery,
  kind: UpscalerKind = "wgsl-fsr",
): UpscaleResolutionResult {
  const divisor = defaultScaleDivisor(query.quality, kind);
  const clampDim = (v: number, max: number) => Math.max(1, Math.min(max, Math.round(v)));
  const renderWidth = clampDim(query.outputWidth / divisor, query.outputWidth);
  const renderHeight = clampDim(query.outputHeight / divisor, query.outputHeight);
  return {
    renderWidth,
    renderHeight,
    minRenderWidth: clampDim(query.outputWidth / 3, query.outputWidth),
    minRenderHeight: clampDim(query.outputHeight / 3, query.outputHeight),
    maxRenderWidth: Math.max(1, Math.round(query.outputWidth)),
    maxRenderHeight: Math.max(1, Math.round(query.outputHeight)),
    recommendedMipBias: recommendedMipBias(renderWidth, query.outputWidth, kind),
    jitterPhaseCount: jitterPhaseCount(renderWidth, query.outputWidth),
  };
}

function halton(index: number, base: number): number {
  let factor = 1;
  let result = 0;
  let n = index;
  while (n > 0) {
    factor /= base;
    result += factor * (n % base);
    n = Math.floor(n / base);
  }
  return result;
}

/**
 * Returns the 1-based Halton(2, 3) sub-pixel offset centered in `[-0.5, 0.5]` render pixels.
 * 1-based indexing avoids the `(0, 0)` sample and matches FSR, DLSS, XeSS and MetalFX conventions.
 */
export function haltonJitterPx(frameIndex: number, phaseCount: number): readonly [number, number] {
  const safePhase = Math.max(1, Math.floor(phaseCount));
  const wrapped = ((Math.floor(frameIndex) % safePhase) + safePhase) % safePhase;
  const sample = wrapped + 1;
  return [halton(sample, 2) - 0.5, halton(sample, 3) - 0.5];
}

/**
 * Applies canonical render-pixel geometry jitter `(jx, jy)` (top-left origin, +X right, +Y down)
 * to a column-major right-handed projection matrix (`m[11] === -1` for perspective).
 * Orthographic matrices are returned unchanged.
 */
export function applyProjectionJitter(
  projection: Float32Array,
  jitterPx: readonly [number, number],
  renderSize: readonly [number, number],
): Float32Array {
  const out = new Float32Array(projection);
  const [jx, jy] = jitterPx;
  const [rw, rh] = renderSize;
  if (rw <= 0 || rh <= 0 || (jx === 0 && jy === 0)) return out;
  // Perspective right-handed matrices divide by -z (m[11] === -1), so shearing column 2 shifts NDC
  // by (-m[8], -m[9]) = (+2*jx/rw, -2*jy/rh), moving geometry by (+jx, +jy) in top-left pixel space.
  if (out[11] === -1) {
    out[8] = (out[8] ?? 0) - (2 * jx) / rw;
    out[9] = (out[9] ?? 0) + (2 * jy) / rh;
  }
  return out;
}
