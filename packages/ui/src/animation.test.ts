import { describe, expect, test } from "vitest";
import { UiAnimationStore } from "./animation.ts";
import { motionTokens } from "./tokens/scale.ts";
import { UiStateStore } from "./ui-tree.ts";

const store = (): UiAnimationStore => new UiAnimationStore(new UiStateStore());

/**
 * Drives `step` at `fps` for `seconds` after a first, idle frame at time 0 and records its value at
 * every multiple of `sampleEvery` seconds.
 */
function sampled(
  fps: number,
  seconds: number,
  sampleEvery: number,
  step: (s: UiAnimationStore) => number,
  start: (s: UiAnimationStore) => void,
): number[] {
  const s = store();
  s.beginFrame(0);
  start(s);
  const out: number[] = [];
  const frames = Math.round(seconds * fps);
  const every = Math.round(sampleEvery * fps);
  for (let i = 1; i <= frames; i++) {
    s.beginFrame(i / fps);
    const v = step(s);
    if (i % every === 0) out.push(v);
  }
  return out;
}

describe("damping", () => {
  test("30 and 144 fps follow the same curve", () => {
    // t95 = 500 ms, slow enough to sample at the frame times 30 and 144 fps share.
    const lambda = 6;
    const run = (fps: number) =>
      sampled(
        fps,
        0.5,
        1 / 6,
        (s) => s.damp("a", "x", 1, lambda),
        (s) => s.damp("a", "x", 0, lambda),
      );
    const slow = run(30);
    const fast = run(144);
    expect(slow).toHaveLength(3);
    // Both lie on the exact curve 1 - exp(-lambda t), one frame late: the frame after rest advances nothing.
    for (let i = 0; i < slow.length; i++) {
      const t = (i + 1) / 6;
      expect(slow[i]).toBeCloseTo(1 - Math.exp(-lambda * (t - 1 / 30)), 6);
      expect(fast[i]).toBeCloseTo(1 - Math.exp(-lambda * (t - 1 / 144)), 6);
    }
  });
});

describe("colors", () => {
  const BLACK = [0, 0, 0, 1] as const;
  const WHITE = [1, 1, 1, 1] as const;
  /** Covers exactly half the distance in one 60 Hz frame. */
  const HALF = Math.LN2 * 60;

  test("a color damps through Oklab, not sRGB", () => {
    const s = store();
    s.beginFrame(0);
    s.dampColor("a", "bg", BLACK, HALF);
    s.beginFrame(1 / 60);
    s.dampColor("a", "bg", WHITE, HALF);
    s.beginFrame(2 / 60);
    const half = s.dampColor("a", "bg", WHITE, HALF) ?? [];
    // Oklab L 0.5 is linear 0.125, sRGB 0.3886; an sRGB lerp would give 0.5.
    expect(half[0]).toBeCloseTo(0.3886, 3);
    expect(half[1]).toBeCloseTo(0.3886, 3);
    expect(half[2]).toBeCloseTo(0.3886, 3);
    expect(half[3]).toBe(1);
  });

  test("a color comes to rest exactly on its target and the store goes idle", () => {
    const s = store();
    s.beginFrame(0);
    s.dampColor("a", "bg", BLACK, 25);
    let frame = 0;
    let color = s.dampColor("a", "bg", BLACK, 25);
    for (frame = 1; frame < 120 && (frame < 3 || s.active); frame++) {
      s.beginFrame(frame / 60);
      color = s.dampColor("a", "bg", WHITE, 25);
    }
    expect(color).toEqual(WHITE);
    expect(s.active).toBe(false);
    expect(frame).toBeLessThan(30);
  });

  test("a color that appears or goes fades its alpha from or to transparent", () => {
    const s = store();
    s.beginFrame(0);
    expect(s.dampColor("a", "bg", undefined, HALF)).toBeUndefined();
    s.beginFrame(1 / 60);
    expect(s.dampColor("a", "bg", WHITE, HALF)).toEqual([1, 1, 1, 0]);
    s.beginFrame(2 / 60);
    const shown = s.dampColor("a", "bg", WHITE, HALF) ?? [];
    expect(shown.slice(0, 3).map((c) => Math.round(c * 1e6) / 1e6)).toEqual([1, 1, 1]);
    expect(shown[3]).toBeCloseTo(0.5, 6);
    let gone = s.dampColor("a", "bg", WHITE, HALF);
    for (let i = 3; i < 60 && gone !== undefined; i++) {
      s.beginFrame(i / 60);
      gone = s.dampColor("a", "bg", undefined, HALF);
    }
    expect(gone).toBeUndefined();
    expect(s.active).toBe(false);
  });
});

