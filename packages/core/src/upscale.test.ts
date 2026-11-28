import { describe, expect, test } from "vitest";
import { createHostInputQueue, InputModifier } from "./input.ts";
import {
  applyProjectionJitter,
  defaultScaleDivisor,
  haltonJitterPx,
  jitterPhaseCount,
  queryDefaultUpscaleResolution,
  recommendedMipBias,
  vendorJitterSign,
  vendorMotionVectorScale,
} from "./upscale.ts";

describe("upscale math contract", () => {
  test("Halton(2, 3) 1-based jitter stays within (-0.5, 0.5) and cycles cleanly", () => {
    const phase = jitterPhaseCount(960, 1920);
    expect(phase).toBe(32);
    const seen = new Set<string>();
    for (let i = 0; i < phase; i++) {
      const [jx, jy] = haltonJitterPx(i, phase);
      expect(jx).toBeGreaterThanOrEqual(-0.5);
      expect(jx).toBeLessThanOrEqual(0.5);
      expect(jy).toBeGreaterThanOrEqual(-0.5);
      expect(jy).toBeLessThanOrEqual(0.5);
      expect(jx === 0 && jy === 0).toBe(false);
      seen.add(`${jx.toFixed(6)},${jy.toFixed(6)}`);
    }
    expect(seen.size).toBe(phase);
    expect(haltonJitterPx(0, phase)).toEqual(haltonJitterPx(phase, phase));
    expect(haltonJitterPx(-1, phase)).toEqual(haltonJitterPx(phase - 1, phase));
  });

  test("applyProjectionJitter shifts projected pixel by canonical (+jx, +jy) on perspective RH Reversed-Z", () => {
    const f = 1 / Math.tan(Math.PI / 6);
    const near = 0.1;
    const far = 100;
    const proj = new Float32Array([
      f,
      0,
      0,
      0,
      0,
      f,
      0,
      0,
      0,
      0,
      near / (far - near),
      -1,
      0,
      0,
      (near * far) / (far - near),
      0,
    ]);
    const rw = 640;
    const rh = 360;
    const jx = 0.25;
    const jy = -0.375;
    const jittered = applyProjectionJitter(proj, [jx, jy], [rw, rh]);

    // Project view-space point (0.3, -0.2, -5, 1) with both matrices and verify exact pixel delta.
    const projectPx = (m: Float32Array) => {
      const x = 0.3;
      const y = -0.2;
      const z = -5;
      const cx = (m[0] ?? 0) * x + (m[8] ?? 0) * z;
      const cy = (m[5] ?? 0) * y + (m[9] ?? 0) * z;
      const cw = (m[11] ?? 0) * z;
      const ndcX = cx / cw;
      const ndcY = cy / cw;
      return [(ndcX * 0.5 + 0.5) * rw, (0.5 - ndcY * 0.5) * rh] as const;
    };
    const [x0, y0] = projectPx(proj);
    const [x1, y1] = projectPx(jittered);
    expect(x1 - x0).toBeCloseTo(jx, 5);
    expect(y1 - y0).toBeCloseTo(jy, 5);
  });

  test("applyProjectionJitter leaves orthographic projection untouched", () => {
    const ortho = new Float32Array([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);
    const out = applyProjectionJitter(ortho, [0.25, -0.25], [640, 360]);
    expect([...out]).toEqual([...ortho]);
  });

  test("vendor helpers align XeSS, FSR, DLSS, DirectSR and MetalFX conventions", () => {
    expect(defaultScaleDivisor("quality", "wgsl-fsr")).toBe(1.5);
    expect(defaultScaleDivisor("quality", "xess")).toBe(1.7);
    expect(recommendedMipBias(960, 1920, "wgsl-fsr")).toBeCloseTo(-2.0, 5);
    expect(recommendedMipBias(960, 1920, "dlss")).toBeCloseTo(-2.0, 5);
    expect(recommendedMipBias(960, 1920, "xess")).toBeCloseTo(-1.0, 5);
    expect(recommendedMipBias(1920, 1920, "wgsl-fsr")).toBe(0);

    expect(vendorJitterSign("wgsl-fsr")).toBe(1);
    expect(vendorJitterSign("fsr4")).toBe(1);
    expect(vendorJitterSign("xess")).toBe(1);
    expect(vendorJitterSign("metalfx")).toBe(1);
    expect(vendorJitterSign("dlss")).toBe(-1);
    expect(vendorJitterSign("directsr")).toBe(-1);

    expect(vendorMotionVectorScale("wgsl-fsr", 960, 540)).toEqual([1, 1]);
    expect(vendorMotionVectorScale("xess", 960, 540)).toEqual([1, 1]);
    expect(vendorMotionVectorScale("dlss", 1000, 500)).toEqual([0.001, 0.002]);

    const res = queryDefaultUpscaleResolution(
      { outputWidth: 1920, outputHeight: 1080, quality: "performance" },
      "wgsl-fsr",
    );
    expect(res.renderWidth).toBe(960);
    expect(res.renderHeight).toBe(540);
    expect(res.jitterPhaseCount).toBe(32);
    expect(res.recommendedMipBias).toBeCloseTo(-2.0, 5);
  });
});

describe("host input queue", () => {
  test("drains queued events in FIFO order and records IME and cursor state", () => {
    const input = createHostInputQueue();
    input.push(
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: 10,
        y: 20,
        button: 0,
        buttons: 1,
        modifiers: InputModifier.Shift,
      },
      { kind: "ime", window: "main", phase: "commit", text: "你好" },
    );
    const first = input.drain();
    expect(first).toHaveLength(2);
    expect(first[1]).toEqual({ kind: "ime", window: "main", phase: "commit", text: "你好" });
    expect(input.drain()).toEqual([]);

    input.setImeState?.("main", { rect: [10, 20, 120, 24], text: "ni" });
    input.setCursor?.("main", "text");
    expect(input.imeStates.get("main")).toEqual({ rect: [10, 20, 120, 24], text: "ni" });
    expect(input.cursors.get("main")).toBe("text");
    input.setImeState?.("main", null);
    expect(input.imeStates.get("main")).toBeNull();
  });
});
