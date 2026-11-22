import {
  ComponentKind,
  createApp,
  definePlugin,
  type Entity,
  GlobalTransform,
  query,
  SystemKind,
  system,
  type Tuple,
  tag,
  Update,
  write,
} from "@icicle-engine/core";
import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { InstancePool, type InstanceRecord } from "../pools/instance-pool.ts";
import { readInstances } from "../test/decode.ts";
import { MeshExtract, MeshRenderer, MeshRendererPlugin } from "./mesh-renderer.ts";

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

const Red = tag("acme.Red");
const Blue = tag("acme.Blue");
let moving: Entity | undefined;
const move = system("acme.move", { q: query([write(GlobalTransform)]) }, ({ q }) => {
  const row = moving === undefined ? undefined : q.get(moving);
  if (row) row[0].matrix = [1, 0, 0, 9, 0, 1, 0, 9, 0, 0, 1, 9];
});
const TestPlugin = definePlugin({
  name: "acme.test",
  requires: [MeshRendererPlugin],
  build(app) {
    app
      .add(ComponentKind, Red)
      .add(ComponentKind, Blue)
      // Propagation writes every GlobalTransform each Step; only `move` writes them here.
      .disable(SystemKind, "icicle.transform.propagate")
      .addSystems(Update, [move]);
  },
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
      [GlobalTransform, { matrix: at(x) }],
      [color],
    );
  const a = spawn(1, 1, 1, Red);
  const b = spawn(2, 2, 2, Blue);
  const c = spawn(1, 3, 3, Blue);
  const d = spawn(1, 4, 4, Red);
  app.step(0);
  expect([0, 1, 2, 3, 4].map((s) => instances.entityOf(s))).toEqual([a, b, b, c, d]);

  // `a` and `d` share a Chunk, so moving `a` uploads both and nothing else.
  const writes = vi.spyOn(session.device.queue, "writeBuffer");
  moving = a;
  app.step(0);
  moving = undefined;
  expect(writes.mock.calls.reduce((n, call) => n + (call[2] as Uint32Array).byteLength, 0)).toBe(
    2 * 96,
  );

  world.despawn(b);
  const e = spawn(1, 5, 5, Blue);
  app.step(0);
  expect([0, 1, 2, 3, 4].map((s) => instances.entityOf(s))).toEqual([a, e, undefined, c, d]);

  const freed: InstanceRecord = {
    ...record(Array(12).fill(0), 0, 0),
    bounds: [0, 0, 0, 0],
    clusterCount: 0,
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
