import { describe, expect, test } from "vitest";
import { fakeAddon } from "./fake-addon.fixture.ts";
import type { DesktopNativeAddon, NativeUpscalerEvaluateParams } from "./native-addon.ts";
import {
  createDesktopNativeUpscaler,
  diagnoseDesktopUpscaler,
  probeDesktopUpscalers,
} from "./native-upscaler.ts";

function makeMockAddon(
  availableKind: "dlss" | "xess" | "directsr",
  options?: { readonly executed?: boolean },
): {
  addon: DesktopNativeAddon;
  evaluated: NativeUpscalerEvaluateParams[];
  destroyed: number[];
} {
  const evaluated: NativeUpscalerEvaluateParams[] = [];
  const destroyed: number[] = [];
  const executed = options?.executed ?? true;
  const addon = fakeAddon({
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
        {
          kind: "directsr",
          displayName: "Microsoft DirectSR (DX12)",
          available: availableKind === "directsr",
          reason: availableKind === "directsr" ? "Ready" : "Not present",
          libraryName: "DirectSR.dll",
          libraryPath: availableKind === "directsr" ? "DirectSR.dll" : "",
          hardwareMatch: availableKind === "directsr",
          jitterSign: -1,
          mipBiasOffset: -1,
          mvScaleMode: "pixels",
          temporal: true,
          supportsDynamicResolution: true,
          supportsReactiveMask: true,
          supportsExposureTexture: true,
          supportsAutoExposure: true,
          supportsSharpness: false,
          preservesAlpha: false,
          requiresCameraParams: true,
          hardwareDetails: "Mock DX12 GPU",
        },
      ],
    }),
    createUpscalerContext: () => 42,
    evaluateUpscaler: (_id, params) => {
      evaluated.push(params);
      return { ok: true, executed, reason: executed ? "" : "Awaiting interop" };
    },
    destroyUpscalerContext: (id) => {
      destroyed.push(id);
      return true;
    },
  });
  return { addon, evaluated, destroyed };
}

