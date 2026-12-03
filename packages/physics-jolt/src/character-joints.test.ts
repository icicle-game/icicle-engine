import { ChildOf, createApp, Transform, worldHash } from "@icicle-engine/core";
import {
  CharacterController,
  CharacterController2D,
  CharacterMove,
  CharacterMove2D,
  CharacterMoveFlags,
  CharacterState,
  CharacterState2D,
  Collider,
  Collider2D,
  PhysicsJoint,
  PhysicsJointFlags,
  PhysicsPlugin,
  RigidBody,
  RigidBody2D,
} from "@icicle-engine/physics";
import { describe, expect, test } from "vitest";
import { JoltPhysicsPlugin, JoltWorld } from "./index.ts";

describe("Jolt CharacterController (3D & 2D) and PhysicsJoint", () => {
  test("3D CharacterController lands on floor, walks, climbs a step, jumps, and stops at walls", async () => {
    const app = createApp({ plugins: [PhysicsPlugin, JoltPhysicsPlugin] });
    await app.start();
    const { world } = app;

    // Static floor at y = 0 (top surface at y = 0)
    const floor = world.spawn();
    world.insert(floor, Transform, {
      translation: [0, -0.5, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(floor, RigidBody, { kind: "static" });
    world.insert(floor, Collider, { shape: "box", halfExtents: [20, 0.5, 20] });

    // Low stair step of height 0.25m at x = 2..5
    const stair = world.spawn();
    world.insert(stair, Transform, {
      translation: [3.5, 0.125, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(stair, RigidBody, { kind: "static" });
    world.insert(stair, Collider, { shape: "box", halfExtents: [1.5, 0.125, 4] });

    // Tall blocking wall at x = 6
    const wall = world.spawn();
    world.insert(wall, Transform, {
      translation: [6.5, 2, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(wall, RigidBody, { kind: "static" });
    world.insert(wall, Collider, { shape: "box", halfExtents: [0.5, 2, 4] });

    // Character starts above floor at y = 2.0 (radius=0.35, halfHeight=0.55 -> center at y=0.9 when grounded)
    const player = world.spawn();
    world.insert(player, Transform, {
      translation: [0, 2.0, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(player, CharacterController, {
      radius: 0.35,
      halfHeight: 0.55,
      stepUpHeight: 0.4,
    });

    // Fall under gravity until grounded
    for (let i = 0; i < 60; i++) app.step(1 / 60);
    expect(world.get(player, CharacterState)?.groundState).toBe("onGround");
    const floorY = world.get(player, Transform)?.translation[1] ?? 0;
    expect(floorY).toBeGreaterThan(0.8);
    expect(floorY).toBeLessThan(1.0);

    // Walk +X across the 0.25m stair and toward the wall
    world.insert(player, CharacterMove, { velocity: [5, 0, 0], flags: 0 });
    for (let i = 0; i < 60; i++) app.step(1 / 60);
    const afterWalk = world.get(player, Transform)?.translation ?? [0, 0, 0];
    // Climbed onto the 0.25m step (y rose by ~0.25m)
    expect(afterWalk[1]).toBeGreaterThan(floorY + 0.15);
    // Keep walking into wall: must not pass x = 6.0 - radius (5.65)
    for (let i = 0; i < 60; i++) app.step(1 / 60);
    const atWall = world.get(player, Transform)?.translation ?? [0, 0, 0];
    expect(atWall[0]).toBeLessThan(5.8);

    // Jump upward and slightly away from the wall so we detach cleanly into air
    world.insert(player, CharacterMove, { velocity: [-1, 6, 0], flags: CharacterMoveFlags.jump });
    app.step(1 / 60);
    app.step(1 / 60);
    const jumpState = world.get(player, CharacterState);
    expect(jumpState?.groundState).toBe("inAir");
    expect(jumpState?.velocity[1]).toBeGreaterThan(4);

    await app.dispose();
  });

  test("2D CharacterController lands on 2D floor and walks along X", async () => {
    const app = createApp({ plugins: [PhysicsPlugin, JoltPhysicsPlugin] });
    await app.start();
    const { world } = app;

    const floor = world.spawn();
    world.insert(floor, Transform, {
      translation: [0, -0.5, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(floor, RigidBody2D, { kind: "static" });
    world.insert(floor, Collider2D, { shape: "box", halfExtents: [10, 0.5] });

    const hero = world.spawn();
    world.insert(hero, Transform, {
      translation: [0, 2, 3],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(hero, CharacterController2D, { radius: 0.3, halfHeight: 0.4 });

    for (let i = 0; i < 60; i++) app.step(1 / 60);
    expect(world.get(hero, CharacterState2D)?.groundState).toBe("onGround");
    // 2D character preserves its Z depth (3).
    expect(world.get(hero, Transform)?.translation[2]).toBe(3);

    world.insert(hero, CharacterMove2D, { velocity: [4, 0], flags: 0 });
    for (let i = 0; i < 20; i++) app.step(1 / 60);
    expect(world.get(hero, Transform)?.translation[0]).toBeGreaterThan(1.0);

    await app.dispose();
  });

  test("PhysicsJoint supports distance tether, motorized hinge, and safe body despawn", async () => {
    const app = createApp({ plugins: [PhysicsPlugin, JoltPhysicsPlugin] });
    await app.start();
    const { world } = app;

    // Pendulum bob hung by a 2m distance joint from world point (0, 5, 0)
    const bob = world.spawn();
    world.insert(bob, Transform, {
      translation: [2, 5, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(bob, RigidBody, { kind: "dynamic", mass: 1 });
    world.insert(bob, Collider, { shape: "sphere", radius: 0.25 });

    const tether = world.spawn();
    world.insert(tether, PhysicsJoint, {
      kind: "distance",
      bodyA: 0,
      bodyB: bob,
      anchorA: [0, 5, 0],
      anchorB: [0, 0, 0],
      minLimit: 0,
      maxLimit: 2.0,
      flags: PhysicsJointFlags.fixedToWorld,
    });

    // Motorized hinge spinning a bar around Z fixed to world at (5, 5, 0)
    const spinner = world.spawn();
    world.insert(spinner, Transform, {
      translation: [5, 5, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(spinner, RigidBody, { kind: "dynamic", mass: 1, gravityScale: 0 });
    world.insert(spinner, Collider, { shape: "box", halfExtents: [1, 0.2, 0.2] });

    const hinge = world.spawn();
    world.insert(hinge, PhysicsJoint, {
      kind: "hinge",
      bodyA: 0,
      bodyB: spinner,
      anchorA: [5, 5, 0],
      anchorB: [0, 0, 0],
      axisA: [0, 0, 1],
      axisB: [0, 0, 1],
      motorTarget: 4.0,
      motorMaxForce: 50,
      flags: PhysicsJointFlags.fixedToWorld,
    });

    for (let i = 0; i < 45; i++) app.step(1 / 60);

    // Distance joint keeps bob within ~2m of (0, 5, 0) while swinging down under gravity.
    const bp = world.get(bob, Transform)?.translation ?? [0, 0, 0];
    const dist = Math.hypot(bp[0] - 0, bp[1] - 5, bp[2] - 0);
    expect(dist).toBeLessThan(2.2);
    expect(bp[1]).toBeLessThan(4.5);

    // Motorized hinge rotated spinner away from identity quaternion.
    const sq = world.get(spinner, Transform)?.rotation ?? [0, 0, 0, 1];
    expect(Math.abs(sq[2])).toBeGreaterThan(0.1);
    const initialZ = sq[2];

    // Changing motorTarget updates the Jolt HingeConstraint in place without rebuilding it.
    const buildsBefore = world.resource(JoltWorld)?.jointBuildCount ?? -1;
    expect(buildsBefore).toBe(2);
    world.insert(hinge, PhysicsJoint, {
      kind: "hinge",
      bodyA: 0,
      bodyB: spinner,
      anchorA: [5, 5, 0],
      anchorB: [0, 0, 0],
      axisA: [0, 0, 1],
      axisB: [0, 0, 1],
      motorTarget: -4.0,
      motorMaxForce: 50,
      flags: PhysicsJointFlags.fixedToWorld,
    });
    for (let i = 0; i < 60; i++) app.step(1 / 60);
    expect(world.resource(JoltWorld)?.jointBuildCount).toBe(buildsBefore);
    const reversedZ = world.get(spinner, Transform)?.rotation[2] ?? 0;
    expect(reversedZ).not.toBeCloseTo(initialZ, 1);

    // Despawning a jointed body must cleanly tear down the constraint without crashing Jolt!
    world.despawn(bob);
    for (let i = 0; i < 10; i++) app.step(1 / 60);
    expect(worldHash(world)).toBeTruthy();

    await app.dispose();
  });

  test("CharacterController rejects non-root ChildOf entities and honors bitwise Teleport", async () => {
    const app = createApp({ plugins: [PhysicsPlugin, JoltPhysicsPlugin] });
    await app.start();
    const { world } = app;

    const floor = world.spawn();
    world.insert(floor, Transform, {
      translation: [0, -0.5, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(floor, RigidBody, { kind: "static" });
    world.insert(floor, Collider, { shape: "box", halfExtents: [20, 0.5, 20] });

    const parent = world.spawn();
    world.insert(parent, Transform, {
      translation: [0, 0, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });

    const childChar = world.spawn();
    world.insert(childChar, ChildOf, { parent });
    world.insert(childChar, Transform, {
      translation: [0, 2, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(childChar, CharacterController, { radius: 0.35, halfHeight: 0.55 });

    const rootChar = world.spawn();
    world.insert(rootChar, Transform, {
      translation: [0, 2, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    world.insert(rootChar, CharacterController, { radius: 0.35, halfHeight: 0.55 });

    for (let i = 0; i < 30; i++) app.step(1 / 60);
    // Child character was ignored cleanly (stays at initial y = 2 without crashing).
    expect(world.get(childChar, Transform)?.translation[1]).toBe(2);
    // Root character settled under gravity.
    expect(world.get(rootChar, Transform)?.translation[1]).toBeLessThan(1.5);

    // Bitwise Teleport moves root character directly to the new Transform.translation.
    world.insert(rootChar, Transform, {
      translation: [8, 3, -4],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    app.step(1 / 60);
    const afterTeleport = world.get(rootChar, Transform)?.translation ?? [0, 0, 0];
    expect(afterTeleport[0]).toBeCloseTo(8, 2);
    expect(afterTeleport[2]).toBeCloseTo(-4, 2);
    expect(afterTeleport[1]).toBeGreaterThan(2.5);

    await app.dispose();
  });
});
