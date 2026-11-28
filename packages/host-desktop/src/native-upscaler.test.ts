import { describe, expect, test } from "vitest";
import type { DesktopNativeAddon, NativeUpscalerEvaluateParams } from "./native-addon.ts";
import { createDesktopNativeUpscaler, probeDesktopUpscalers } from "./native-upscaler.ts";

function makeMockAddon(availableKind: "dlss" | "xess"): {
  addon: DesktopNativeAddon;
  evaluated: NativeUpscalerEvaluateParams[];
  destroyed: number[];
} {
  const evaluated: NativeUpscalerEvaluateParams[] = [];
  const destroyed: number[] = [];
  const addon: DesktopNativeAddon = {
    getVersion: () => ({
      addonVersion: "0.1.0",
      napiVersion: 9,
      platform: "win32",
      arch: "x64",
      sdlLoaded: true,
      sdlVersion: "3.4.2",
    }),
    probeVulkan: () => ({ available: true, loaderPath: "vulkan-1.dll", error: "", devices: [] }),
    probeUpscalers: () => ({
      platform: "win32",
      preferredNative: availableKind,
      backends: [
        {
          kind: "dlss",
          displayName: "NVIDIA DLSS-SR",
          available: availableKind === "dlss",
          reason: availableKind === "dlss" ? "Ready" : "Not present",
          libraryName: "sl.interposer.dll",
          libraryPath: availableKind === "dlss" ? "sl.interposer.dll" : "",
          hardwareMatch: availableKind === "dlss",
          jitterSign: -1,
          mipBiasOffset: -1,
          mvScaleMode: "normalized",
          temporal: true,
          supportsDynamicResolution: true,
          supportsReactiveMask: true,
          supportsExposureTexture: true,
          supportsAutoExposure: true,
          supportsSharpness: false,
          preservesAlpha: false,
          requiresCameraParams: true,
          hardwareDetails: "Mock NVIDIA GPU",
        },
        {
          kind: "xess",
          displayName: "Intel XeSS-SR",
          available: availableKind === "xess",
          reason: availableKind === "xess" ? "Ready" : "Not present",
          libraryName: "libxess.dll",
          libraryPath: availableKind === "xess" ? "libxess.dll" : "",
          hardwareMatch: availableKind === "xess",
          jitterSign: 1,
          mipBiasOffset: 0,
          mvScaleMode: "pixels",
          temporal: true,
          supportsDynamicResolution: true,
          supportsReactiveMask: true,
          supportsExposureTexture: true,
          supportsAutoExposure: true,
          supportsSharpness: false,
          preservesAlpha: false,
          requiresCameraParams: false,
          hardwareDetails: "Mock Intel Arc GPU",
        },
      ],
    }),
    createWindow: () => {
      throw new Error("unused");
    },
    destroyWindow: () => false,
    getWindowMetrics: () => {
      throw new Error("unused");
    },
    pollEvents: () => ({ events: [], resized: [], closeRequested: [], quit: false }),
    setImeState: () => true,
    setCursor: () => true,
    presentFrame: () => ({ presented: true, frameCount: 1 }),
    createUpscalerContext: () => 42,
    evaluateUpscaler: (_id, params) => {
      evaluated.push(params);
      return { ok: true, executed: true, reason: "" };
    },
    destroyUpscalerContext: (id) => {
      destroyed.push(id);
      return true;
    },
  };
  return { addon, evaluated, destroyed };
}

