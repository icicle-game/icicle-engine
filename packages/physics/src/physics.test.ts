import {
  AppBuildError,
  createApp,
  definePlugin,
  FixedUpdate,
  SystemKind,
  system,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import {
  Collider,
  Collider2D,
  ExternalForce,
  ExternalForce2D,
  ExternalImpulse,
  ExternalImpulse2D,
  Gravity,
  PhysicsHandle,
  PhysicsPlugin,
  PhysicsSet,
  PhysicsSettings,
  RigidBody,
  RigidBody2D,
  Velocity,
  Velocity2D,
} from "./index.ts";

/** A Backend that does nothing, so Apps with the contract build. */
const stub = definePlugin({
  name: "acme.stub",
  provides: "icicle.physics",
  requires: [PhysicsPlugin],
  build() {},
});

async function started() {
  const app = createApp({ plugins: [stub] });
  await app.start();
  return app;
}

const f = Math.fround;

test("an App with the physics contract but no Backend fails to build with missing-provider", () => {
  const build = () => createApp({ plugins: [PhysicsPlugin] });
  expect(build).toThrow(AppBuildError);
  try {
    build();
  } catch (e) {
    expect((e as AppBuildError).issues.map((i) => [i.code, i.id])).toEqual([
      ["plugin/missing-provider", "icicle.physics"],
    ]);
  }
});

test("a Backend fills the prepare, step and writeback slots, which run in that order each fixed update", async () => {
  const runs: string[] = [];
  const stamp = (id: string) => system(id, {}, () => runs.push(id));
  const backend = definePlugin({
    name: "acme.physics",
    provides: "icicle.physics",
    requires: [PhysicsPlugin],
    build(app) {
      for (const slot of ["prepare", "step", "writeback"])
        app.replace(SystemKind, `icicle.physics.${slot}`, stamp(`acme.physics.${slot}`));
    },
  });
  const game = definePlugin({
    name: "game",
    requires: [backend],
    build(app) {
      // Registered after the physics slots, so only the anchor puts it first.
      app.addSystems(FixedUpdate, [stamp("game.jump")], { before: [PhysicsSet] });
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  app.step(2 / 60);
  const iteration = [
    "game.jump",
    "acme.physics.prepare",
    "acme.physics.step",
    "acme.physics.writeback",
  ];
  expect(runs).toEqual([...iteration, ...iteration]);
});

test("components and Resources read their documented defaults when given no value", async () => {
  const { world } = await started();
  const body = world.spawn([RigidBody], [Collider], [ExternalForce], [ExternalImpulse]);
  expect(world.get(body, RigidBody)).toEqual({
    kind: "static",
    mass: 0,
    linearDamping: f(0.05),
    angularDamping: f(0.05),
    gravityScale: 1,
    flags: 1,
  });
  expect(world.get(body, Collider)).toEqual({
    shape: "box",
    halfExtents: [0.5, 0.5, 0.5],
    radius: 0.5,
    halfHeight: 0.5,
    friction: f(0.2),
    restitution: 0,
    density: 1000,
    layers: 1,
    mask: 2 ** 32 - 1,
    flags: 0,
  });
  expect(world.get(body, Velocity)).toEqual({ linear: [0, 0, 0], angular: [0, 0, 0] });
  expect(world.get(body, ExternalForce)).toEqual({ force: [0, 0, 0], torque: [0, 0, 0] });
  expect(world.get(body, ExternalImpulse)).toEqual({ linear: [0, 0, 0], angular: [0, 0, 0] });
  expect(world.get(body, PhysicsHandle)).toEqual({ handle: 2 ** 32 - 1 });

  const body2d = world.spawn([RigidBody2D], [Collider2D], [ExternalForce2D], [ExternalImpulse2D]);
  expect(world.get(body2d, RigidBody2D)).toEqual(world.get(body, RigidBody));
  expect(world.get(body2d, Collider2D)).toEqual({
    shape: "circle",
    halfExtents: [0.5, 0.5],
    radius: 0.5,
    halfHeight: 0.5,
    vertices: Array.from({ length: 8 }, () => [0, 0]),
    vertexCount: 0,
    friction: f(0.2),
    restitution: 0,
    density: 1000,
    layers: 1,
    mask: 2 ** 32 - 1,
    flags: 0,
  });
  expect(world.get(body2d, Velocity2D)).toEqual({ linear: [0, 0], angular: 0 });
  expect(world.get(body2d, ExternalForce2D)).toEqual({ force: [0, 0], torque: 0 });
  expect(world.get(body2d, ExternalImpulse2D)).toEqual({ linear: [0, 0], angular: 0 });
  expect(world.get(body2d, PhysicsHandle)).toEqual({ handle: 2 ** 32 - 1 });

  expect(world.resource(Gravity)).toEqual({ value: [0, f(-9.81), 0] });
  expect(world.resource(PhysicsSettings)).toEqual({ collisionSteps: 1 });
});