describe("presence", () => {
  const { enter, exit } = motionTokens(false);

  test("entering eases in over motion.enter and exiting eases out over motion.exit, then unmounts", () => {
    const s = store();
    let now = 0;
    /** Runs 100 Hz frames for `ms` and returns the last presence. */
    const run = (ms: number, open: boolean) => {
      let last = s.presence("p", open);
      for (let i = 0; i < Math.round(ms / 10); i++) {
        now += 0.01;
        s.beginFrame(now);
        last = s.presence("p", open);
      }
      return last;
    };
    s.beginFrame(now);
    expect(s.presence("p", true)).toEqual({ mounted: true, value: 0 });
    // ease.out is well ahead of linear halfway through.
    expect(run(enter.durationMs / 2, true).value).toBeGreaterThan(0.75);
    expect(run(enter.durationMs / 2, true).value).toBe(1);
    run(10, true);
    expect(s.active).toBe(false);

    now += 1;
    s.beginFrame(now);
    expect(s.presence("p", false)).toEqual({ mounted: true, value: 1 });
    // ease.in leaves slowly: more than half is still shown halfway through.
    expect(run(exit.durationMs / 2, false).value).toBeGreaterThan(0.6);
    expect(run(exit.durationMs / 2, false)).toEqual({ mounted: true, value: 0 });
    expect(run(10, false)).toEqual({ mounted: false, value: 0 });
  });

  test("closing halfway through entering leaves from what is shown, without a jump", () => {
    const s = store();
    s.beginFrame(0);
    s.presence("p", true);
    for (let i = 1; i <= 5; i++) {
      s.beginFrame(i / 100);
      s.presence("p", true);
    }
    const shown = s.presence("p", true).value;
    expect(shown).toBeGreaterThan(0.2);
    expect(shown).toBeLessThan(0.9);
    s.beginFrame(0.0501);
    const after = s.presence("p", false).value;
    expect(after).toBeLessThan(shown);
    expect(shown - after).toBeLessThan(0.01);
  });

  test("a closed id that never opened is not mounted", () => {
    const s = store();
    s.beginFrame(0);
    expect(s.presence("p", false)).toEqual({ mounted: false, value: 0 });
  });
});

describe("Reduce Motion and snapping", () => {
  test("with Reduce Motion every transition lands in the frame it starts", () => {
    const s = store();
    s.tokens = motionTokens(true);
    const { hover, layout } = s.tokens;
    s.beginFrame(0);
    s.damp("a", "x", 0, hover.lambda);
    s.spring("a", "y", 0, layout);
    s.dampColor("a", "bg", [0, 0, 0, 1], hover.lambda);
    s.beginFrame(1 / 60);
    expect(s.damp("a", "x", 1, hover.lambda)).toBe(1);
    expect(s.spring("a", "y", 100, layout)).toBe(100);
    expect(s.dampColor("a", "bg", [1, 1, 1, 1], hover.lambda)).toEqual([1, 1, 1, 1]);
    expect(s.presence("p", true).value).toBe(1);
    expect(s.active).toBe(false);
  });

  test("snapAll lands every channel on its target at the next frame", () => {
    const s = store();
    const { hover, layout } = s.tokens;
    s.beginFrame(0);
    s.damp("a", "x", 0, hover.lambda);
    s.spring("a", "y", 0, layout);
    s.beginFrame(1 / 60);
    s.damp("a", "x", 1, hover.lambda);
    s.spring("a", "y", 100, layout);
    s.beginFrame(2 / 60);
    expect(s.damp("a", "x", 1, hover.lambda)).toBeLessThan(1);
    s.snapAll();
    s.beginFrame(3 / 60);
    expect(s.damp("a", "x", 1, hover.lambda)).toBe(1);
    expect(s.spring("a", "y", 100, layout)).toBe(100);
    expect(s.active).toBe(false);
  });
});

describe("springs", () => {
  const layout = motionTokens(false).layout;

  test("a critically damped spring follows the same analytic curve at 30 and 144 fps", () => {
    const omega = (2 * Math.PI) / (layout.durationMs / 1000);
    for (const fps of [30, 144]) {
      const values = sampled(
        fps,
        1 / 3,
        1 / 6,
        (s) => s.spring("a", "x", 100, layout),
        (s) => s.spring("a", "x", 0, layout),
      );
      expect(values).toHaveLength(2);
      values.forEach((v, i) => {
        const t = (i + 1) / 6 - 1 / fps;
        expect(v).toBeCloseTo(100 - 100 * (1 + omega * t) * Math.exp(-omega * t), 6);
      });
    }
  });

  test("a new target keeps the velocity it had", () => {
    const s = store();
    s.beginFrame(0);
    s.spring("a", "x", 0, layout);
    let x = 0;
    for (let i = 1; i <= 6; i++) {
      s.beginFrame(i / 60);
      x = s.spring("a", "x", 100, layout);
    }
    s.beginFrame(7 / 60);
    // Retargeting to where it is now: a spring that dropped its velocity would stay put.
    expect(s.spring("a", "x", x, layout)).toBeGreaterThan(x + 1);
  });

  test("a bouncy spring overshoots and still comes to rest on its target", () => {
    const s = store();
    s.beginFrame(0);
    s.spring("a", "x", 0, layout);
    let peak = 0;
    let frames = 0;
    for (let i = 1; s.active || i === 1; i++) {
      s.beginFrame(i / 60);
      peak = Math.max(peak, s.spring("a", "x", 100, { durationMs: 250, bounce: 0.5 }));
      frames = i;
    }
    expect(peak).toBeGreaterThan(110);
    expect(s.spring("a", "x", 100, layout)).toBe(100);
    expect(frames).toBeLessThan(240);
  });
});
