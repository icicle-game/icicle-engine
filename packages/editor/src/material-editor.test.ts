import type { InspectionMethods, JsonObject, Optional } from "@icicle-engine/core/protocol-client";
import { afterEach, expect, test } from "vitest";
import type { Session } from "./app-sessions.ts";
import { materialEditor, switchShadingModel } from "./material-editor.ts";
import { materialApp as open, red, stopMaterialApps } from "./test/material-app.ts";

afterEach(stopMaterialApps);

type Info = InspectionMethods["asset.info"]["result"];
const info = (s: Session): Promise<Info> =>
  s.client.call("asset.info", { ref: "icicle.material:m.imaterial" });
/** The JSON the preview image shows. */
const previewed = (url: Optional<string>) =>
  url === undefined ? undefined : JSON.parse(atob(url.slice(url.indexOf(",") + 1)));

test("opening a Material reads its file, then requests its Asset, and shows its preview", async () => {
  const { session, calls } = await open();
  const editor = materialEditor("m.imaterial", { edit: session, others: () => [] });
  await expect.poll(() => editor.preview()).toBeDefined();
  expect(editor.doc()).toEqual(red);
  const methods = calls.map((c) => c.method);
  expect(methods.indexOf("asset.read")).toBeLessThan(methods.indexOf("asset.load"));
  expect(previewed(editor.preview())).toEqual(red);
  await editor.close();
});

const tick = (ms = 2) => new Promise((resolve) => setTimeout(resolve, ms));
const tinted = (g: number) => ({ ...red, params: { baseColorFactor: [1, g, 0, 1] } });

/** An editor of `m.imaterial`, once it shows its first preview. */
async function opened(session: Session, others: () => Session[] = () => []) {
  const editor = materialEditor("m.imaterial", { edit: session, others });
  await expect.poll(() => editor.preview()).toBeDefined();
  return editor;
}

test("a drag's edits preview one at a time, the latest last, and only its commit writes the file", async () => {
  const { session, called, mostInFlight, early } = await open();
  const editor = await opened(session);
  // Ticks faster than Steps, and some within one.
  for (let i = 1; i <= 10; i++) {
    editor.edit(tinted(i / 10));
    if (i % 3 === 0) await tick();
  }
  await expect.poll(() => previewed(editor.preview())).toEqual(tinted(1));
  const previews = called("asset.preview");
  expect(previews.length).toBeGreaterThan(0);
  expect(previews.length).toBeLessThanOrEqual(10);
  expect(previews.at(-1)?.params.json).toEqual(tinted(1));
  expect(mostInFlight()).toBe(1);
  expect(early()).toBe(0);
  expect(called("asset.write")).toEqual([]);
  expect(await info(session)).toMatchObject({ previewed: true });
  await editor.commit();
  expect(called("asset.write")).toEqual([
    { method: "asset.write", params: { path: "m.imaterial", json: tinted(1) } },
  ]);
  expect((await info(session)).previewed).toBeUndefined();
  expect((await session.client.call("asset.read", { path: "m.imaterial" })).json).toEqual(
    tinted(1),
  );
  await editor.close();
});

test("undo writes the document before the last commit back to the file, and redo the one after", async () => {
  const { session, called } = await open();
  const editor = await opened(session);
  editor.edit(tinted(0.5));
  await editor.commit();
  expect(editor.undoable()).toBe(true);
  await editor.undo();
  expect(called("asset.write").at(-1)?.params.json).toEqual(red);
  expect(editor.doc()).toEqual(red);
  expect(editor.undoable()).toBe(false);
  expect(editor.redoable()).toBe(true);
  await editor.redo();
  expect(called("asset.write").at(-1)?.params.json).toEqual(tinted(0.5));
  expect(editor.doc()).toEqual(tinted(0.5));
  await editor.close();
});

test("a file's history outlasts its editor, made again for the same file", async () => {
  const { session } = await open();
  const first = await opened(session);
  first.edit(tinted(0.5));
  await first.close();
  const again = await opened(session);
  expect(again.doc()).toEqual(tinted(0.5));
  expect(again.undoable()).toBe(true);
  await again.close();
});

