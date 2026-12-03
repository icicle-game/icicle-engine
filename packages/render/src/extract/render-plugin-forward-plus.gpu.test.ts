import {
  type App,
  createApp,
  createInspectionClient,
  definePlugin,
  drive,
  type Entity,
  f32,
  InspectionPlugin,
  memoryAssetSource,
  type Optional,
  type Plugin,
  SceneId,
  serveInspection,
  stopDriver,
  Transform,
  tomlText,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { defineShadingModel } from "../materials/shading-model.ts";
import { type BakedMesh, encodeBakedMesh } from "../pools/baked-mesh.ts";
import { decode } from "../test/decode.ts";
import { sphere } from "../test/forward-plus-scene.ts";
import { camera3d } from "./camera.ts";
import { ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import { MeshExtract, type MeshExtractTarget, MeshRenderer } from "./mesh-renderer.ts";
import { Renderer } from "./renderer.ts";
import { ToonPlugin } from "./toon-plugin.ts";
import { VisibilityBufferPlugin } from "./visibility-buffer-plugin.ts";

/** A 2 m square in the XY plane facing +Z, one Cluster of two triangles, in a glowing PBR Material. */
const square: BakedMesh = {
  bounds: new Float32Array([-1, -1, 0, 1, 1, 0]),
  sections: [{ material: "icicle.material:grey.material", firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 4, 2]),
  clusterBounds: new Float32Array(8),
  clusterVertices: new Uint32Array([0, 1, 2, 3]),
  clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
  positions: new Float32Array([-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0]),
  normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
  attributes: new Uint32Array(12),
};

/** A third-party Shading Model whose `surface` returns the wrong type, so it never compiles. */
const broken = defineShadingModel({
  id: "acme.broken",
  version: 1,
  shader: {
    library: {
      name: "acme",
      edition: "2026_pre",
      modules: {
        "./broken.wesl": `
import acme_broken_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { color: vec3f }
fn surface(p: Params, i: SurfaceInput) -> Surface { return vec3f(p.level); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return s.color; }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(lit, 1.0); }
`,
      },
    },
    module: "acme::broken",
  },
  schema: { level: f32 },
});

/**
 * A `size`-pixel square App of forward+ with MeshRenderers of the square: `crate` at the origin and
 * `barrel` 10 m along +X. It also reads a Material of the broken Shading Model.
 */
async function start(size = 8, requires: readonly Plugin[] = [ForwardPlusPlugin]) {
  const Scene = definePlugin({
    name: "acme",
    requires,
    register: [
      memoryAssetSource("acme.files", {
        "square.mesh": encodeBakedMesh(square),
        "grey.material": tomlText({
          shadingModel: "icicle.pbr@1",
          params: { emissiveFactor: [1, 1, 1] },
        }),
        "broken.material": tomlText({ shadingModel: "acme.broken@1" }),
      }),
      broken,
    ],
  });
  const app: App = createApp({
    plugins: [InspectionPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async () => {},
    },
    configure: { "icicle.render": { width: size, height: size } },
  });
  await app.start();
  const { world } = app;
  const mesh = app.assets.load("icicle.mesh:square.mesh");
  const place = (name: string, x: number): Entity =>
    world.spawn([MeshRenderer, { mesh }], [Transform, { translation: [x, 0, 0] }], [SceneId, name]);
  const crate = place("crate", 0);
  const barrel = place("barrel", 10);
  const client = createInspectionClient(serveInspection(app));
  /** Steps once the Assets load; the App then stays paused. */
  const render = async () => {
    await app.assets.settled();
    app.step(1 / 60);
  };
  return { app, mesh, crate, barrel, render, client };
}

test("render.pick on a forward+ frame returns the Entity whose Instance Pool slot the prepass wrote", async () => {
  const { app, crate, render, client } = await start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();

  expect(await client.call("render.pick", { x: 4, y: 4 })).toMatchObject({
    entity: crate,
    sceneId: "crate",
  });
  expect(await client.call("render.pick", { x: 0, y: 0 })).toBeNull();
  await app.dispose();
});

test("render.pick_rect on a forward+ frame lists the Entities the prepass wrote in the rectangle", async () => {
  const { app, crate, barrel, render, client } = await start();
  // A small square in front of the crate's middle.
  app.world.insert(barrel, Transform, { translation: [0, 0, 1], scale: [0.2, 0.2, 0.2] });
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();

  const rect = (x: number, width: number) =>
    client.call("render.pick_rect", { window: "main", x, y: 0, width, height: 8 });
  expect(await rect(0, 8)).toEqual({
    entities: [
      { entity: crate, sceneId: "crate" },
      { entity: barrel, sceneId: "barrel" },
    ],
  });
  expect(await rect(0, 1)).toEqual({ entities: [] });
  await app.dispose();
});

/** Each square laid flat at y = 0 facing up, 1 m across, seen from 2 m up and 5 m back on +Z. */
async function flat() {
  const scene = await start(9);
  const { world } = scene.app;
  const down = Math.atan2(2, 5);
  const level: [number, number, number, number] = [-Math.SQRT1_2, 0, 0, Math.SQRT1_2];
  for (const [e, x] of [
    [scene.crate, 0],
    [scene.barrel, 10],
  ] as const) {
    world.insert(e, Transform, { translation: [x, 0, 0], rotation: level, scale: [0.5, 0.5, 0.5] });
  }
  const looking = (
    x: number,
  ): { translation: [number, number, number]; rotation: [number, number, number, number] } => ({
    translation: [x, 2, 5],
    rotation: [-Math.sin(down / 2), 0, 0, Math.cos(down / 2)],
  });
  return { ...scene, looking };
}

test("render.pick on a forward+ frame also returns the world-space point of the surface hit", async () => {
  const { app, crate, render, client, looking } = await flat();
  app.world.spawn(...camera3d(), [Transform, looking(0)]);
  await render();

  const hit = await client.call("render.pick", { x: 4, y: 4 });
  expect(hit).toMatchObject({ entity: crate, sceneId: "crate" });
  expect(Math.hypot(...(hit?.point ?? [1, 1, 1]))).toBeLessThan(0.05);
  expect(await client.call("render.pick", { x: 0, y: 0 })).toBeNull();
  await app.dispose();
});

test("render.pick with window or view takes the point from that View", async () => {
  const { app, barrel, render, client, looking } = await flat();
  app.world.spawn(...camera3d(), [Transform, looking(0)]);
  await client.call("render.add_window", { window: "side" });
  await client.call("render.set_view_override", {
    window: "side",
    override: {
      transform: looking(10),
      projection: { kind: "perspective", fovY: Math.PI / 4, near: 0.1, far: 100 },
    },
  });
  await render();
  const { views } = await client.call("render.view_info", {});
  const side = views.find((v) => v.window === "side");

  for (const params of [{ window: "side" }, { view: side?.id }]) {
    const hit = await client.call("render.pick", { x: 4, y: 4, ...params });
    expect(hit).toMatchObject({ entity: barrel, sceneId: "barrel" });
    const [x = 0, y = 0, z = 0] = hit?.point ?? [];
    expect(Math.hypot(x - 10, y, z)).toBeLessThan(0.05);
  }
  await app.dispose();
});

test("after render.set_view_override, screenshot and pick see the overridden View while the World Hash holds", async () => {
  const { app, barrel, render, client } = await start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();
  const hash = worldHash(app.world).hash;
  const before = await client.call("render.screenshot", {});

  await client.call("render.set_view_override", {
    override: {
      transform: { translation: [10, 0, 6], rotation: [0, 0, 0, 1] },
      projection: { kind: "perspective", fovY: Math.PI / 4, near: 0.1, far: 100 },
    },
  });

  // From twice as far, the barrel fills less of the frame than the crate did.
  const after = await client.call("render.screenshot", {});
  expect([before.likelyBlank, after.likelyBlank]).toEqual([false, false]);
  expect(after.pixelHash).not.toBe(before.pixelHash);
  expect(await client.call("render.pick", { x: 4, y: 4 })).toMatchObject({
    entity: barrel,
    sceneId: "barrel",
  });
  expect(worldHash(app.world).hash).toBe(hash);
  await app.dispose();
});

test("with no Camera, render.set_view_override renders a View of the default 3D Render Path", async () => {
  const { app, crate, render, client } = await start();
  await client.call("render.set_view_override", {
    override: {
      transform: { translation: [0, 0, 3], rotation: [0, 0, 0, 1] },
      projection: { kind: "perspective", near: 0.1, far: 100 },
    },
  });
  await render();

  expect((await client.call("render.view_info", {})).views).toMatchObject([
    { camera: null, target: "window", path: "icicle.forwardPlus", viewport: [0, 0, 8, 8] },
  ]);
  expect(await client.call("render.pick", { x: 4, y: 4 })).toMatchObject({
    entity: crate,
    sceneId: "crate",
  });
  await app.dispose();
});

test("render.graph_snapshot counts each Draw Bucket's draws and says why a Shading Model's pipeline failed", async () => {
  const { app, mesh, render, client } = await start();
  const material = app.assets.load("icicle.material:broken.material");
  app.world.spawn([MeshRenderer, { mesh, material }], [Transform, { translation: [0.5, 0, -1] }]);
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();
  // The Graph Snapshot counts the Step's own draws, so that Step runs once its pipelines are ready.
  await client.call("render.ready");
  app.step(1 / 60);

  const { passes, pipelines } = await client.call("render.graph_snapshot");
  const buckets = (feature: string) => passes.find((p) => p.feature === feature)?.drawBuckets;
  expect(buckets("icicle.prepass")).toEqual({ "icicle.prepass/icicle.positionOnly/opaque": 1 });
  // A failed opaque Draw Bucket still draws, in the error color.
  expect(buckets("icicle.opaque")).toEqual({
    "icicle.opaque/icicle.pbr/opaque": 1,
    "icicle.opaque/acme.broken/opaque": 1,
  });
  const [key, state] =
    Object.entries(pipelines).find(([k]) => k.startsWith("icicle.opaque/acme.broken/")) ?? [];
  expect(key).toMatch(/^icicle\.opaque\/acme\.broken\/opaque\/T\d$/);
  expect(state).toEqual({
    status: "failed",
    diagnostics: [expect.objectContaining({ module: "acme::broken", line: 5 })],
  });
  expect(pipelines[key?.replace("acme.broken", "icicle.pbr") ?? ""]).toEqual({ status: "ready" });
  await app.dispose();
});

test("render.screenshot of a paused frame whose pipeline fails still returns, naming the pipeline and why it failed", async () => {
  const { app, mesh, render, client } = await start();
  const material = app.assets.load("icicle.material:broken.material");
  app.world.spawn([MeshRenderer, { mesh, material }], [Transform, { translation: [0.5, 0, -1] }]);
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();

  const { failedPipelines, likelyBlank } = await client.call("render.screenshot", {});
  expect(likelyBlank).toBe(false);
  const entries = Object.entries(failedPipelines ?? {});
  expect(entries).toEqual([
    [
      expect.stringMatching(/^icicle\.opaque\/acme\.broken\/opaque\/T\d$/),
      [expect.objectContaining({ module: "acme::broken", line: 5 })],
    ],
  ]);
  await app.dispose();
});

test("render.screenshot names no failed pipeline when none failed", async () => {
  const { app, render, client } = await start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();

  expect(await client.call("render.screenshot", {})).not.toHaveProperty("failedPipelines");
  await app.dispose();
});

for (const path of ["icicle.forwardPlus", "icicle.visibilityBuffer"]) {
  test(`${path} draws with icicle::frame::time() as the seconds summed over every Step`, async () => {
    const clock = defineShadingModel({
      id: "acme.clock",
      version: 1,
      shader: {
        library: {
          name: "acme_clock",
          edition: "2026_pre",
          modules: {
            "./clock.wesl": `
import acme_clock_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
import icicle::frame::time;
struct Surface { color: vec3f }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(vec3f(time())); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(s.color, 1.0); }
`,
          },
        },
        module: "acme_clock::clock",
      },
      schema: {},
    });
    const material = "icicle.material:clock.material";
    const Scene = definePlugin({
      name: "acme",
      requires: [VisibilityBufferPlugin],
      register: [
        memoryAssetSource("acme.files", {
          "square.mesh": encodeBakedMesh({
            ...square,
            sections: [{ material, firstCluster: 0, clusterCount: 1 }],
          }),
          "clock.material": tomlText({ shadingModel: "acme.clock@1" }),
        }),
        clock,
      ],
    });
    let image: Optional<{ readonly data: Uint8Array }>;
    const app = createApp({
      plugins: [InspectionPlugin, Scene],
      host: {
        sharedMemory: false,
        threads: false,
        canBlock: false,
        coreBudget: 1,
        gpu: navigator.gpu,
        writeImage: async (_path, written) => {
          image = written;
        },
      },
      configure: { "icicle.render": { width: 8, height: 8 } },
    });
    await app.start();
    const mesh = app.assets.load("icicle.mesh:square.mesh");
    app.world.spawn([MeshRenderer, { mesh }], [Transform, {}]);
    app.world.spawn(...camera3d({ path }), [Transform, { translation: [0, 0, 3] }]);
    await app.assets.settled();
    app.step(0.125);
    const client = createInspectionClient(serveInspection(app));
    await client.call("render.ready");
    app.step(0.375);
    await client.call("render.screenshot", {});

    // 0.5 through PBR Neutral sRGB-encodes to 181.
    const center = [...(image?.data ?? [])].slice(4 * (4 * 8 + 4), 4 * (4 * 8 + 4) + 3);
    for (const channel of center) expect(Math.abs(channel - 181)).toBeLessThanOrEqual(2);
    expect(center).toHaveLength(3);
    await app.dispose();
  });
}

test("an object's previous transform is the last rendered Step's, whatever Redraws and Steps rendered nothing moved it to since", async () => {
  const { app, crate, render, client } = await start(8);
  const { world } = app;
  world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  const { instances, session } = world.resource(MeshExtract) as MeshExtractTarget;
  /** Where the crate was along X, in the frame before and in the last one. */
  const moved = async (): Promise<number[]> => {
    const slot = instances.slotsOf(crate)?.first as number;
    const code = /* wgsl */ `
@group(0) @binding(0) var<storage, read> before: array<f32>;
@group(0) @binding(1) var<storage, read> now: array<f32>;
@group(0) @binding(2) var<storage, read_write> out: array<f32>;
@compute @workgroup_size(1) fn main() {
  out[0] = before[${12 * slot + 3}];
  out[1] = now[${28 * slot + 3}];
}
`;
    const buffers = [instances.uploadPrevWorlds(session), instances.upload(session)];
    return decode(session, [], code, buffers, 1, 2);
  };
  const to = (x: number) => world.insert(crate, Transform, { translation: [x, 0, 0] });
  await render();
  to(1);
  app.step(1 / 60);
  expect(await moved()).toEqual([0, 1]);

  to(2);
  app.redraw();
  expect(await moved()).toEqual([0, 2]);
  to(3);
  app.step(1 / 60);
  expect(await moved()).toEqual([1, 3]);

  await client.call("render.set_enabled", { enabled: false });
  for (const x of [4, 5]) {
    to(x);
    app.step(1 / 60);
  }
  await client.call("render.set_enabled", { enabled: true });
  to(6);
  app.step(1 / 60);
  expect(await moved()).toEqual([3, 6]);
  app.step(1 / 60);
  expect(await moved()).toEqual([6, 6]);
  await app.dispose();
});

for (const path of ["icicle.forwardPlus", "icicle.visibilityBuffer"]) {
  test(`${path} frees a View's GPU buffers with its Camera`, async () => {
    const { app, render, client } = await start(8, [VisibilityBufferPlugin]);
    const camera = () =>
      app.world.spawn(...camera3d({ path }), [Transform, { translation: [0, 0, 3] }]);
    const stats = () => app.world.resource(Renderer)?.session.stats();
    let last = camera();
    await render();
    await client.call("render.ready");
    app.step(1 / 60);
    const one = stats();
    for (let i = 0; i < 4; i++) {
      app.world.despawn(last);
      last = camera();
      app.step(1 / 60);
    }
    expect(stats()).toEqual(one);
    await app.dispose();
  });
}

test("render.pick on an outline pixel returns the outlined Entity", async () => {
  const Scene = definePlugin({
    name: "acme",
    requires: [ForwardPlusPlugin, ToonPlugin],
    register: [
      memoryAssetSource("acme.files", {
        "ball.mesh": encodeBakedMesh({
          ...sphere,
          sections: [
            { material: "icicle.material:inked.material", firstCluster: 0, clusterCount: 1 },
          ],
        }),
        "inked.material": tomlText({
          shadingModel: "icicle.toon@1",
          params: { outlineWidthMode: "screenCoordinates", outlineWidthFactor: 0.1 },
        }),
      }),
    ],
  });
  const app = createApp({
    plugins: [InspectionPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
    },
    configure: { "icicle.render": { width: 32, height: 32 } },
  });
  await app.start();
  // A sphere 13 pixels across with an outline 3 pixels wide around it.
  const ball = app.world.spawn(
    [MeshRenderer, { mesh: app.assets.load("icicle.mesh:ball.mesh") }],
    [Transform, { scale: [0.5, 0.5, 0.5] }],
    [SceneId, "ball"],
  );
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  const client = createInspectionClient(serveInspection(app));
  await app.assets.settled();
  app.step(1 / 60);

  expect(await client.call("render.pick", { x: 24, y: 16 })).toMatchObject({
    entity: ball,
    sceneId: "ball",
  });
  expect(await client.call("render.pick", { x: 28, y: 16 })).toBeNull();
  await app.dispose();
});

/**
 * Pauses the App under a Driver whose frames are timers, as a Node Host drives it, once every
 * pipeline its frames request has compiled. Returns how many frames it has rendered so far.
 */
async function pauseDriven(app: App): Promise<() => number> {
  await app.assets.settled();
  app.step(1 / 60);
  await app.world.resource(Renderer)?.session.pipelines.ready();
  app.step(1 / 60);
  drive(app, (frame) => setTimeout(() => frame(performance.now()), 1), { paused: true });
  return () => app.world.resource(Renderer)?.frames ?? 0;
}

/** Lets a timer Driver run its frames for a while. */
const frames = (ms = 100) => new Promise((resolve) => setTimeout(resolve, ms));

test("a paused, driven App redraws after world.mutate_components: render.pick finds the moved Entity where it now is, not stale, without app.step", async () => {
  const { app, client } = await start();
  // From 10 m each pixel is about 1 m, so the 2 m crate covers the middle two columns.
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 10] }]);
  const rendered = await pauseDriven(app);
  const frame = rendered();
  expect(await client.call("render.pick", { x: 4, y: 4 })).toMatchObject({ sceneId: "crate" });
  expect(await client.call("render.pick", { x: 1, y: 4 })).toBeNull();

  await client.call("world.mutate_components", {
    entity: "crate",
    components: { "icicle.Transform": { translation: [-3, 0, 0] } },
  });
  await expect.poll(rendered, { timeout: 20_000 }).toBe(frame + 1);

  expect(await client.call("render.pick", { x: 1, y: 4 })).toMatchObject({ sceneId: "crate" });
  expect(await client.call("render.pick", { x: 4, y: 4 })).toBeNull();
  stopDriver(app);
  await app.dispose();
});

