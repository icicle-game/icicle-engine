import {
  AnimationClipKind,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  SceneAssetKind,
  serveInspection,
  TransformPlugin,
  VrmKind,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { RenderAssetsPlugin } from "@icicle-engine/render";
import { expect, test } from "vitest";
import { kindLook } from "../packages/editor/src/assets/looks.ts";
import { enUS } from "../packages/editor/src/i18n/en-US/index.ts";
import { zhCN } from "../packages/editor/src/i18n/zh-CN/index.ts";

test("every Asset Kind of the engine, and every Importer of several, is shown with a name, an icon and a hue the Editor has", async () => {
  const app = createApp({
    plugins: [
      InspectionPlugin,
      TransformPlugin,
      RenderAssetsPlugin,
      ImportersPlugin,
      definePlugin({ name: "icicle.kinds", register: [AnimationClipKind, VrmKind] }),
    ],
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { kinds } = await client.call("asset.kinds");
  const { importers } = await client.call("asset.importers");
  await app.dispose();
  const shown = [...kinds, ...importers.filter((i) => i.produces.length > 1)];
  expect(shown.map((k) => k.id)).toEqual(
    expect.arrayContaining([SceneAssetKind.id, "icicle.material", "icicle.gltf"]),
  );
  for (const { id, look } of shown) {
    const type = kindLook(id, look);
    expect([id, type.icon], id).not.toContain("file");
    expect([id, type.hue], id).not.toContain("other");
    expect(type.own, id).toBe(false);
    expect(type.label(enUS), id).toBe(look?.label);
    expect(type.label(zhCN), id).not.toBe("");
  }
});
