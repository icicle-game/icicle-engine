import {
  ChildOf,
  createApp,
  definePlugin,
  defineSystem,
  defineTag,
  type Entity,
  type Optional,
  query,
  Transform,
  type Tuple,
  Update,
  write,
} from "@icicle-engine/core";
import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { InstancePool, type InstanceRecord } from "../pools/instance-pool.ts";
import { readInstances } from "../test/decode.ts";
import { Deformed, MeshExtract, MeshRenderer, MeshRendererPlugin } from "./mesh-renderer.ts";
import { Visibility } from "./visibility.ts";

/** A one-triangle Cluster per Section over three vertices. */
const mesh = (sections: number): MeshData => ({
  bounds: new Float32Array([0, 0, 0, 2, 4, 4]),
  sections: Array.from({ length: sections }, (_, i) => ({ firstCluster: i, clusterCount: 1 })),
  clusters: new Uint32Array(Array.from({ length: sections }, () => [0, 0, 3, 1]).flat()),
  clusterBounds: new Float32Array(8 * sections),
  clusterVertices: new Uint32Array([0, 1, 2]),
  clusterTriangles: new Uint8Array([0, 1, 2]),
  positions: new Float32Array(9),
  normals: new Float32Array(21),
  attributes: new Uint32Array(9),
});

const Red = defineTag("acme.Red");
const Blue = defineTag("acme.Blue");
let moving: Optional<Entity>;
const move = defineSystem({
  id: "acme.move",
  on: Update,
  params: { q: query([write(Transform)]) },
  run({ q }) {
    const row = moving === undefined ? undefined : q.get(moving);
    if (row) row[0].translation = [9, 9, 9];
  },
});
const TestPlugin = definePlugin({
  name: "acme.test",
  requires: [MeshRendererPlugin],
  register: [Red, Blue, move],
});

const at = (x: number): Tuple<number, 12> => [1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0];
const record = (world: number[], firstCluster: number, material: number): InstanceRecord => ({
  world,
  bounds: [1, 2, 2, 3],
  firstCluster,
  clusterCount: 1,
  material,
  flags: 0,
  deformVertexBase: 3,
  staticVertexBase: 3,
  instanceData: 0,
  leafClusterCount: 1,
  sdfId: 0,
});

test("Extract keeps each Entity's slots, reuses freed ones, and uploads only changed Chunks", async () => {
  const session = await createGpuSession(navigator.gpu);
  const geometry = new GeometryPool(session);
  geometry.add(mesh(1));
  // Mesh handle 1 has one Section, 2 has two; Material handle m gives slot 10 * m + Section.
  const meshes = new Map([
    [1, geometry.add(mesh(1))],
    [2, geometry.add(mesh(2))],
  ]);
  const instances = new InstancePool();
  const app = createApp({ plugins: [TestPlugin] });
  await app.start();
  const { world } = app;
  world.insertResource(MeshExtract, {
    session,
    instances,
    resolve(handle, material) {
      const resident = meshes.get(handle);
      return (
        resident && {
          mesh: resident,
          materials: resident.sections.map((_, i) => 10 * material + i),
        }
      );
    },
  });
  const spawn = (handle: number, material: number, x: number, color: typeof Red) =>
    world.spawn(
      [MeshRenderer, { mesh: handle, material }],
      [Transform, { translation: [x, 0, 0] }],
      [color],
    );
  const a = spawn(1, 1, 1, Red);
  const b = spawn(2, 2, 2, Blue);
  const c = spawn(1, 3, 3, Blue);
  const d = spawn(1, 4, 4, Red);
  app.step(0);
  expect([0, 1, 2, 3, 4].map((s) => instances.entityOf(s))).toEqual([a, b, b, c, d]);

  const writes = vi.spyOn(session.device.queue, "writeBuffer");
  const uploaded = () => {
    const bytes = writes.mock.calls.reduce((n, call) => n + (call[2] as Uint32Array).byteLength, 0);
    writes.mockClear();
    return bytes;
  };
  // A still scene uploads nothing, Transform propagation included.
  app.step(0);
  expect(uploaded()).toBe(0);
  // `a` and `d` share a Chunk, so moving `a` uploads both and nothing else.
  moving = a;
  app.step(0);
  moving = undefined;
  expect(uploaded()).toBe(2 * 112);

  world.despawn(b);
  const e = spawn(1, 5, 5, Blue);
  app.step(0);
  expect([0, 1, 2, 3, 4].map((s) => instances.entityOf(s))).toEqual([a, e, undefined, c, d]);

  const freed: InstanceRecord = {
    ...record(Array(12).fill(0), 0, 0),
    bounds: [0, 0, 0, 0],
    clusterCount: 0,
    leafClusterCount: 0,
    deformVertexBase: 0,
    staticVertexBase: 0,
  };
  expect(await readInstances(session, instances.upload(session), 5)).toEqual([
    record([1, 0, 0, 9, 0, 1, 0, 9, 0, 0, 1, 9], 1, 10),
    record(at(5), 1, 50),
    freed,
    record(at(3), 1, 30),
    record(at(4), 1, 40),
  ]);
  session.device.destroy();
});