test("a paused, driven App redraws once after render.set_highlight and once more when the Highlight's pipelines have compiled, then stops", async () => {
  const { app, crate, client } = await start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  const rendered = await pauseDriven(app);
  const frame = rendered();
  await frames();
  expect(rendered()).toBe(frame);

  await client.call("render.set_highlight", { entities: [crate] });
  await expect.poll(rendered, { timeout: 20_000 }).toBe(frame + 2);
  await frames();
  expect(rendered()).toBe(frame + 2);
  stopDriver(app);
  await app.dispose();
});

test("a paused, driven App redraws after render.set_view_override: render.view_info reports the new View, the World Hash holds", async () => {
  const { app, client } = await start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  const rendered = await pauseDriven(app);
  const frame = rendered();
  const hash = worldHash(app.world).hash;

  await client.call("render.set_view_override", {
    override: {
      transform: { translation: [10, 0, 6], rotation: [0, 0, 0, 1] },
      projection: { kind: "perspective", fovY: Math.PI / 4, near: 0.1, far: 100 },
    },
  });
  await expect.poll(rendered, { timeout: 20_000 }).toBe(frame + 1);

  const [view] = (await client.call("render.view_info", {})).views;
  // The view matrix moves the eye at (10, 0, 6) to the origin.
  expect(view?.view.slice(12, 15)).toEqual([-10, 0, -6]);
  expect(worldHash(app.world).hash).toBe(hash);
  stopDriver(app);
  await app.dispose();
});

test("render.cluster_stats, render.paths, and render.view_info enabled report live GPU state", async () => {
  const { app, client } = await start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  app.step(1 / 60);

  const stats = await client.call("render.cluster_stats", {});
  expect(stats.path).toBe("icicle.forwardPlus");
  expect(stats.candidateClusters).toBeGreaterThanOrEqual(0);
  expect(Array.isArray(stats.lodDistribution)).toBe(true);

  const paths = await client.call("render.paths", {});
  expect(paths.paths.some((p) => p.id === "icicle.forwardPlus")).toBe(true);
  expect(paths.features.length).toBeGreaterThan(0);

  expect((await client.call("render.view_info", {})).enabled).toBe(true);
  await client.call("render.set_enabled", { enabled: false });
  expect((await client.call("render.view_info", {})).enabled).toBe(false);
  await app.dispose();
});
