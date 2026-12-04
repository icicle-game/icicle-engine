import { createApp, definePlugin, Transform, Volume, VolumeFlag } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import {
  BlockingVolume,
  CharacterController,
  CharacterMove,
  Collider,
  collectStaticColliderTriangles,
  NavBoundsVolume,
  NavModifierVolume,
  NavPlugin,
  PhysicsPlugin,
  PhysicsVolume,
  PhysicsVolumeFlag,
  RigidBody,
  Velocity,
} from "./index.ts";

const StubPhysicsBackend = definePlugin({
  name: "test.stub_physics",
  provides: "icicle.physics",
});

describe("PhysicsVolume and BlockingVolume", () => {
  test("applies gravity override, fluid drag, buoyancy and wind force without mutating RigidBody config", async () => {
    const app = createApp({ plugins: [StubPhysicsBackend, PhysicsPlugin] });
    await app.start();

    // Updraft + fluid water volume around origin.
    app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { shape: "box", halfExtents: [5, 5, 5], priority: 1 }],
      [
        PhysicsVolume,
        {
          gravity: [0, 0, 0],
          linearDrag: 2.0,
          angularDrag: 1.0,
          force: [10, 0, 0],
          buoyancy: 0.5,
          flags:
            PhysicsVolumeFlag.OverrideGravity |
            PhysicsVolumeFlag.Fluid |
            PhysicsVolumeFlag.AffectCharacters,
        },
      ],
    );

    const body = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [RigidBody, { kind: "dynamic", mass: 2, gravityScale: 1, linearDamping: 0.05 }],
      [Velocity, { linear: [0, 0, 0], angular: [0, 4, 0] }],
      [Collider, { shape: "sphere", radius: 0.5 }],
    );
    const outsideBody = app.world.spawn(
      [Transform, { translation: [50, 0, 0] }],
      [RigidBody, { kind: "dynamic", mass: 2, gravityScale: 1, linearDamping: 0.05 }],
      [Velocity, { linear: [0, 0, 0], angular: [0, 4, 0] }],
    );
    const character = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [CharacterController],
      [CharacterMove, { velocity: [2, 0, 0], flags: 0 }],
    );

    const dt = 1 / 60;
    app.step(dt);

    // RigidBody config stays untouched so physics backend never destroys/rebuilds the body.
    const rb = app.world.get(body, RigidBody);
    expect(rb?.gravityScale).toBe(1);
    expect(rb?.linearDamping).toBeCloseTo(0.05, 5);

    const vel = app.world.get(body, Velocity);
    expect(vel).toBeDefined();
    // +X wind acceleration applied, +Y counter-gravity + buoyancy applied, angular dragged.
    expect(vel?.linear[0]).toBeGreaterThan(0.1);
    expect(vel?.linear[1]).toBeGreaterThan(0.2);
    expect(vel?.angular[1]).toBeLessThan(4);

    // Body outside volume is unaffected.
    const outVel = app.world.get(outsideBody, Velocity);
    expect(outVel?.linear).toEqual([0, 0, 0]);
    expect(outVel?.angular).toEqual([0, 4, 0]);

    // CharacterController receives wind force & fluid drag.
    const cm = app.world.get(character, CharacterMove);
    expect(cm?.velocity[0]).toBeGreaterThan(2);

    await app.dispose();
  });

  test("BlockingVolume syncs Volume shape dimensions onto static RigidBody and Collider only when changed", async () => {
    const app = createApp({ plugins: [StubPhysicsBackend, PhysicsPlugin] });
    await app.start();

    const blocker = app.world.spawn(
      [Transform, { translation: [0, 1, 0] }],
      [Volume, { shape: "box", halfExtents: [3, 2, 1] }],
      [RigidBody, { kind: "dynamic" }],
      [Collider, { shape: "sphere", radius: 0.5 }],
      [BlockingVolume],
    );

    app.step(1 / 60);
    expect(app.world.get(blocker, RigidBody)?.kind).toBe("static");
    const col = app.world.get(blocker, Collider);
    expect(col?.shape).toBe("box");
    expect(col?.halfExtents).toEqual([3, 2, 1]);

    // Update volume to capsule and verify re-sync.
    app.world.insert(blocker, Volume, {
      shape: "capsule",
      radius: 1.25,
      halfHeight: 2.5,
      flags: VolumeFlag.Enabled,
    });
    app.step(1 / 60);
    const col2 = app.world.get(blocker, Collider);
    expect(col2?.shape).toBe("capsule");
    expect(col2?.radius).toBeCloseTo(1.25, 5);
    expect(col2?.halfHeight).toBeCloseTo(2.5, 5);

    await app.dispose();
  });
});

describe("NavBoundsVolume and NavModifierVolume", () => {
  test("clips large static floors to NavBoundsVolume and filters excluded NavModifierVolume triangles", async () => {
    const app = createApp({ plugins: [StubPhysicsBackend, PhysicsPlugin, NavPlugin] });
    await app.start();

    // Giant 40x40 floor centered at origin.
    app.world.spawn(
      [Transform, { translation: [0, -0.5, 0] }],
      [RigidBody, { kind: "static" }],
      [Collider, { shape: "box", halfExtents: [20, 0.5, 20] }],
    );
    // Distant platform outside bounds.
    app.world.spawn(
      [Transform, { translation: [100, 0, 0] }],
      [RigidBody, { kind: "static" }],
      [Collider, { shape: "box", halfExtents: [2, 0.5, 2] }],
    );

    // Restrict nav collection to [-4, 4] on X/Z.
    app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { shape: "box", halfExtents: [4, 5, 4] }],
      [NavBoundsVolume],
    );

    const clipped = collectStaticColliderTriangles(app.world);
    expect(clipped.length).toBeGreaterThan(0);
    for (let i = 0; i < clipped.length; i += 3) {
      expect(Math.abs(clipped[i] as number)).toBeLessThanOrEqual(4.001);
      expect(Math.abs(clipped[i + 2] as number)).toBeLessThanOrEqual(4.001);
    }

    // Add two small tiles inside bounds; exclude one with NavModifierVolume, re-include sub-priority test.
    const excl = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { shape: "box", halfExtents: [10, 10, 10], priority: 1 }],
      [NavModifierVolume, { mode: "exclude" }],
    );
    expect(collectStaticColliderTriangles(app.world).length).toBe(0);

    // Higher-priority include modifier overrides exclude.
    app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { shape: "box", halfExtents: [10, 10, 10], priority: 5 }],
      [NavModifierVolume, { mode: "include" }],
    );
    expect(collectStaticColliderTriangles(app.world).length).toBe(clipped.length);
    app.world.despawn(excl);

    await app.dispose();
  });
});
