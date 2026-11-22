import { expect, test } from "vitest";
import { compileMaterialPasses } from "./compile-material-passes.ts";
import { toonShadingModel } from "./shading-models.ts";

test("icicle.toon compiles in every Material Pass and Render State at every Capability Tier, one Draw Bucket each", async () => {
  const results = await compileMaterialPasses(navigator.gpu, [toonShadingModel]);

  expect(results.filter((r) => r.status !== "ready")).toEqual([]);
  const t0 = results.filter((r) => r.tier === "T0").map((r) => r.drawBucket);
  expect(t0.filter((key) => key.includes("icicle.toon")).sort()).toEqual([
    "icicle.opaque/icicle.toon/mask",
    "icicle.opaque/icicle.toon/mask,doubleSided",
    "icicle.opaque/icicle.toon/opaque",
    "icicle.opaque/icicle.toon/opaque,doubleSided",
    "icicle.prepass/icicle.toon/mask",
    "icicle.prepass/icicle.toon/mask,doubleSided",
    "icicle.shadow/icicle.toon/mask",
    "icicle.shadow/icicle.toon/mask,doubleSided",
  ]);
});
