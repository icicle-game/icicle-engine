import {
  type AppMode,
  createApp,
  createInspectionClient,
  definePlugin,
  type IcicleError,
  InspectionPlugin,
  SceneId,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { PhysicsPlugin, PhysicsQueries } from "./index.ts";

/** A Backend whose queries record their arguments and hit Entity 7, or nothing with mask 0. */
function connect({ queries = true, mode = "play" as AppMode } = {}) {
  const calls: unknown[][] = [];
  const hit = (dims: number) => ({
    entity: 7,
    distance: 1,
    point: Array(dims).fill(0),
    normal: Array(dims).fill(1),
  });
  const sampleBody = {
    entity: 7,
    handle: 42,
    sleeping: false,
    mass: 2,
    translation: [1, 2, 3],
    rotation: [0, 0, 0, 1],
    linear: [0, -1, 0],
    angular: [0, 0, 0],
  };
  const sampleStats = {
    bodies: 3,
    activeBodies: 1,
    contacts: 2,
    droppedEvents: 0,
    heapBytes: 1024,
    build: "stub",
    workerThreads: 0,
  };
  const backend = definePlugin({
    name: "acme.physics",
    provides: "icicle.physics",
    requires: [PhysicsPlugin],
    start({ world }) {
      if (!queries) return;
      const record =
        (name: string, result: (...args: unknown[]) => unknown) =>
        (...args: unknown[]) => {
          calls.push([name, ...args]);
          return result(...args);
        };
      const masked = (args: unknown[]) => (args.at(-1) as { mask: number }).mask === 0;
      world.insertResource(PhysicsQueries, {
        raycast: record("raycast", (...a) => (masked(a) ? null : hit(3))),
        raycastAll: record("raycastAll", () => [hit(3), hit(3)]),
        raycast2d: record("raycast2d", () => hit(2)),
        shapeCast: record("shapeCast", () => hit(3)),
        shapeCast2d: record("shapeCast2d", () => hit(2)),
        overlap: record("overlap", () => [7]),
        overlap2d: record("overlap2d", () => [3, 7]),
        body: record("body", (entity) => (entity === crate ? sampleBody : null)),
        stats: record("stats", () => sampleStats),
      } as unknown as PhysicsQueries);
    },
  });
  const app = createApp({ mode, plugins: [InspectionPlugin, backend] });
  const bare = app.world.spawn();
  const crate = app.world.spawn([SceneId, "crate"]);
  return {
    app,
    bare,
    crate,
    calls,
    sampleBody,
    sampleStats,
    client: createInspectionClient(serveInspection(app)),
  };
}

const kindOf = (p: Promise<unknown>) =>
  p.then(
    () => "ok",
    (e: IcicleError) => e.kind,
  );

test("the contract registers read-only physics methods", async () => {
  const { app, client } = connect();
  await app.start();
  const { methods } = await client.call("rpc.discover");
  expect(
    methods
      .filter((m) => m.name.startsWith("physics."))
      .map((m) => [m.name, m["x-icicle-effect"], m["x-icicle-plugin"]]),
  ).toEqual(
    ["body", "overlap", "point_query", "raycast", "shape_cast", "stats"].map((n) => [
      `physics.${n}`,
      "read",
      "icicle.physics",
    ]),
  );
});

test("registry.schema gives Collider fields their hard ranges and sliders, under the physics Plugin", async () => {
  const { client } = connect();
  const { components } = await client.call("registry.schema");
  const unit = { minimum: 0, maximum: 1, "x-icicle": { slider: { min: 0, max: 1 } } };
  for (const id of ["icicle.Collider", "icicle.Collider2D"]) {
    expect(components[id]).toMatchObject({
      properties: {
        friction: { type: "number", minimum: 0, "x-icicle": { slider: { min: 0, max: 1 } } },
        restitution: { type: "number", ...unit, default: 0 },
        density: { minimum: 0 },
        radius: { minimum: 0 },
        halfHeight: { minimum: 0 },
        halfExtents: { items: { minimum: 0 } },
      },
      "x-icicle": { plugin: "icicle.physics" },
    });
    expect(components[id]?.properties).not.toHaveProperty("friction.maximum");
  }
  for (const id of ["icicle.RigidBody", "icicle.RigidBody2D"]) {
    expect(components[id]).toMatchObject({
      properties: {
        mass: { minimum: 0 },
        linearDamping: { minimum: 0 },
        angularDamping: { minimum: 0 },
      },
    });
  }
});

test("a Collider's restitution above 1 fails at its path", async () => {
  const { client } = connect();
  const { entity } = await client.call("world.spawn_entity", {
    components: { "icicle.Collider": { restitution: 0.5 } },
  });
  expect(
    await client
      .call("world.mutate_components", {
        entity,
        components: { "icicle.Collider": { restitution: 1.5 } },
      })
      .catch((e: IcicleError) => e),
  ).toMatchObject({
    kind: "icicle.invalid_params",
    path: "components.icicle.Collider.restitution",
  });
});

test("physics methods ask the Backend's Physics Queries, 3D unless asked for 2D", async () => {
  const { app, bare, calls, client } = connect();
  await app.start();
  const ray = { origin: [0, 1, 0], direction: [0, 0, -1], maxDistance: 50 };
  expect(await client.call("physics.raycast", { ...ray, mask: 2, exclude: [bare] })).toEqual({
    hits: [{ entity: 7, distance: 1, point: [0, 0, 0], normal: [1, 1, 1] }],
  });
  expect(await client.call("physics.raycast", { ...ray, mask: 0 })).toEqual({ hits: [] });
  expect((await client.call("physics.raycast", { ...ray, all: true })).hits).toHaveLength(2);
  await client.call("physics.raycast", {
    dim: "2d",
    origin: [0, 1],
    direction: [1, 0],
    maxDistance: 5,
  });
  await client.call("physics.shape_cast", {
    shape: { shape: "sphere", radius: 0.5 },
    pose: { translation: [0, 2, 0] },
    direction: [0, -1, 0],
    maxDistance: 10,
  });
  expect(
    await client.call("physics.overlap", {
      dim: "2d",
      shape: { shape: "box", halfExtents: [1, 2] },
      pose: { translation: [3, 4], angle: 0.5 },
    }),
  ).toEqual({ entities: [3, 7] });
  await client.call("physics.overlap", {
    dim: "2d",
    shape: {
      shape: "polygon",
      vertices: [
        [0, 0],
        [2, 0],
        [0, 2],
      ],
    },
    pose: { translation: [1, 2] },
  });
  const all = { mask: 2 ** 32 - 1 };
  expect(calls).toEqual([
    ["raycast", [0, 1, 0], [0, 0, -1], 50, { mask: 2, exclude: [bare] }],
    ["raycast", [0, 1, 0], [0, 0, -1], 50, { mask: 0 }],
    ["raycastAll", [0, 1, 0], [0, 0, -1], 50, all],
    ["raycast2d", [0, 1], [1, 0], 5, all],
    [
      "shapeCast",
      { shape: "sphere", radius: 0.5 },
      { translation: [0, 2, 0], rotation: [0, 0, 0, 1] },
      [0, -1, 0],
      10,
      all,
    ],
    ["overlap2d", { shape: "box", halfExtents: [1, 2] }, { translation: [3, 4], angle: 0.5 }, all],
    [
      "overlap2d",
      {
        shape: "polygon",
        vertices: [
          [0, 0],
          [2, 0],
          [0, 2],
        ],
      },
      { translation: [1, 2], angle: 0 },
      all,
    ],
  ]);
  await expect(kindOf(client.call("physics.raycast", { ...ray, origin: [0, 1] }))).resolves.toBe(
    "icicle.invalid_params",
  );
});

test("physics queries reject degenerate polygons and mismatched shapes before reaching the Backend", async () => {
  const { app, calls, client } = connect();
  await app.start();
  const pose2d = { translation: [0, 0] };
  const errOf = (p: Promise<unknown>) => p.catch((e: IcicleError) => e);

  expect(
    await errOf(
      client.call("physics.overlap", { dim: "2d", shape: { shape: "polygon" }, pose: pose2d }),
    ),
  ).toMatchObject({ kind: "icicle.invalid_params", path: "shape.vertices" });
  expect(
    await errOf(
      client.call("physics.overlap", {
        dim: "2d",
        shape: {
          shape: "polygon",
          vertices: [
            [0, 0],
            [1, 0],
          ],
        },
        pose: pose2d,
      }),
    ),
  ).toMatchObject({ kind: "icicle.invalid_params", path: "shape.vertices" });
  expect(
    await errOf(
      client.call("physics.overlap", {
        dim: "2d",
        shape: {
          shape: "polygon",
          vertices: [
            [0, 0],
            [1, 0, 0],
            [0, 1],
          ],
        },
        pose: pose2d,
      }),
    ),
  ).toMatchObject({ kind: "icicle.invalid_params", path: "shape.vertices[1]" });
  expect(
    await errOf(
      client.call("physics.shape_cast", {
        dim: "2d",
        shape: {
          shape: "polygon",
          vertices: [
            [0, 0],
            [1, 0],
            [2, 0],
          ],
        },
        pose: pose2d,
        direction: [1, 0],
        maxDistance: 5,
      }),
    ),
  ).toMatchObject({ kind: "icicle.invalid_params", path: "shape.vertices" });
  expect(
    await errOf(
      client.call("physics.overlap", { dim: "2d", shape: { shape: "sphere" }, pose: pose2d }),
    ),
  ).toMatchObject({ kind: "icicle.invalid_params", path: "shape.shape" });
  expect(
    await errOf(
      client.call("physics.overlap", {
        shape: { shape: "box" },
        pose: { translation: [0, 0, 0], rotation: [0, 0, 1] },
      }),
    ),
  ).toMatchObject({ kind: "icicle.invalid_params", path: "pose.rotation" });
  expect(calls).toEqual([]);
});

test("physics.body and physics.stats ask the Backend through PhysicsQueries", async () => {
  const { app, bare, calls, crate, sampleBody, sampleStats, client } = connect();
  await app.start();
  expect(await client.call("physics.body", { entity: crate })).toEqual(sampleBody);
  expect(await client.call("physics.stats", {})).toEqual(sampleStats);
  await expect(kindOf(client.call("physics.body", { entity: bare }))).resolves.toBe(
    "icicle.bad_state",
  );
  expect(calls).toEqual([["body", crate], ["stats"], ["body", bare]]);
});

test("physics methods take an Entity by Scene Id, and fail with icicle.no_entity for one that is not there", async () => {
  const { app, calls, crate, sampleBody, client } = connect();
  await app.start();
  expect(await client.call("physics.body", { entity: "crate" })).toEqual(sampleBody);
  const ray = { origin: [0, 1, 0], direction: [0, 0, -1], maxDistance: 50 };
  await client.call("physics.raycast", { ...ray, mask: 1, exclude: ["crate"] });
  expect(calls).toEqual([
    ["body", crate],
    ["raycast", [0, 1, 0], [0, 0, -1], 50, { mask: 1, exclude: [crate] }],
  ]);

  await expect(client.call("physics.body", { entity: "crat" })).rejects.toMatchObject({
    kind: "icicle.no_entity",
    path: "entity",
    candidates: ["crate"],
  });
  await expect(client.call("physics.body", { entity: 999 })).rejects.toMatchObject({
    kind: "icicle.no_entity",
    path: "entity",
  });
  await expect(
    client.call("physics.raycast", { ...ray, exclude: [crate, "gone"] }),
  ).rejects.toMatchObject({ kind: "icicle.no_entity", path: "exclude[1]" });
});

test("physics methods answer icicle.bad_state without a started Backend or in Edit Mode", async () => {
  const ray = { origin: [0, 1, 0], direction: [0, 0, -1], maxDistance: 50 };
  const none = connect({ queries: false });
  await none.app.start();
  await expect(kindOf(none.client.call("physics.raycast", ray))).resolves.toBe("icicle.bad_state");
  await expect(kindOf(none.client.call("physics.stats", {}))).resolves.toBe("icicle.bad_state");
  await expect(kindOf(none.client.call("physics.body", { entity: 0 }))).resolves.toBe(
    "icicle.bad_state",
  );

  const edit = connect({ mode: "edit" });
  await edit.app.start();
  await expect(kindOf(edit.client.call("physics.raycast", ray))).resolves.toBe("icicle.bad_state");
  await expect(kindOf(edit.client.call("physics.body", { entity: 7 }))).resolves.toBe(
    "icicle.bad_state",
  );
  await expect(kindOf(edit.client.call("physics.stats", {}))).resolves.toBe("icicle.bad_state");
  expect(edit.calls).toEqual([]);
});
