import {
  ChildOf,
  createApp,
  createInspectionClient,
  definePlugin,
  defineSystem,
  FixedUpdate,
  InspectionPlugin,
  query,
  read,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import { CharacterMove, Collider, PhysicsPlugin, PhysicsSet, RigidBody } from "../index.ts";
import { bakeNavMeshFromWorld, NavAgent, NavAgentState, NavPlugin } from "./nav.ts";
import { bakeNavMesh } from "./nav-wasm.ts";

function pushBox(
  out: number[],
  cx: number,
  cy: number,
  cz: number,
  hx: number,
  hy: number,
  hz: number,
): void {
  const quad = (
    a: [number, number, number],
    b: [number, number, number],
    c: [number, number, number],
    d: [number, number, number],
  ) => {
    out.push(...a, ...b, ...c, ...a, ...c, ...d);
  };
  const v000: [number, number, number] = [cx - hx, cy - hy, cz - hz];
  const v100: [number, number, number] = [cx + hx, cy - hy, cz - hz];
  const v110: [number, number, number] = [cx + hx, cy + hy, cz - hz];
  const v010: [number, number, number] = [cx - hx, cy + hy, cz - hz];
  const v001: [number, number, number] = [cx - hx, cy - hy, cz + hz];
  const v101: [number, number, number] = [cx + hx, cy - hy, cz + hz];
  const v111: [number, number, number] = [cx + hx, cy + hy, cz + hz];
  const v011: [number, number, number] = [cx - hx, cy + hy, cz + hz];
  quad(v010, v011, v111, v110); // +Y
  quad(v000, v100, v101, v001); // -Y
  quad(v100, v110, v111, v101); // +X
  quad(v000, v001, v011, v010); // -X
  quad(v001, v101, v111, v011); // +Z
  quad(v000, v010, v110, v100); // -Z
}

describe("Native Rust/Wasm NavMesh & NavPlugin", () => {
  test("bakes floor with central barrier and finds corner-hugging funnel path around it", () => {
    const tris: number[] = [];
    // 10m x 10m walkable floor at y = 0
    pushBox(tris, 0, -0.5, 0, 5, 0.5, 5);
    // Tall wall blocking the center from z = -2.5 to z = +2.5 at x = 0
    pushBox(tris, 0, 1.0, 0, 0.5, 1.0, 2.5);

    const mesh = bakeNavMesh(new Float32Array(tris), {
      cellSize: 0.25,
      agentRadius: 0.3,
      agentHeight: 1.5,
      maxClimb: 0.4,
    });
    const stats = mesh.stats();
    expect(stats.backend).toBe("rust-wasm");
    expect(stats.polygons).toBeGreaterThan(1);
    expect(stats.portals).toBeGreaterThan(0);

    const path = mesh.findPath([-3.5, 0, 0], [3.5, 0, 0]);
    expect(path.length).toBeGreaterThanOrEqual(3);
    // Every intermediate waypoint must avoid the wall core (|x| < 0.5 && |z| < 2.5)
    for (const [x, , z] of path) {
      const insideWall = Math.abs(x) < 0.45 && Math.abs(z) < 2.4;
      expect(insideWall).toBe(false);
    }
    // At least one waypoint detours past |z| > 2.4 to go around the wall
    expect(path.some(([, , z]) => Math.abs(z) > 2.4)).toBe(true);

    // Nearest point snaps onto walkable mesh
    const near = mesh.nearestPoint([-3.5, 2.0, 0]);
    expect(near?.point[1]).toBeCloseTo(0, 2);

    mesh.dispose();
  });

  test("returns empty path between disconnected islands", () => {
    const tris: number[] = [];
    pushBox(tris, -5, -0.5, 0, 2, 0.5, 2);
    pushBox(tris, 5, -0.5, 0, 2, 0.5, 2);
    const mesh = bakeNavMesh(new Float32Array(tris), { cellSize: 0.5, agentRadius: 0.25 });
    expect(mesh.findPath([-5, 0, 0], [5, 0, 0])).toEqual([]);
    mesh.dispose();
  });

  test("NavPlugin bakes from World Colliders, steers NavAgent around wall, exposes nav.*, and is deterministic", async () => {
    const StubPhysicsBackend = definePlugin({ name: "test.physics", provides: "icicle.physics" });
    const runSim = async () => {
      const app = createApp({
        plugins: [InspectionPlugin, StubPhysicsBackend, PhysicsPlugin, NavPlugin],
      });
      await app.start();
      const { world } = app;

      const floor = world.spawn();
      world.insert(floor, Transform, {
        translation: [0, -0.5, 0],
        rotation: [0, 0, 0, 1],
        scale: [1, 1, 1],
      });
      world.insert(floor, RigidBody, { kind: "static" });
      world.insert(floor, Collider, { shape: "box", halfExtents: [6, 0.5, 6] });

      const wall = world.spawn();
      world.insert(wall, Transform, {
        translation: [0, 1, 0],
        rotation: [0, 0, 0, 1],
        scale: [1, 1, 1],
      });
      world.insert(wall, RigidBody, { kind: "static" });
      world.insert(wall, Collider, { shape: "box", halfExtents: [0.5, 1, 2.5] });

      const agent = world.spawn();
      world.insert(agent, Transform, {
        translation: [-4, 0, 0],
        rotation: [0, 0, 0, 1],
        scale: [1, 1, 1],
      });
      world.insert(agent, NavAgent, {
        target: [4, 0, 0],
        speed: 6,
        stoppingDistance: 0.35,
        active: 1,
      });

      const client = createInspectionClient(serveInspection(app));
      const baked = await client.call("nav.bake", { cellSize: 0.25, agentRadius: 0.25 });
      expect(baked.polygons).toBeGreaterThan(1);
      const navStats = await client.call("nav.stats", {});
      expect(navStats.baked).toBe(true);
      const queried = await client.call("nav.find_path", { start: [-4, 0, 0], goal: [4, 0, 0] });
      expect(queried.points.length).toBeGreaterThanOrEqual(3);
      const capped = await client.call("nav.find_path", {
        start: [-4, 0, 0],
        goal: [4, 0, 0],
        maxPoints: 2,
      });
      expect(capped.points).toHaveLength(2);
      const polys = await client.call("nav.polygons", {});
      expect(polys.polygons.length).toBe(baked.polygons);
      expect(polys.polygons[0]?.maxX).toBeGreaterThan(
        polys.polygons[0]?.minX ?? Number.POSITIVE_INFINITY,
      );

      for (let i = 0; i < 180; i++) app.step(1 / 60);

      const finalPos = world.get(agent, Transform)?.translation ?? [0, 0, 0];
      const finalState = world.get(agent, NavAgentState);
      const hash = worldHash(world);
      expect(await client.call("nav.clear", {})).toEqual({ cleared: true });
      expect((await client.call("nav.stats", {})).baked).toBe(false);
      expect(await client.call("nav.polygons", {})).toEqual({ polygons: [] });
      await app.dispose();
      return { finalPos, finalState, hash };
    };

    const a = await runSim();
    const b = await runSim();
    expect(a.finalState?.status).toBe("arrived");
    expect(Math.hypot(a.finalPos[0] - 4, a.finalPos[2] - 0)).toBeLessThan(0.4);
    expect(a.hash).toEqual(b.hash);
    expect(typeof bakeNavMeshFromWorld).toBe("function");
  });

  test("collectStaticColliderTriangles respects Transform scale and ChildOf hierarchy", async () => {
    const StubPhysicsBackend = definePlugin({ name: "test.physics", provides: "icicle.physics" });
    const app = createApp({
      plugins: [StubPhysicsBackend, PhysicsPlugin, NavPlugin],
    });
    await app.start();
    const { world } = app;

    // Parent shifts the whole platform to x = 10; child scales a 1x1x1 box to 8x1x8.
    const parent = world.spawn();
    world.insert(parent, Transform, {
      translation: [10, 0, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    const floor = world.spawn();
    world.insert(floor, ChildOf, { parent });
    world.insert(floor, Transform, {
      translation: [0, -0.5, 0],
      rotation: [0, 0, 0, 1],
      scale: [8, 1, 8],
    });
    world.insert(floor, RigidBody, { kind: "static" });
    world.insert(floor, Collider, { shape: "box", halfExtents: [0.5, 0.5, 0.5] });

    const mesh = bakeNavMeshFromWorld(world, { cellSize: 0.25, agentRadius: 0.25 });
    const path = mesh.findPath([7, 0, 0], [13, 0, 0]);
    expect(path.length).toBeGreaterThanOrEqual(2);
    expect(path[0]?.[0]).toBeCloseTo(7, 1);
    expect(path[path.length - 1]?.[0]).toBeCloseTo(13, 1);

    await app.dispose();
  });

  test("stepNavAgents runs before PhysicsSet under ambiguity:error and writes CharacterMove on the same step", async () => {
    const seenVelocities: number[][] = [];
    const StubPhysicsBackend = definePlugin({
      name: "test.physics",
      provides: "icicle.physics",
      register: [
        defineSystem({
          id: "test.physics.observe",
          on: FixedUpdate,
          in: [PhysicsSet],
          params: { moves: query([read(CharacterMove)]) },
          run({ moves }) {
            moves.forEach((m) => {
              seenVelocities.push([m.velocity[0], m.velocity[1], m.velocity[2]]);
            });
          },
        }),
      ],
    });
    const app = createApp({
      ambiguity: "error",
      plugins: [StubPhysicsBackend, PhysicsPlugin, NavPlugin],
    });
    await app.start();
    const { world } = app;

    const floor = world.spawn();
    world.insert(floor, Transform, {
      translation: [0, -0.5, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(floor, RigidBody, { kind: "static" });
    world.insert(floor, Collider, { shape: "box", halfExtents: [6, 0.5, 6] });
    bakeNavMeshFromWorld(world, { cellSize: 0.25, agentRadius: 0.25 });

    const agent = world.spawn();
    world.insert(agent, Transform, {
      translation: [-3, 0, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(agent, CharacterMove, { velocity: [0, -2, 0], flags: 0 });
    world.insert(agent, NavAgent, {
      target: [3, 0, 0],
      speed: 5,
      stoppingDistance: 0.3,
      active: 1,
    });

    // On the very first FixedUpdate step, PhysicsSet observes the velocity written by NavPlugin.
    app.step(1 / 60);
    expect(seenVelocities.length).toBe(1);
    expect(seenVelocities[0]?.[0]).toBeGreaterThan(4.5);
    expect(seenVelocities[0]?.[1]).toBe(-2);

    await app.dispose();
  });
});
