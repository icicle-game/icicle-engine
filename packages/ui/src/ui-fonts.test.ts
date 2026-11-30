import { readFileSync } from "node:fs";
import {
  createApp,
  createInspectionClient,
  type Host,
  InspectionPlugin,
  RedrawRequest,
  serveInspection,
} from "@icicle-engine/core";
import { RenderPlugins } from "@icicle-engine/render";
import { fontsUrl, loadTextEngine } from "@icicle-engine/text";
import { expect, test } from "vitest";
import { UiPlugin } from "./ui-plugin.ts";

const shade = 0x2591; // ░: in JetBrains Mono, not in the ui chain's Bundled Fonts
const mono = new Uint8Array(readFileSync(new URL("JetBrainsMono.ttf", fontsUrl)));

async function started(host: Partial<Host> = {}) {
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, UiPlugin],
    host: { sharedMemory: false, threads: false, canBlock: false, coreBudget: 1, ...host },
  });
  await app.start();
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("ui.fonts names the Text Engine build, its fonts, Face Instances, atlas and missing code points", async () => {
  const { client } = await started();
  const fonts = await client.call("ui.fonts", {});
  expect(fonts.engine).toEqual({
    freetype: "2.15.0",
    harfbuzz: "15.1.0",
    wasmSha256: "0d07166a9b0438a02866bcd03061323adc9b2db3081b11d76e4040c15bc077bb",
  });
  expect(fonts.faces.map((f) => [f.family, f.source])).toEqual([
    ["Inter", "bundled"],
    ["JetBrains Mono", "bundled"],
    ["Noto Sans SC", "bundled"],
    ["Icicle Icons", "bundled"],
  ]);
  expect(fonts.faces[0]).toMatchObject({
    name: "Inter.ttf",
    sha256: "29160a80ff49ddcab2c97711247e08b1fab27a484a329ce8b813d820dc559031",
    axes: { wght: { min: 100, default: 400, max: 900 } },
  });
  expect(fonts).toMatchObject({
    instances: expect.any(Number),
    atlas: { pages: 0, glyphs: 0, evictions: 0 },
    missing: [],
  });
});

test("an App's UiPlugin looks missing code points up with the Host's fontFallback, then redraws", async () => {
  const { promise: found, resolve: find } = Promise.withResolvers<void>();
  const { app, client } = await started({
    fontFallback: async (cp) => {
      await found;
      return cp === shade
        ? { bytes: mono, index: 0, name: "JetBrains Mono", path: "/sys/mono.ttf" }
        : undefined;
    },
  });
  const engine = await loadTextEngine();
  let redraws = 0;
  app.world.insertResource(RedrawRequest, { request: () => redraws++ });
  engine.layout("░", { family: "ui", size: 12, lineHeight: 16 });
  expect((await client.call("ui.fonts", {})).missing).toEqual([shade]);
  find();
  await engine.settled();
  const fonts = await client.call("ui.fonts", {});
  expect(fonts.missing).toEqual([]);
  expect(fonts.faces.at(-1)).toMatchObject({ source: "system", path: "/sys/mono.ttf" });
  expect(redraws).toBe(1);
});
