import { describe, expect, test } from "vitest";
import type { GlyphAtlas } from "./text/glyph-atlas.ts";
import { UiRuntimeState } from "./ui-plugin.ts";

describe("the UI frame clock", () => {
  const atlas = { engine: { onFacesChanged: () => () => {} } } as unknown as GlyphAtlas;

  test("follows Step time while Steps move it, and the Host clock while they do not", () => {
    let now = 1000;
    const runtime = new UiRuntimeState({ atlas, now: () => now });
    runtime.tick(5);
    now += 500;
    runtime.tick(5 + 1 / 60);
    expect(runtime.time).toBeCloseTo(1 / 60, 9);
    // An Edit Mode Step or a Redraw leaves Time where it was.
    now += 50;
    runtime.tick(5 + 1 / 60);
    expect(runtime.time).toBeCloseTo(1 / 60 + 0.05, 9);
  });

  test("without a Host clock a frame that Time does not move has no time, so transitions land", () => {
    const runtime = new UiRuntimeState({ atlas });
    runtime.tick(0);
    runtime.tick(0.5);
    expect(runtime.time).toBeCloseTo(0.5, 9);
    runtime.tick(0.5);
    expect(runtime.time).toBeUndefined();
  });
});
