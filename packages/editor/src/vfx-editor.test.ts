import { afterEach, expect, test } from "vitest";
import { stopVfxApps, vfxTestApp } from "./test/vfx-app.ts";
import { vfxEditor, vfxPreview, vfxWorkspaceOf } from "./vfx-editor.ts";
import { updateEmitter } from "./vfx-graph.ts";

afterEach(stopVfxApps);

test("vfxEditor loads a .ivfx file, previews edits via asset.preview, saves via asset.write, and supports undo/redo", async () => {
  const env = await vfxTestApp();
  const editor = vfxEditor("vfx/fire.ivfx", { edit: env.session, others: () => [] });
  await expect.poll(() => editor.doc()).toBeDefined();
  expect(editor.dirty()).toBe(false);
  expect(editor.doc()?.emitters[0]?.spawn.rate).toBe(10);

  const current = editor.doc();
  if (!current) throw new Error("Expected loaded VFX doc");
  const edited = updateEmitter(current, 0, (em) => ({
    ...em,
    spawn: { ...em.spawn, rate: 45 },
  }));
  editor.edit(edited);
  expect(editor.dirty()).toBe(true);
  await expect.poll(() => env.called("asset.preview").length).toBeGreaterThan(0);
  expect(env.called("asset.write")).toEqual([]);

  await editor.commit();
  expect(editor.dirty()).toBe(false);
  expect(env.called("asset.write")).toHaveLength(1);
  expect(editor.undoable()).toBe(true);

  await editor.undo();
  expect(editor.doc()?.emitters[0]?.spawn.rate).toBe(10);
  expect(editor.redoable()).toBe(true);

  await editor.redo();
  expect(editor.doc()?.emitters[0]?.spawn.rate).toBe(45);
  await editor.close();
});

test("vfxEditor reports validation issues from asset.preview and clears them on valid edit", async () => {
  const env = await vfxTestApp();
  const editor = vfxEditor("vfx/fire.ivfx", { edit: env.session, others: () => [] });
  await expect.poll(() => editor.doc()).toBeDefined();

  const loaded = editor.doc();
  if (!loaded) throw new Error("Expected loaded VFX doc");
  const invalid = updateEmitter(loaded, 0, (em) => ({ ...em, capacity: 0 }));
  editor.edit(invalid);
  await expect
    .poll(() => editor.issues())
    .toEqual([{ path: "emitters[0].capacity", message: "must be at least 1" }]);

  const valid = updateEmitter(loaded, 0, (em) => ({ ...em, capacity: 512 }));
  editor.edit(valid);
  await expect.poll(() => editor.issues()).toEqual([]);
  await editor.close();
});

test("vfxWorkspaceOf persists open path and clears stale bound entity when switching files", async () => {
  const env = await vfxTestApp();
  const ws = vfxWorkspaceOf(env.session);
  expect(ws.openPath()).toBeUndefined();
  ws.open("vfx/fire.ivfx", 7);
  expect(vfxWorkspaceOf(env.session).openPath()).toBe("vfx/fire.ivfx");
  expect(vfxWorkspaceOf(env.session).boundEntity()).toBe(7);

  // Re-opening the same file without entity keeps the binding; opening another clears it.
  ws.open("vfx/fire.ivfx");
  expect(ws.boundEntity()).toBe(7);
  ws.open("vfx/smoke.ivfx");
  expect(ws.openPath()).toBe("vfx/smoke.ivfx");
  expect(ws.boundEntity()).toBeUndefined();
});

test("vfxPreview drives particles.preview without double-advancing time, triggers redraw on burst, and clears preview on dispose", async () => {
  const env = await vfxTestApp();
  const ws = vfxWorkspaceOf(env.session);
  ws.open("vfx/fire.ivfx", 1);
  const preview = vfxPreview(
    env.session,
    () => ws.openPath(),
    () => ws.boundEntity(),
  );

  await preview.refreshStats();
  expect(preview.stats()?.details[0]?.emitters[0]?.alive).toBe(42);

  await preview.scrub(0.75);
  expect(preview.time()).toBe(0.75);
  expect(env.called("particles.preview").at(-1)?.params).toMatchObject({ entity: 1, time: 0.75 });

  await preview.play();
  const playCall = env.called("particles.preview").at(-1)?.params;
  expect(playCall).toEqual({ entity: 1, playing: true });
  expect(preview.time()).toBeGreaterThan(0.75);
  await preview.pause();

  const previewsBeforeBurst = env.called("particles.preview").length;
  await preview.burst(0, 20);
  expect(env.called("particles.burst").at(-1)?.params).toEqual({
    entity: 1,
    emitter: 0,
    count: 20,
  });
  expect(env.called("particles.preview").length).toBeGreaterThan(previewsBeforeBurst);

  await preview.reset();
  expect(preview.time()).toBe(0);
  expect(env.called("particles.preview").at(-1)?.params).toMatchObject({ entity: 1, reset: true });

  preview.dispose();
  await expect
    .poll(() => env.called("particles.preview").at(-1)?.params)
    .toEqual({
      playing: false,
    });
});
