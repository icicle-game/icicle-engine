import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
} from "@icicle-engine/core";
import { decodePng, nodeHost } from "@icicle-engine/host-node";
import { expect, test } from "vitest";
import Game from "./relay-page/game-render.ts";

const orange = [255, 128, 0, 255];
const dark = [0, 0, 0, 0];

async function shoot(width: number, height: number, params: { inline?: "preview" }) {
  const root = await mkdtemp(join(tmpdir(), "icicle-preview-"));
  const app = createApp({
    plugins: [InspectionPlugin, Game],
    host: nodeHost({ root }),
    configure: { "icicle.render": { width, height } },
  });
  await app.start();
  app.step(1 / 60);
  const shot = await createInspectionClient(serveInspection(app)).call("render.screenshot", {
    path: "shot.png",
    ...params,
  });
  const file = decodePng(await readFile(join(root, "shot.png")));
  await app.dispose();
  await rm(root, { recursive: true });
  return { shot, file };
}

const previewOf = (base64: string) =>
  decodePng(Uint8Array.from(atob(base64), (c) => c.charCodeAt(0)));

test('render.screenshot with inline "preview" also returns the frame as a base64 PNG, scaled down to fit 256 pixels', async () => {
  const { shot, file } = await shoot(512, 256, { inline: "preview" });
  expect(file).toMatchObject({ width: 512, height: 256 });
  expect(shot.preview).toMatchObject({ width: 256, height: 128 });
  const preview = previewOf(shot.preview?.base64 ?? "");
  expect(preview).toMatchObject({ width: 256, height: 128 });
  // The left half of the frame is orange, so is the left half of each preview row.
  const row = [...Array(128).fill(orange), ...Array(128).fill(dark)].flat();
  for (let y = 0; y < 128; y++) {
    expect([...preview.data.subarray(y * 1024, (y + 1) * 1024)]).toEqual(row);
  }
});

test("rpc.discover gives the preview's size limit in render.screenshot's result schema", async () => {
  const app = createApp({ plugins: [InspectionPlugin, Game] });
  const { methods } = await createInspectionClient(serveInspection(app)).call("rpc.discover");
  const screenshot = methods.find((m) => m.name === "render.screenshot");
  const side = { type: "integer", minimum: 1, maximum: 256 };
  expect(screenshot?.result.schema).toMatchObject({
    properties: { preview: { properties: { width: side, height: side } } },
  });
});

test("a frame within 256 pixels previews at its own size, and without inline there is no preview", async () => {
  const small = await shoot(8, 4, { inline: "preview" });
  const preview = previewOf(small.shot.preview?.base64 ?? "");
  expect(preview).toEqual(small.file);
  expect((await shoot(8, 4, {})).shot).not.toHaveProperty("preview");
});