describe("desktop native upscaler adapter", () => {
  test("probes the live host and reports unavailable native SDKs cleanly for WGSL fallback", () => {
    const report = probeDesktopUpscalers();
    expect(report.upscalers.backends.length).toBeGreaterThanOrEqual(5);
    const upscaler = createDesktopNativeUpscaler({ preference: "auto" });
    if (report.upscalers.preferredNative === null) {
      expect(upscaler.isSupported()).toBe(false);
    }
  });

  test("flips canonical geometry jitter and normalizes motion vector scale for DLSS", () => {
    const { addon, evaluated, destroyed } = makeMockAddon("dlss");
    const upscaler = createDesktopNativeUpscaler({ preference: "auto", addon });
    expect(upscaler.kind).toBe("dlss");
    expect(
      upscaler.isSupported({ vendor: "nvidia", isFallbackAdapter: false } as GPUAdapterInfo),
    ).toBe(true);
    expect(
      upscaler.isSupported({ vendor: "intel", isFallbackAdapter: false } as GPUAdapterInfo),
    ).toBe(false);
    expect(
      upscaler.isSupported({ vendor: "nvidia", isFallbackAdapter: true } as GPUAdapterInfo),
    ).toBe(false);

    const res = upscaler.queryOptimalResolution({
      outputWidth: 1920,
      outputHeight: 1080,
      quality: "performance",
    });
    expect(res.renderWidth).toBe(960);
    expect(res.recommendedMipBias).toBeCloseTo(-2.0, 4);

    const ctx = upscaler.createContext({} as GPUDevice, {
      renderSize: [960, 540],
      displaySize: [1920, 1080],
      colorFormat: "rgba16float",
      depthFormat: "depth32float",
      motionFormat: "rg16float",
      quality: "performance",
      hdr: true,
      depthInverted: true,
    });
    ctx.evaluate({
      color: {} as GPUTexture,
      depth: {} as GPUTexture,
      motionVectors: {} as GPUTexture,
      output: {} as GPUTexture,
      renderSize: [960, 540],
      displaySize: [1920, 1080],
      jitterPx: [0.25, -0.125],
      motionVectorScale: [1, 1],
      deltaTimeMs: 16.6,
      preExposure: 1,
      exposureScale: 1,
      resetHistory: true,
      cameraNear: 0.1,
      cameraFar: 1000,
      cameraFovY: Math.PI / 3,
    });
    expect(evaluated).toHaveLength(1);
    expect(evaluated[0]?.jitterX).toBeCloseTo(-0.25, 6);
    expect(evaluated[0]?.jitterY).toBeCloseTo(0.125, 6);
    expect(evaluated[0]?.motionScaleX).toBeCloseTo(1 / 960, 6);
    expect(evaluated[0]?.motionScaleY).toBeCloseTo(1 / 540, 6);

    ctx.destroy();
    expect(destroyed).toEqual([42]);
  });

  test("preserves geometry jitter sign, pixel motion scale, and -log2(s) mip bias for XeSS", () => {
    const { addon, evaluated } = makeMockAddon("xess");
    const upscaler = createDesktopNativeUpscaler({ preference: "xess", addon });
    expect(upscaler.kind).toBe("xess");
    expect(
      upscaler.isSupported({ vendor: "intel", isFallbackAdapter: false } as GPUAdapterInfo),
    ).toBe(true);

    const res = upscaler.queryOptimalResolution({
      outputWidth: 1920,
      outputHeight: 1080,
      quality: "balanced",
    });
    // XeSS balanced is 2.0x -> mip bias = -log2(2.0) = -1.0 (no extra -1.0 offset).
    expect(res.renderWidth).toBe(960);
    expect(res.recommendedMipBias).toBeCloseTo(-1.0, 4);

    const ctx = upscaler.createContext({} as GPUDevice, {
      renderSize: [960, 540],
      displaySize: [1920, 1080],
      colorFormat: "rgba16float",
      depthFormat: "depth32float",
      motionFormat: "rg16float",
      quality: "balanced",
      hdr: true,
      depthInverted: true,
    });
    ctx.evaluate({
      color: {} as GPUTexture,
      depth: {} as GPUTexture,
      motionVectors: {} as GPUTexture,
      output: {} as GPUTexture,
      renderSize: [960, 540],
      displaySize: [1920, 1080],
      jitterPx: [0.25, -0.125],
      motionVectorScale: [1, 1],
      deltaTimeMs: 16.6,
      preExposure: 1,
      exposureScale: 1,
      resetHistory: false,
      cameraNear: 0.1,
      cameraFar: 1000,
      cameraFovY: Math.PI / 3,
    });
    expect(evaluated[0]?.jitterX).toBeCloseTo(0.25, 6);
    expect(evaluated[0]?.jitterY).toBeCloseTo(-0.125, 6);
    expect(evaluated[0]?.motionScaleX).toBe(1);
    expect(evaluated[0]?.motionScaleY).toBe(1);
    ctx.destroy();
  });
});
