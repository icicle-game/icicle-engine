import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { chmodSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { describe, expect, test } from "vitest";
import { loadDesktopNativeAddon } from "./native-addon.ts";

describe("desktop native N-API addon (GLFW 3.4 + Vulkan Compute)", () => {
  test("loads addon and reports runtime metadata and static GLFW 3.4 availability", () => {
    const addon = loadDesktopNativeAddon();
    const version = addon.getVersion();
    expect(version.addonVersion).toMatch(/^\d+\.\d+\.\d+$/);
    expect(version.napiVersion).toBeGreaterThanOrEqual(8);
    expect(version.platform).toBe(process.platform);
    expect(version.arch).toBe(process.arch);
    expect(version.glfwLoaded).toBe(true);
    expect(version.glfwVersion).toMatch(/^3\.4\./);
    expect(version.glfwPlatform.length).toBeGreaterThan(0);
  });

  test.runIf(process.platform === "linux")(
    "under a C locale GLFW still starts with a UTF-8 character type, so input methods connect",
    () => {
      const script = `
        const { loadDesktopNativeAddon } = await import(${JSON.stringify(new URL("./native-addon.ts", import.meta.url).href)});
        process.stdout.write(loadDesktopNativeAddon().getVersion().textLocale);
      `;
      const env = { ...process.env, LC_ALL: "C", LANG: "C", LC_CTYPE: "C" };
      const out = execFileSync(process.execPath, ["--input-type=module", "-e", script], { env });
      expect(String(out)).toMatch(/utf-?8/i);
    },
  );

  test("manages a headless GLFW window lifecycle, resize, clipboard, IME, cursor, pointer lock, polling and presentation", () => {
    const addon = loadDesktopNativeAddon();
    const win = addon.createWindow({
      id: "test-main",
      title: "Icicle Desktop Headless Test",
      width: 640,
      height: 360,
      hidden: true,
    });
    try {
      expect(win.id).toBe("test-main");
      expect(win.windowId).toBeGreaterThan(0);
      expect(win.width).toBe(640);
      expect(win.height).toBe(360);
      expect(win.pixelWidth).toBeGreaterThanOrEqual(640);
      expect(win.pixelHeight).toBeGreaterThanOrEqual(360);
      expect(win.scaleFactor).toBeGreaterThan(0);

      expect(addon.setWindowSize("test-main", 800, 450)).toBe(true);
      const metrics = addon.getWindowMetrics("test-main");
      expect(metrics.width).toBe(800);
      expect(metrics.height).toBe(450);

      expect(addon.getWindowState("test-main")).toEqual({
        maximized: false,
        minimized: false,
        fullscreen: false,
        focused: expect.any(Boolean),
      });
      expect(() => addon.getWindowState("missing-window")).toThrow("missing-window");
      expect(addon.restoreWindow("test-main")).toBe(true);
      expect(addon.restoreWindow("missing-window")).toBe(false);

      const windowed = addon.getWindowMetrics("test-main");
      expect(addon.setWindowFullscreen("test-main", true)).toBe(true);
      expect(addon.getWindowState("test-main").fullscreen).toBe(true);
      expect(addon.setWindowFullscreen("test-main", true)).toBe(true);
      expect(addon.setWindowFullscreen("test-main", false)).toBe(true);
      expect(addon.getWindowState("test-main").fullscreen).toBe(false);
      expect(addon.getWindowMetrics("test-main")).toEqual(windowed);
      expect(addon.setWindowFullscreen("missing-window", true)).toBe(false);

      expect(addon.setClipboardText("test-main", "icicle-glfw-clipboard")).toBe(true);
      expect(typeof addon.getClipboardText("test-main")).toBe("string");

      expect(
        addon.setImeState("test-main", {
          rect: [12, 24, 240, 28],
          text: "nihao",
          selection: [0, 5],
        }),
      ).toBe(true);
      expect(addon.setImeState("test-main", null)).toBe(true);

      expect(addon.setCursor("test-main", "pointer")).toBe(true);
      expect(addon.setCursor("test-main", "text")).toBe(true);
      expect(addon.setCursor("test-main", "ew-resize")).toBe(true);
      expect(addon.setCursor("test-main", "default")).toBe(true);

      expect(addon.setPointerLock("test-main", true)).toBe(true);
      expect(addon.setPointerLock("test-main", false)).toBe(true);
      expect(addon.setPointerLock("missing-window", true)).toBe(false);

      const poll = addon.pollEvents();
      expect(Array.isArray(poll.events)).toBe(true);
      expect(Array.isArray(poll.resized)).toBe(true);
      expect(Array.isArray(poll.droppedFiles)).toBe(true);
      expect(Array.isArray(poll.closeRequested)).toBe(true);

      const presented = addon.presentFrame("test-main", {
        width: metrics.pixelWidth,
        height: metrics.pixelHeight,
        frameIndex: 1,
      });
      expect(presented.presented).toBe(true);
      expect(presented.frameCount).toBe(1);
      expect(presented.uploadedPixels).toBe(false);

      // Upload a real RGBA8 pixel frame to GLFW presenter (including resize & BGRA).
      const rgba = new Uint8Array(metrics.pixelWidth * metrics.pixelHeight * 4);
      rgba.fill(180);
      const uploaded = addon.presentFrame("test-main", {
        width: metrics.pixelWidth,
        height: metrics.pixelHeight,
        frameIndex: 2,
        pixels: rgba,
        bytesPerRow: metrics.pixelWidth * 4,
        format: "rgba8unorm",
      });
      expect(uploaded.presented).toBe(true);
      expect(uploaded.uploadedPixels).toBe(true);
      expect(uploaded.uploadedFrames).toBe(1);
      expect(uploaded.rendererName).toMatch(/^glfw-/);

      const bgra = new Uint8Array(64 * 48 * 4);
      const resized = addon.presentFrame("test-main", {
        width: 64,
        height: 48,
        frameIndex: 3,
        pixels: bgra,
        bytesPerRow: 64 * 4,
        format: "bgra8unorm",
      });
      expect(resized.uploadedPixels).toBe(true);
      expect(resized.uploadedFrames).toBe(2);
    } finally {
      expect(addon.destroyWindow("test-main")).toBe(true);
      expect(addon.destroyWindow("test-main")).toBe(false);
    }
  });

  test("enforces SHA-256 pin and safe permissions on external FSR3 libraries (refuses untrusted, accepts verified)", () => {
    const addon = loadDesktopNativeAddon();
    const dir = mkdtempSync(join(tmpdir(), "icicle-fsr3-trust-"));
    const fakeLib = join(dir, "libfake_fsr3.so");
    writeFileSync(fakeLib, "not-a-trusted-binary");
    chmodSync(fakeLib, 0o644);
    const prevSo = process.env.ICICLE_FSR3_SO;
    const prevSha = process.env.ICICLE_FSR3_SHA256;
    try {
      // 1. Missing SHA-256 pin must be refused (never blindly dlopen).
      process.env.ICICLE_FSR3_SO = fakeLib;
      delete process.env.ICICLE_FSR3_SHA256;
      const reportNoPin = addon.probeUpscalers();
      const fsr3NoPin = reportNoPin.backends.find((b) => b.kind === "fsr3");
      expect(fsr3NoPin?.available).toBe(false);
      expect(fsr3NoPin?.reason).toContain("Refused untrusted external FSR3 library");

      // 2. Wrong SHA-256 digest must be refused.
      process.env.ICICLE_FSR3_SHA256 = "0".repeat(64);
      const reportBadSha = addon.probeUpscalers();
      const fsr3BadSha = reportBadSha.backends.find((b) => b.kind === "fsr3");
      expect(fsr3BadSha?.available).toBe(false);
      expect(fsr3BadSha?.reason).toContain("SHA-256 mismatch");

      // 3. World-writable file must be refused even if SHA-256 matches.
      if (process.platform === "linux") {
        const fakeSha = createHash("sha256").update(readFileSync(fakeLib)).digest("hex");
        chmodSync(fakeLib, 0o666);
        process.env.ICICLE_FSR3_SHA256 = fakeSha;
        const reportWritable = addon.probeUpscalers();
        const fsr3Writable = reportWritable.backends.find((b) => b.kind === "fsr3");
        expect(fsr3Writable?.available).toBe(false);
        expect(fsr3Writable?.reason).toContain("group/world-writable");

        // 4. Positive case: compiled shared library with 0o644 + matching SHA-256 + 5 ffx* C symbols loads cleanly.
        const mockC = join(dir, "mock_ffx.c");
        const mockSo = join(dir, "libmock_ffx_fsr3_vk.so");
        writeFileSync(
          mockC,
          [
            "#include <stdint.h>",
            "uint32_t ffxCreateContext(void** a, void* b, const void* c) { (void)a; (void)b; (void)c; return 0; }",
            "uint32_t ffxDestroyContext(void** a, const void* b) { (void)a; (void)b; return 0; }",
            "uint32_t ffxConfigure(void** a, const void* b) { (void)a; (void)b; return 0; }",
            "uint32_t ffxQuery(void** a, void* b) { (void)a; (void)b; return 0; }",
            "uint32_t ffxDispatch(void** a, const void* b) { (void)a; (void)b; return 0; }",
            "",
          ].join("\n"),
        );
        execFileSync("cc", ["-shared", "-fPIC", "-O2", "-o", mockSo, mockC]);
        chmodSync(mockSo, 0o644);
        const goodSha = createHash("sha256").update(readFileSync(mockSo)).digest("hex");
        process.env.ICICLE_FSR3_SO = mockSo;
        process.env.ICICLE_FSR3_SHA256 = goodSha;
        const reportOk = addon.probeUpscalers();
        const fsr3Ok = reportOk.backends.find((b) => b.kind === "fsr3");
        expect(fsr3Ok?.available).toBe(true);
        expect(fsr3Ok?.reason).toContain("SHA-256 verified");
      }
    } finally {
      if (prevSo === undefined) delete process.env.ICICLE_FSR3_SO;
      else process.env.ICICLE_FSR3_SO = prevSo;
      if (prevSha === undefined) delete process.env.ICICLE_FSR3_SHA256;
      else process.env.ICICLE_FSR3_SHA256 = prevSha;
      rmSync(dir, { recursive: true, force: true });
    }
  });

  test("probes Vulkan physical devices and hardware capabilities", () => {
    const addon = loadDesktopNativeAddon();
    const probe = addon.probeVulkan();
    expect(probe.available).toBe(true);
    expect(probe.devices.length).toBeGreaterThan(0);
    const intel = probe.devices.find((d) => d.vendorId === 0x8086);
    if (intel) {
      expect(intel.apiVersion).toMatch(/^1\.[34]\./);
      expect(intel.cooperativeMatrix).toBe(true);
      expect(intel.cooperativeMatrixConfigs.length).toBeGreaterThanOrEqual(4);
      expect(intel.dp4a).toBe(true);
      expect(intel.externalMemoryFd).toBe(true);
    }
  });

  test("probes all registered vendor upscaler backends including DirectSR with canonical sign, scale and mip-bias contracts", () => {
    const addon = loadDesktopNativeAddon();
    const report = addon.probeUpscalers();
    expect(report.platform).toBe(process.platform);

    const byKind = new Map(report.backends.map((b) => [b.kind, b]));
    const xess = byKind.get("xess");
    const dlss = byKind.get("dlss");
    const fsr4 = byKind.get("fsr4");
    const fsr3 = byKind.get("fsr3");
    const directsr = byKind.get("directsr");
    const metalfx = byKind.get("metalfx");

    expect(xess).toBeDefined();
    expect(dlss).toBeDefined();
    expect(fsr4).toBeDefined();
    expect(fsr3).toBeDefined();
    expect(directsr).toBeDefined();
    expect(metalfx).toBeDefined();

    // Canonical jitter sign and mip-bias offsets per vendor specification.
    expect(dlss?.jitterSign).toBe(-1);
    expect(dlss?.mvScaleMode).toBe("normalized");
    expect(dlss?.mipBiasOffset).toBe(-1);

    expect(xess?.jitterSign).toBe(1);
    expect(xess?.mvScaleMode).toBe("pixels");
    expect(xess?.mipBiasOffset).toBe(0);

    expect(fsr4?.jitterSign).toBe(1);
    expect(fsr4?.mvScaleMode).toBe("pixels");
    expect(fsr4?.mipBiasOffset).toBe(-1);
    expect(fsr4?.supportsSharpness).toBe(true);

    expect(fsr3?.jitterSign).toBe(1);
    expect(fsr3?.mipBiasOffset).toBe(-1);

    expect(directsr?.jitterSign).toBe(-1);
    expect(directsr?.mvScaleMode).toBe("pixels");
    expect(directsr?.mipBiasOffset).toBe(-1);

    expect(metalfx?.jitterSign).toBe(1);
    expect(metalfx?.mipBiasOffset).toBe(0);

    if (process.platform === "linux") {
      // Intel does not publish a native Linux libxess.so; DirectSR and MetalFX are Windows/macOS-only.
      expect(xess?.available).toBe(false);
      expect(xess?.reason.length).toBeGreaterThan(0);
      expect(directsr?.available).toBe(false);
      expect(directsr?.reason.length).toBeGreaterThan(0);
      expect(metalfx?.available).toBe(false);
    }
  });

  test("rejects non-object configs and negative dimensions or handles at the N-API boundary", () => {
    const addon = loadDesktopNativeAddon();
    const raw = addon as unknown as Record<string, (...args: unknown[]) => unknown>;

    expect(() => raw.createUpscalerContext?.(null)).toThrow(TypeError);
    expect(() => raw.createUpscalerContext?.("invalid")).toThrow(TypeError);
    expect(() =>
      raw.createUpscalerContext?.({
        kind: "xess",
        renderWidth: -1,
        renderHeight: 540,
        displayWidth: 1920,
        displayHeight: 1080,
      }),
    ).toThrow(RangeError);
    expect(() =>
      raw.createUpscalerContext?.({
        kind: "xess",
        renderWidth: 960,
        renderHeight: 540,
        displayWidth: 1920,
        displayHeight: -8,
      }),
    ).toThrow(RangeError);

    expect(() => raw.evaluateUpscaler?.(1, null)).toThrow(TypeError);
    expect(() => raw.evaluateUpscaler?.(1, 123)).toThrow(TypeError);
    expect(() => raw.evaluateUpscaler?.(-1, { renderWidth: 64, renderHeight: 64 })).toThrow(
      RangeError,
    );
    expect(() =>
      raw.evaluateUpscaler?.(1, {
        renderWidth: -16,
        renderHeight: 64,
        displayWidth: 128,
        displayHeight: 128,
      }),
    ).toThrow(RangeError);
    expect(() => raw.destroyUpscalerContext?.(-5)).toThrow(RangeError);
  });

  test("executes real Vulkan Compute SPIR-V temporal upscaling on hardware GPU via fsr3 context", () => {
    const addon = loadDesktopNativeAddon();
    const report = addon.probeUpscalers();
    const fsr3 = report.backends.find((b) => b.kind === "fsr3");
    if (!fsr3?.available || !fsr3.hardwareMatch) return;

    const rw = 32;
    const rh = 18;
    const dw = 64;
    const dh = 36;
    const ctxId = addon.createUpscalerContext({
      kind: "fsr3",
      renderWidth: rw,
      renderHeight: rh,
      displayWidth: dw,
      displayHeight: dh,
      quality: "performance",
      hdr: true,
      depthInverted: true,
    });
    expect(ctxId).toBeGreaterThan(0);

    try {
      const src1 = new Float32Array(rw * rh * 4);
      for (let y = 0; y < rh; y++) {
        for (let x = 0; x < rw; x++) {
          const i = (y * rw + x) * 4;
          src1[i] = x / (rw - 1);
          src1[i + 1] = y / (rh - 1);
          src1[i + 2] = 0.5;
          src1[i + 3] = 1.0;
        }
      }
      const out1 = new Float32Array(dw * dh * 4);
      const r1 = addon.evaluateUpscaler(ctxId, {
        renderWidth: rw,
        renderHeight: rh,
        displayWidth: dw,
        displayHeight: dh,
        jitterX: 0,
        jitterY: 0,
        motionScaleX: 1,
        motionScaleY: 1,
        deltaTimeMs: 16.6667,
        preExposure: 1,
        exposureScale: 1,
        resetHistory: true,
        cameraNear: 0.1,
        cameraFar: 1000,
        cameraFovY: Math.PI / 4,
        sharpness: 0.2,
        colorData: src1,
        outputData: out1,
      });
      expect(r1.ok).toBe(true);
      expect(r1.executed).toBe(true);
      expect(r1.reason).toContain("Vulkan Compute");

      // Center pixel should reproduce the smooth horizontal/vertical gradient and alpha = 1.
      const mid = (Math.floor(dh / 2) * dw + Math.floor(dw / 2)) * 4;
      expect(out1[mid]).toBeGreaterThan(0.4);
      expect(out1[mid]).toBeLessThan(0.6);
      expect(out1[mid + 1]).toBeGreaterThan(0.4);
      expect(out1[mid + 1]).toBeLessThan(0.6);
      expect(out1[mid + 2]).toBeCloseTo(0.5, 3);
      expect(out1[mid + 3]).toBeCloseTo(1.0, 3);

      // Frame 2 with uniform bright color and resetHistory=false verifies temporal accumulation + neighborhood clamp.
      const src2 = new Float32Array(rw * rh * 4);
      for (let i = 0; i < src2.length; i += 4) {
        src2[i] = 0.8;
        src2[i + 1] = 0.8;
        src2[i + 2] = 0.8;
        src2[i + 3] = 1.0;
      }
      const out2 = new Float32Array(dw * dh * 4);
      const r2 = addon.evaluateUpscaler(ctxId, {
        renderWidth: rw,
        renderHeight: rh,
        displayWidth: dw,
        displayHeight: dh,
        jitterX: 0.125,
        jitterY: -0.125,
        motionScaleX: 1,
        motionScaleY: 1,
        deltaTimeMs: 16.6667,
        preExposure: 1,
        exposureScale: 1,
        resetHistory: false,
        cameraNear: 0.1,
        cameraFar: 1000,
        cameraFovY: Math.PI / 4,
        sharpness: 0.2,
        colorData: src2,
        outputData: out2,
      });
      expect(r2.ok).toBe(true);
      expect(r2.executed).toBe(true);
      expect(out2[mid]).toBeCloseTo(0.8, 3);

      // Dynamic resolution resize must reallocate storage buffers and update descriptors cleanly.
      const rw2 = 40;
      const rh2 = 22;
      const dw2 = 80;
      const dh2 = 44;
      const src3 = new Float32Array(rw2 * rh2 * 4);
      src3.fill(0.25);
      const out3 = new Float32Array(dw2 * dh2 * 4);
      const r3 = addon.evaluateUpscaler(ctxId, {
        renderWidth: rw2,
        renderHeight: rh2,
        displayWidth: dw2,
        displayHeight: dh2,
        jitterX: 0,
        jitterY: 0,
        motionScaleX: 1,
        motionScaleY: 1,
        deltaTimeMs: 16.6667,
        preExposure: 1,
        exposureScale: 1,
        resetHistory: true,
        cameraNear: 0.1,
        cameraFar: 1000,
        cameraFovY: Math.PI / 4,
        sharpness: 0,
        colorData: src3,
        outputData: out3,
      });
      expect(r3.ok).toBe(true);
      expect(r3.executed).toBe(true);
      expect(out3[0]).toBeCloseTo(0.25, 3);
    } finally {
      expect(addon.destroyUpscalerContext(ctxId)).toBe(true);
    }
  });
});
