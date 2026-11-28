import {
  type App,
  asset,
  createApp,
  createInspectionClient,
  defineAssetKind,
  defineComponent,
  defineMethod,
  definePlugin,
  drive,
  type InspectionClient,
  InspectionPlugin,
  type JsonObject,
  memoryAssetSource,
  type Optional,
  parseDocument,
  schema,
  serveInspection,
  stopDriver,
  tomlText,
} from "@icicle-engine/core";
import { afterEach, expect, test } from "vitest";
import type { Session } from "./app-sessions.ts";
import { entityTree } from "./entity-tree.ts";
import { inspector } from "./inspector.ts";
import { vfxEditor, vfxPreview, vfxWorkspaceOf } from "./vfx-editor.ts";
import { defaultVfxDoc, serializeVfxDoc, updateEmitter } from "./vfx-graph.ts";

const stops: (() => void)[] = [];
afterEach(() => {
  for (const stop of stops.splice(0)) stop();
});

const ParticleSystem = defineComponent("icicle.ParticleSystem", {
  effect: asset("icicle.vfx"),
});

const vfxKind = defineAssetKind<JsonObject>({
  id: "icicle.vfx",
  extensions: [".ivfx"],
  decode(bytes) {
    const json = parseDocument(new TextDecoder().decode(bytes)) as JsonObject;
    const emitters = json.emitters as Optional<JsonObject[]>;
    if (!Array.isArray(emitters) || emitters.length === 0) {
      throw Object.assign(new Error("emitters: must be non-empty"), {
        issues: [{ path: "emitters", message: "must be non-empty" }],
      });
    }
    for (let i = 0; i < emitters.length; i++) {
      const cap = emitters[i]?.capacity;
      if (typeof cap === "number" && cap < 1) {
        throw Object.assign(new Error(`emitters[${i}].capacity: must be at least 1`), {
          issues: [{ path: `emitters[${i}].capacity`, message: "must be at least 1" }],
        });
      }
    }
    return json;
  },
  author: (json) => new TextEncoder().encode(tomlText(json as JsonObject)),
});

interface Call {
  readonly method: string;
  readonly params: Record<string, unknown>;
}

async function vfxTestApp(
  files: Record<string, string> = { "vfx/fire.ivfx": tomlText(serializeVfxDoc(defaultVfxDoc())) },
) {
  const previewState = { active: false, entity: null as number | null, time: 0, playing: false };
  const previewMethod = defineMethod({
    id: "particles.preview",
    summary: "Preview particles",
    effect: "control",
    params: schema.object({
      entity: schema.optional(schema.union(schema.integer(), schema.string())),
      time: schema.optional(schema.number()),
      playing: schema.optional(schema.boolean()),
      reset: schema.optional(schema.boolean()),
    }),
    result: schema.raw<unknown>({}),
    handle(p) {
      if (typeof p.entity === "number") previewState.entity = p.entity;
      if (p.reset) previewState.time = 0;
      if (p.time !== undefined) previewState.time = p.time;
      if (p.playing !== undefined) previewState.playing = p.playing;
      previewState.active = previewState.entity !== null;
      return { ...previewState };
    },
  });
  const burstMethod = defineMethod({
    id: "particles.burst",
    summary: "Burst particles",
    effect: "write",
    params: schema.object({
      entity: schema.union(schema.integer(), schema.string()),
      emitter: schema.optional(schema.union(schema.string(), schema.integer())),
      count: schema.integer(),
    }),
    result: schema.raw<unknown>({}),
    handle({ count }) {
      return { queued: count };
    },
  });
  const statsMethod = defineMethod({
    id: "particles.stats",
    summary: "Particle stats",
    effect: "read",
    params: schema.object({
      entity: schema.optional(schema.union(schema.integer(), schema.string())),
      readback: schema.optional(schema.boolean()),
    }),
    result: schema.raw<unknown>({}),
    handle() {
      return {
        systems: 1,
        emitters: 1,
        totalCapacity: 256,
        spawnedLastStep: 10,
        gpuBytes: 16384,
        forceFields: 0,
        details: [
          {
            entity: 1,
            sceneId: "fire",
            effect: "icicle.vfx:vfx/fire.ivfx",
            playing: previewState.playing,
            time: previewState.time,
            emitters: [
              {
                name: "emitter_0",
                capacity: 256,
                spawnedLastStep: 10,
                alive: 42,
                renderMode: "billboard",
                collisionMode: "none",
              },
            ],
          },
        ],
      };
    },
  });

  const plugin = definePlugin({
    name: "icicle.test_vfx",
    register: [
      vfxKind,
      ParticleSystem,
      memoryAssetSource("icicle.test_vfx_files", files),
      previewMethod,
      burstMethod,
      statsMethod,
    ],
  });
  const app: App = createApp({ plugins: [InspectionPlugin, plugin] });
  await app.start();
  drive(app, (step) => setTimeout(() => step(performance.now()), 1));
  stops.push(() => stopDriver(app));

  const listeners = new Map<number, (result: unknown) => void>();
  const send = serveInspection(app, {
    notify(message) {
      const { params } = JSON.parse(message);
      listeners.get(params.subscription)?.(params.result);
    },
  });
  const calls: Call[] = [];
  const client: InspectionClient = createInspectionClient(async (message) => {
    const { method, params } = JSON.parse(message);
    calls.push({ method, params: params ?? {} });
    return send(message);
  });
  const errors: Error[] = [];
  const tree = entityTree(client);
  const inspect = inspector(client);
  const session = {
    client,
    tree,
    inspect,
    assets: {},
    report: (e: Error) => errors.push(e),
    async subscribe(method: string, listener: (result: unknown) => void) {
      const { subscription } = await client.call("rpc.subscribe", { method });
      listeners.set(subscription, listener);
      return () => listeners.delete(subscription);
    },
  } as unknown as Session;

  return {
    app,
    client,
    session,
    calls,
    errors,
    called: (method: string) => calls.filter((c) => c.method === method),
  };
}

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

test("vfxWorkspaceOf persists open path and bound entity across lookups on the same session", async () => {
  const env = await vfxTestApp();
  const ws = vfxWorkspaceOf(env.session);
  expect(ws.openPath()).toBeUndefined();
  ws.open("vfx/fire.ivfx", 7);
  expect(vfxWorkspaceOf(env.session).openPath()).toBe("vfx/fire.ivfx");
  expect(vfxWorkspaceOf(env.session).boundEntity()).toBe(7);
});

test("vfxPreview drives particles.preview, particles.burst, and particles.stats for a bound entity", async () => {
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

  await preview.burst(0, 20);
  expect(env.called("particles.burst").at(-1)?.params).toEqual({
    entity: 1,
    emitter: 0,
    count: 20,
  });

  await preview.reset();
  expect(preview.time()).toBe(0);
  expect(env.called("particles.preview").at(-1)?.params).toMatchObject({ entity: 1, reset: true });

  preview.dispose();
});