test("another writer's change to the file replaces the doc and clears its history; the editor's own does not", async () => {
  const { session } = await open();
  const editor = await opened(session);
  editor.edit(tinted(0.5));
  await editor.commit();
  // The file change of the editor's own write is heard and passed over.
  await tick(50);
  expect(editor.undoable()).toBe(true);
  const agent = { ...red, params: { baseColorFactor: [0, 0, 1, 1] } };
  await session.client.call("asset.write", { path: "m.imaterial", json: agent });
  await expect.poll(() => editor.doc()).toEqual(agent);
  expect(editor.undoable()).toBe(false);
  await editor.close();
});

test("an edit previews in the other Apps that requested the Material, not in those that did not", async () => {
  const edit = await open();
  const play = await open();
  const idle = await open();
  await play.client.call("asset.load", { ref: "icicle.material:m.imaterial" });
  const editor = await opened(edit.session, () => [play.session, idle.session]);
  editor.edit(tinted(0.5));
  await expect.poll(() => play.called("asset.preview").length).toBe(1);
  expect(play.called("asset.preview")[0]?.params.json).toEqual(tinted(0.5));
  expect(idle.called("asset.preview")).toEqual([]);
  await editor.close();
});

test("a param asset.preview refuses shows as an issue at its path, and the next good edit clears it", async () => {
  const { session } = await open();
  const editor = await opened(session);
  editor.edit({ ...red, params: { bad: 1 } });
  await expect.poll(() => editor.issues()).toEqual([{ path: "params.bad", message: "is bad" }]);
  editor.edit(tinted(0.5));
  await expect.poll(() => editor.issues()).toEqual([]);
  await editor.close();
});

test("closing releases the Material the editor requested, and keeps one requested before", async () => {
  const { session, called } = await open();
  const editor = await opened(session);
  await editor.close();
  expect(called("asset.release")).toEqual([
    { method: "asset.release", params: { ref: "icicle.material:m.imaterial", cascade: true } },
  ]);
  const kept = await open();
  await kept.client.call("asset.load", { ref: "icicle.material:m.imaterial" });
  await (await opened(kept.session)).close();
  expect(kept.called("asset.release")).toEqual([]);
});

test("a file that cannot be read shows why, and no doc", async () => {
  const { session } = await open({ "m.imaterial": "shadingModel = " });
  const editor = materialEditor("m.imaterial", { edit: session, others: () => [] });
  await expect.poll(() => editor.error()).toMatch(/m\.imaterial/);
  expect(editor.doc()).toBeUndefined();
  await editor.close();
});

/** A Material JSON Schema of `id` with these params, Render State values and switches. */
const model = (
  id: string,
  params: JsonObject,
  alphaModes: string[],
  switches: string[],
): JsonObject => ({
  type: "object",
  properties: {
    shadingModel: { const: id },
    params: { type: "object", properties: params },
    renderState: {
      type: "object",
      properties: { alphaMode: { enum: alphaModes }, doubleSided: { type: "boolean" } },
    },
    switches: {
      type: "object",
      properties: Object.fromEntries(switches.map((s) => [s, { type: "boolean" }])),
    },
  },
});
const color4 = { type: "array", minItems: 4, maxItems: 4, items: { type: "number" } };
const tex = { type: ["string", "null"], pattern: "^icicle\\.(texture|image):" };

test("switching the Shading Model keeps the params stored alike, allowed Render State and same-named switches", () => {
  const pbr = model(
    "icicle.pbr@1",
    { baseColorFactor: color4, baseColorTexture: tex, metallicFactor: { type: "number" } },
    ["opaque", "mask"],
    ["unlit", "shared"],
  );
  const toon = model(
    "icicle.toon@1",
    {
      baseColorFactor: color4,
      baseColorTexture: tex,
      metallicFactor: { type: "array", minItems: 3, maxItems: 3 },
    },
    ["opaque"],
    ["rim", "shared"],
  );
  const doc = {
    shadingModel: "icicle.pbr@1",
    params: {
      baseColorFactor: [1, 0, 0, 1],
      baseColorTexture: "icicle.texture:a.png",
      metallicFactor: 0.5,
      roughnessFactor: 0.2,
    },
    renderState: { alphaMode: "mask", doubleSided: true },
    switches: { unlit: true, shared: true },
  };
  expect(switchShadingModel(doc, pbr, toon)).toEqual({
    shadingModel: "icicle.toon@1",
    params: { baseColorFactor: [1, 0, 0, 1], baseColorTexture: "icicle.texture:a.png" },
    renderState: { doubleSided: true },
    switches: { shared: true },
  });
});
