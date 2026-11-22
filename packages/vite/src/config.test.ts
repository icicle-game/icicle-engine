import { resolveConfig } from "vite";
import { expect, test } from "vitest";
import { icicle } from "./index.ts";

test("the dev server serves jolt-physics as it is, not pre-bundled, so it finds its Wasm and pthread script beside itself", async () => {
  const config = await resolveConfig({ configFile: false, plugins: [icicle()] }, "serve");
  expect(config.optimizeDeps.exclude).toContain("jolt-physics");
});