test("a MeshRenderer under a hidden parent gives up its slots and Deformer region until shown again", async () => {
  const session = await createGpuSession(navigator.gpu);
  const geometry = new GeometryPool(session);
  const resident = geometry.add(mesh(2));
  const instances = new InstancePool();
  const regions = new Set<number>();
  const app = createApp({ plugins: [TestPlugin] });
  await app.start();
  const { world } = app;
  world.insertResource(MeshExtract, {
    session,
    instances,
    resolve: () => ({ mesh: resident, materials: [1, 2] }),
    deformer: {
      place: (e) => {
        regions.add(e);
        return 7;
      },
      free: (e) => void regions.delete(e),
    },
  });
  const parent = world.spawn([Transform]);
  const deformed = world.spawn(
    [MeshRenderer, { mesh: 1 }],
    [Deformed],
    [Transform],
    [ChildOf, { parent }],
  );
  const plain = world.spawn([MeshRenderer, { mesh: 1 }], [Transform]);
  app.step(0);
  expect([instances.entities, [...regions]]).toEqual([2, [deformed]]);

  world.insert(parent, Visibility, { mode: "hidden" });
  app.step(0);
  expect([instances.entities, [...regions]]).toEqual([1, []]);
  expect(instances.slotsOf(deformed)).toBeUndefined();
  expect(instances.slotsOf(plain)?.count).toBe(2);

  world.insert(parent, Visibility, { mode: "inherited" });
  app.step(0);
  expect([instances.entities, [...regions]]).toEqual([2, [deformed]]);
  expect(instances.slotsOf(deformed)?.count).toBe(2);
  session.device.destroy();
});

test("moving a placed MeshRenderer updates every Section's world matrix without re-resolving it", async () => {
  const session = await createGpuSession(navigator.gpu);
  const geometry = new GeometryPool(session);
  const resident = geometry.add(mesh(2));
  const instances = new InstancePool();
  const resolve = vi.fn(() => ({ mesh: resident, materials: [3, 4] }));
  const app = createApp({ plugins: [TestPlugin] });
  await app.start();
  const { world } = app;
  world.insertResource(MeshExtract, { session, instances, resolve });

  const multi = world.spawn([MeshRenderer, { mesh: 1 }], [Transform, { translation: [1, 2, 3] }]);
  app.step(0);
  expect(resolve).toHaveBeenCalled();
  resolve.mockClear();

  moving = multi;
  app.step(0);
  moving = undefined;

  expect(resolve).not.toHaveBeenCalled();
  expect(await readInstances(session, instances.upload(session), 2)).toEqual([
    {
      ...record([1, 0, 0, 9, 0, 1, 0, 9, 0, 0, 1, 9], 0, 3),
      deformVertexBase: 0,
      staticVertexBase: 0,
    },
    {
      ...record([1, 0, 0, 9, 0, 1, 0, 9, 0, 0, 1, 9], 1, 4),
      deformVertexBase: 0,
      staticVertexBase: 0,
    },
  ]);
  session.device.destroy();
});

test("MeshRenderers the Instance Pool has no room for are not drawn, warning once, and are drawn when there is room again", async () => {
  const session = await createGpuSession(navigator.gpu);
  const one = new GeometryPool(session).add(mesh(1));
  // Room for 2 records of 112 bytes.
  const limits = { maxStorageBufferBindingSize: 2 * 112, maxBufferSize: 2 * 112 };
  const instances = new InstancePool({ device: { limits } } as typeof session);
  const app = createApp({ plugins: [TestPlugin] });
  await app.start();
  const { world } = app;
  world.insertResource(MeshExtract, {
    session,
    instances,
    resolve: () => ({ mesh: one, materials: [0] }),
  });
  const spawn = () => world.spawn([MeshRenderer, { mesh: 1 }], [Transform, {}]);
  const [a, b, c, d] = [spawn(), spawn(), spawn(), spawn()];
  const drawn = () => [a, b, c, d].map((e) => instances.slotsOf(e) !== undefined);
  const { cursor } = app.log.read();
  app.step(0);
  app.step(0);
  expect(drawn()).toEqual([true, true, false, false]);
  const reason =
    "The Instance Pool needs 336 bytes, more than the 224 the device allows a storage buffer.";
  const warnings = app.log.read({ since: cursor, level: "warn" }).records;
  expect(warnings.map((r) => [r.msg, r.data])).toEqual([
    [`2 MeshRenderers are not drawn: ${reason}`, { entities: [c, d], reason }],
  ]);

  world.despawn(d);
  world.insert(a, Visibility, { mode: "hidden" });
  app.step(0);
  app.step(0);
  expect(drawn()).toEqual([false, true, true, false]);
  expect(app.log.read({ since: cursor, level: "warn" }).records).toHaveLength(1);
  session.device.destroy();
});