describe("desktop native upscaler adapter", () => {
  test("probes the live host and reports unavailable native SDKs cleanly for WGSL fallback", () => {
    const report = probeDesktopUpscalers();
    expect(report.upscalers.backends.length).toBeGreaterThanOrEqual(6);
    const upscaler = createDesktopNativeUpscaler({ preference: "auto" });
    if (report.upscalers.preferredNative === null) {
      expect(upscaler.isSupported()).toBe(false);
    }
  });

  test("forwards canonical geometry jitter and motion vector scale verbatim to native DLSS without double negation", () => {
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
    const ran = ctx.evaluate({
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
    expect(ran).toBe(true);
    expect(evaluated).toHaveLength(1);
    // Native C++ DLSS backend applies its single camera-jitter sign flip and Streamline MV scale.
    expect(evaluated[0]?.jitterX).toBeCloseTo(0.25, 6);
    expect(evaluated[0]?.jitterY).toBeCloseTo(-0.125, 6);
    expect(evaluated[0]?.motionScaleX).toBe(1);
    expect(evaluated[0]?.motionScaleY).toBe(1);

    ctx.destroy();
    expect(destroyed).toEqual([42]);
  });

  test("returns false from evaluate() when native addon did not execute, and supports DirectSR selection", () => {
    const { addon, evaluated } = makeMockAddon("directsr", { executed: false });
    const upscaler = createDesktopNativeUpscaler({ preference: "auto", addon });
    expect(upscaler.kind).toBe("directsr");
    expect(upscaler.isSupported()).toBe(true);

    const res = upscaler.queryOptimalResolution({
      outputWidth: 1920,
      outputHeight: 1080,
      quality: "performance",
    });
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
    const ran = ctx.evaluate({
      color: {} as GPUTexture,
      depth: {} as GPUTexture,
      motionVectors: {} as GPUTexture,
      output: {} as GPUTexture,
      renderSize: [960, 540],
      displaySize: [1920, 1080],
      jitterPx: [-0.3, 0.2],
      motionVectorScale: [1, 1],
      deltaTimeMs: 16.6,
      preExposure: 1,
      exposureScale: 1,
      resetHistory: false,
      cameraNear: 0.1,
      cameraFar: 1000,
      cameraFovY: Math.PI / 3,
    });
    expect(ran).toBe(false);
    expect(evaluated[0]?.jitterX).toBeCloseTo(-0.3, 6);
    expect(evaluated[0]?.jitterY).toBeCloseTo(0.2, 6);
    expect(evaluated[0]?.motionScaleX).toBe(1);
    expect(evaluated[0]?.motionScaleY).toBe(1);
    ctx.destroy();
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

  test("diagnoseDesktopUpscaler rejects unavailable explicit backends without fallback and succeeds on available ones", () => {
    const { addon } = makeMockAddon("xess");
    const probe = probeDesktopUpscalers(addon);

    const okXess = diagnoseDesktopUpscaler("xess", probe);
    expect(okXess).toMatchObject({
      requested: "xess",
      available: true,
      resolved: "xess",
      libraryName: "libxess.dll",
    });
    expect(okXess.availableBackends).toContain("xess");
    expect(okXess.availableBackends).toContain("wgsl-fsr");

    const badDlss = diagnoseDesktopUpscaler("dlss", probe);
    expect(badDlss.available).toBe(false);
    expect(badDlss.resolved).toBeUndefined();
    expect(badDlss.reason).toContain("dlss");
    expect(badDlss.reason).toContain("sl.interposer.dll");
    expect(badDlss.reason).toContain("wgsl-fsr");

    const okAuto = diagnoseDesktopUpscaler("auto", probe);
    expect(okAuto).toMatchObject({ requested: "auto", available: true, resolved: "xess" });

    // Software adapter cannot run hardware native upscalers; auto resolves to tsr and explicit native rejects.
    const swXess = diagnoseDesktopUpscaler("xess", probe, { adapter: "software" });
    expect(swXess.available).toBe(false);
    expect(swXess.reason).toContain("software");
    const swAuto = diagnoseDesktopUpscaler("auto", probe, { adapter: "software" });
    expect(swAuto).toMatchObject({ requested: "auto", available: true, resolved: "tsr" });
    expect(swAuto.availableBackends).toContain("tsr");

    // Hardware Vulkan with only builtin-vulkan-compute defaults to tsr in auto mode, while explicit fsr3 stays available.
    const builtinAddon = fakeAddon({
      probeVulkan: () => ({
        available: true,
        loaderPath: "libvulkan.so.1",
        error: "",
        devices: [],
      }),
      probeUpscalers: () => ({
        platform: "linux",
        preferredNative: "fsr3",
        backends: [
          {
            kind: "fsr3",
            displayName: "AMD FSR 3.1 (Vulkan Compute)",
            available: true,
            reason: "Ready",
            libraryName: "builtin-vulkan-compute",
            libraryPath: "vulkan-compute-spirv",
            hardwareMatch: true,
            jitterSign: 1,
            mipBiasOffset: -1,
            mvScaleMode: "pixels",
            temporal: true,
            supportsDynamicResolution: true,
            supportsReactiveMask: true,
            supportsExposureTexture: false,
            supportsAutoExposure: false,
            supportsSharpness: true,
            preservesAlpha: false,
            requiresCameraParams: true,
            hardwareDetails: "Mock GPU",
          },
        ],
      }),
    });
    const builtinProbe = probeDesktopUpscalers(builtinAddon);
    expect(diagnoseDesktopUpscaler("auto", builtinProbe)).toMatchObject({
      requested: "auto",
      available: true,
      resolved: "tsr",
    });
    expect(diagnoseDesktopUpscaler("fsr3", builtinProbe)).toMatchObject({
      requested: "fsr3",
      available: true,
      resolved: "fsr3",
    });
    expect(
      createDesktopNativeUpscaler({ preference: "auto", addon: builtinAddon }).isSupported(),
    ).toBe(false);
    expect(
      createDesktopNativeUpscaler({ preference: "fsr3", addon: builtinAddon }).isSupported(),
    ).toBe(true);
    expect(createDesktopNativeUpscaler({ preference: "tsr", addon }).isSupported()).toBe(false);

    // Live host probe: metalfx is never available on Linux/Windows; wgsl-fsr is always available.
    const liveProbe = probeDesktopUpscalers();
    const liveWgsl = diagnoseDesktopUpscaler("wgsl-fsr", liveProbe);
    expect(liveWgsl).toMatchObject({ available: true, resolved: "wgsl-fsr" });
    if (process.platform === "linux") {
      const liveXess = diagnoseDesktopUpscaler("xess", liveProbe);
      expect(liveXess.available).toBe(false);
      expect(liveXess.reason).toContain("libxess.dll");
    }
  });

  test("forwards shared Vulkan handles and transitions textures without copyTextureToBuffer or writeTexture", () => {
    const createdConfigs: unknown[] = [];
    const evaluated: NativeUpscalerEvaluateParams[] = [];
    const transitions: Array<{ reads: unknown[]; writes: unknown[] }> = [];
    let writeTextureCalls = 0;
    let copyTextureToBufferCalls = 0;

    const addon = fakeAddon({
      probeUpscalers: () => ({
        platform: "linux",
        preferredNative: "fsr3",
        backends: [
          {
            kind: "fsr3",
            displayName: "AMD FSR 3.1 (Vulkan Compute)",
            available: true,
            reason: "Ready",
            libraryName: "builtin-vulkan-compute",
            libraryPath: "vulkan-compute-spirv",
            hardwareMatch: true,
            jitterSign: 1,
            mipBiasOffset: -1,
            mvScaleMode: "pixels",
            temporal: true,
            supportsDynamicResolution: true,
            supportsReactiveMask: true,
            supportsExposureTexture: false,
            supportsAutoExposure: false,
            supportsSharpness: true,
            preservesAlpha: false,
            requiresCameraParams: true,
            hardwareDetails: "Mock GPU",
          },
        ],
      }),
      createUpscalerContext: (cfg) => {
        createdConfigs.push(cfg);
        return 7;
      },
      evaluateUpscaler: (_id, params) => {
        evaluated.push(params);
        return { ok: true, executed: true, reason: "Vulkan Compute zero-copy dispatched" };
      },
      destroyUpscalerContext: () => true,
    });

    const vkHandles = {
      instance: "0x1001",
      physicalDevice: "0x1002",
      device: "0x1003",
      queue: "0x1004",
      queueFamilyIndex: 0,
      getInstanceProcAddr: "0x1005",
      getDeviceProcAddr: "0x1006",
    };

    const makeMockTex = (img: string, view: string, format: GPUTextureFormat) =>
      ({
        format,
        usage: 0,
        getNativeVulkanImage: () => img,
        createView: () => ({ getNativeVulkanImageView: () => view }),
      }) as unknown as GPUTexture;

    const mockDevice = {
      getNativeVulkanHandles: () => vkHandles,
      createCommandEncoder: () => ({
        beginRenderPass: () => ({ end() {} }),
        transitionTextures: (reads: unknown[], writes: unknown[]) => {
          transitions.push({ reads, writes });
        },
        copyTextureToBuffer: () => {
          copyTextureToBufferCalls += 1;
        },
        finish: () => ({}),
      }),
      queue: {
        submit: () => {},
        writeTexture: () => {
          writeTextureCalls += 1;
        },
      },
    } as unknown as GPUDevice;

    const upscaler = createDesktopNativeUpscaler({ preference: "fsr3", addon });
    const ctx = upscaler.createContext(mockDevice, {
      renderSize: [64, 36],
      displaySize: [128, 72],
      colorFormat: "rgba16float",
      depthFormat: "depth32float",
      motionFormat: "rg16float",
      quality: "performance",
      hdr: true,
      depthInverted: true,
    });

    const color = makeMockTex("0x2001", "0x3001", "rgba16float");
    const depth = makeMockTex("0x2002", "0x3002", "depth32float");
    const motion = makeMockTex("0x2003", "0x3003", "rg16float");
    const reactive = makeMockTex("0x2004", "0x3004", "r8unorm");
    const output = makeMockTex("0x2005", "0x3005", "rgba16float");

    const ok = ctx.evaluate({
      color,
      depth,
      motionVectors: motion,
      reactiveMask: reactive,
      output,
      renderSize: [64, 36],
      displaySize: [128, 72],
      jitterPx: [0.25, -0.25],
      motionVectorScale: [1, 1],
      deltaTimeMs: 16.67,
      preExposure: 1,
      exposureScale: 1,
      resetHistory: true,
      cameraNear: 0.1,
      cameraFar: 1000,
      cameraFovY: Math.PI / 4,
      sharpness: 0.2,
    });
    expect(ok).toBe(true);
    expect(createdConfigs).toHaveLength(1);
    expect((createdConfigs[0] as { vulkan?: unknown }).vulkan).toEqual(vkHandles);
    expect(transitions).toHaveLength(1);
    expect(transitions[0]?.reads).toEqual([color, depth, motion, reactive]);
    expect(transitions[0]?.writes).toEqual([output]);
    expect(evaluated[0]?.vulkan).toEqual({
      colorImage: "0x2001",
      colorView: "0x3001",
      depthImage: "0x2002",
      depthView: "0x3002",
      motionImage: "0x2003",
      motionView: "0x3003",
      reactiveImage: "0x2004",
      reactiveView: "0x3004",
      outputImage: "0x2005",
      outputView: "0x3005",
    });
    expect(writeTextureCalls).toBe(0);
    expect(copyTextureToBufferCalls).toBe(0);
    ctx.destroy();
  });
});
