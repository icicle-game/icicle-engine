import { describe, expect, test } from "vitest";
import { createApp } from "./app.ts";
import { defineComponent, f32 } from "./component.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { PostUpdate } from "./schedule.ts";
import { defineSystem, readMessages } from "./system.ts";
import { globalMatrix, Transform, transform2d } from "./transform.ts";
import {
  collectActiveVolumes,
  evaluateVolumeWeight,
  KillVolume,
  signedDistanceToVolume,
  TriggerVolume,
  TriggerVolumeFlag,
  Volume,
  VolumeEntered,
  VolumeExited,
  VolumeFlag,
  VolumeHazard,
  VolumePlugin,
  VolumeStayed,
  VolumeTarget,
  volumeWorldAabb,
} from "./volume.ts";

describe("Volume spatial math", () => {
  test("box SDF supports translation, rotation and non-uniform scale in world meters", () => {
    const vol: Volume = {
      shape: "box",
      halfExtents: [2, 1, 1],
      radius: 1,
      halfHeight: 1,
      priority: 0,
      blendRadius: 2,
      weight: 1,
      channel: 1,
      flags: VolumeFlag.Enabled,
    };
    // 90° around Z rotates local X (halfExtent 2 * scale 2 = 4) onto world Y.
    const mat = globalMatrix({
      ...transform2d(10, 0, Math.PI / 2),
      scale: [2, 1, 1],
    });
    expect(signedDistanceToVolume([10, 0, 0], mat, vol)).toBeCloseTo(-1, 5);
    expect(signedDistanceToVolume([10, 4, 0], mat, vol)).toBeCloseTo(0, 5);
    expect(signedDistanceToVolume([10, 5, 0], mat, vol)).toBeCloseTo(1, 5);
    expect(signedDistanceToVolume([12.5, 0, 0], mat, vol)).toBeCloseTo(1.5, 5);

    // Smoothstep blend falloff across blendRadius = 2.
    expect(evaluateVolumeWeight([10, 0, 0], mat, vol)).toBe(1);
    expect(evaluateVolumeWeight([10, 5, 0], mat, vol)).toBeCloseTo(0.5, 5);
    expect(evaluateVolumeWeight([10, 6.1, 0], mat, vol)).toBe(0);

    const aabb = volumeWorldAabb(mat, vol);
    expect(aabb[0]).toBeCloseTo(9, 4);
    expect(aabb[1]).toBeCloseTo(-4, 4);
    expect(aabb[3]).toBeCloseTo(11, 4);
    expect(aabb[4]).toBeCloseTo(4, 4);
  });

  test("sphere and capsule SDFs handle uniform, non-uniform and degenerate scales safely", () => {
    const sphere: Volume = {
      shape: "sphere",
      halfExtents: [1, 1, 1],
      radius: 2,
      halfHeight: 1,
      priority: 0,
      blendRadius: 0,
      weight: 0.75,
      channel: 1,
      flags: VolumeFlag.Enabled,
    };
    const uniform = globalMatrix({ translation: [0, 3, 0], scale: [2, 2, 2] });
    expect(signedDistanceToVolume([0, 3, 0], uniform, sphere)).toBeCloseTo(-4, 5);
    expect(signedDistanceToVolume([4, 3, 0], uniform, sphere)).toBeCloseTo(0, 5);
    expect(signedDistanceToVolume([5, 3, 0], uniform, sphere)).toBeCloseTo(1, 5);
    expect(evaluateVolumeWeight([0, 3, 0], uniform, sphere)).toBeCloseTo(0.75, 5);
    expect(evaluateVolumeWeight([4.1, 3, 0], uniform, sphere)).toBe(0);

    // Non-uniform ellipsoid scaling stays inside/outside consistent.
    const ellip = globalMatrix({ scale: [2, 1, 1] });
    expect(signedDistanceToVolume([3.5, 0, 0], ellip, sphere)).toBeLessThan(0);
    expect(signedDistanceToVolume([0, 2.5, 0], ellip, sphere)).toBeGreaterThan(0);

    const capsule: Volume = {
      ...sphere,
      shape: "capsule",
      radius: 1,
      halfHeight: 2,
      weight: 1,
    };
    const id = globalMatrix({});
    expect(signedDistanceToVolume([0, 2, 0], id, capsule)).toBeCloseTo(-1, 5);
    expect(signedDistanceToVolume([0, 3, 0], id, capsule)).toBeCloseTo(0, 5);
    expect(signedDistanceToVolume([2, 1, 0], id, capsule)).toBeCloseTo(1, 5);

    const zero = globalMatrix({ scale: [0, 1, 1] });
    expect(signedDistanceToVolume([0, 0, 0], zero, sphere)).toBe(Number.POSITIVE_INFINITY);
    expect(evaluateVolumeWeight([0, 0, 0], zero, sphere)).toBe(0);
  });

  test("unbound and disabled flags override spatial bounds and priority sorts deterministically", async () => {
    const app = createApp({ plugins: [VolumePlugin] });
    await app.start();
    const high = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { priority: 10, flags: VolumeFlag.Enabled | VolumeFlag.Unbound, weight: 0.5 }],
    );
    const lowA = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { priority: -5, halfExtents: [5, 5, 5], flags: VolumeFlag.Enabled }],
    );
    const lowB = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { priority: -5, halfExtents: [5, 5, 5], flags: VolumeFlag.Enabled }],
    );
    app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { priority: 99, flags: VolumeFlag.Unbound }],
    );

    const active = collectActiveVolumes(app.world, [1, 0, 0]);
    expect(active.map((a) => a.entity)).toEqual([lowA, lowB, high]);
    expect(active[2]?.weight).toBeCloseTo(0.5, 5);

    const far = collectActiveVolumes(app.world, [500, 0, 0]);
    expect(far.map((a) => a.entity)).toEqual([high]);

    const boundedOnly = collectActiveVolumes(app.world, [500, 0, 0], { includeUnbound: false });
    expect(boundedOnly).toEqual([]);
    await app.dispose();
  });
});

describe("TriggerVolume and KillVolume ECS messages", () => {
  test("emits deterministic Entered, Stayed, Exited on movement, disable and despawn, respecting once and cooldown", async () => {
    const log: string[] = [];
    const Probe = definePlugin({
      name: "test.volume_probe",
      requires: [VolumePlugin],
      register: [
        defineSystem({
          id: "test.volume_probe.read",
          on: PostUpdate,
          after: ["icicle.volume"],
          params: {
            entered: readMessages(VolumeEntered),
            stayed: readMessages(VolumeStayed),
            exited: readMessages(VolumeExited),
            hazard: readMessages(VolumeHazard),
          },
          run({ entered, stayed, exited, hazard }) {
            for (const m of entered) log.push(`enter:${m.volume}:${m.target}:${m.channel}`);
            for (const m of stayed) log.push(`stay:${m.volume}:${m.target}`);
            for (const m of exited) log.push(`exit:${m.volume}:${m.target}`);
            for (const m of hazard) {
              log.push(`hazard:${m.volume}:${m.target}:${m.lethal}:${m.damage.toFixed(2)}`);
            }
          },
        }),
      ],
    });

    const app = createApp({ plugins: [Probe] });
    await app.start();

    const trigger = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { halfExtents: [2, 2, 2], channel: 7 }],
      [TriggerVolume, { filterMask: 0b01, cooldown: 0.5 }],
    );
    const onceTrigger = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { halfExtents: [2, 2, 2], channel: 9 }],
      [TriggerVolume, { filterMask: 0b01, flags: TriggerVolumeFlag.Once }],
    );
    const kill = app.world.spawn(
      [Transform, { translation: [20, 0, 0] }],
      [Volume, { shape: "sphere", radius: 2 }],
      [KillVolume, { filterMask: 0b01, damagePerSecond: 10 }],
    );
    const lethal = app.world.spawn(
      [Transform, { translation: [40, 0, 0] }],
      [Volume, { shape: "sphere", radius: 2 }],
      [KillVolume, { filterMask: 0b01, damagePerSecond: 0 }],
    );
    const target = app.world.spawn(
      [Transform, { translation: [10, 0, 0] }],
      [VolumeTarget, { mask: 0b01 }],
    );
    // Filtered out by mask.
    app.world.spawn([Transform, { translation: [0, 0, 0] }], [VolumeTarget, { mask: 0b10 }]);

    app.step(0.1);
    expect(log).toEqual([]);

    // Enter both triggers.
    app.world.insert(target, Transform, { translation: [0, 0, 0] });
    app.step(0.1);
    expect(log).toEqual([`enter:${trigger}:${target}:7`, `enter:${onceTrigger}:${target}:9`]);

    // Stay inside.
    log.length = 0;
    app.step(0.1);
    expect(log).toEqual([`stay:${trigger}:${target}`, `stay:${onceTrigger}:${target}`]);

    // Exit both.
    log.length = 0;
    app.world.insert(target, Transform, { translation: [10, 0, 0] });
    app.step(0.1);
    expect(log).toEqual([`exit:${trigger}:${target}`, `exit:${onceTrigger}:${target}`]);

    // Re-enter immediately: `trigger` is still in cooldown (0.2s < 0.5s), `onceTrigger` already fired.
    log.length = 0;
    app.world.insert(target, Transform, { translation: [0, 0, 0] });
    app.step(0.1);
    expect(log).toEqual([]);

    // Advance past cooldown -> `trigger` fires again; `onceTrigger` never re-fires.
    log.length = 0;
    app.world.insert(target, Transform, { translation: [10, 0, 0] });
    app.step(0.5);
    app.world.insert(target, Transform, { translation: [0, 0, 0] });
    app.step(0.1);
    expect(log).toEqual([`enter:${trigger}:${target}:7`]);

    // Despawning target emits VolumeExited cleanly.
    log.length = 0;
    app.world.despawn(target);
    app.step(0.1);
    expect(log).toEqual([`exit:${trigger}:${target}`]);

    // KillVolume pain & lethal messages.
    const victim = app.world.spawn(
      [Transform, { translation: [20, 0, 0] }],
      [VolumeTarget, { mask: 0b01 }],
    );
    log.length = 0;
    app.step(0.25);
    expect(log).toEqual([`hazard:${kill}:${victim}:0:2.50`]);

    app.world.insert(victim, Transform, { translation: [40, 0, 0] });
    log.length = 0;
    app.step(0.25);
    expect(log).toEqual([`hazard:${lethal}:${victim}:1:0.00`]);

    await app.dispose();
  });

  test("World Hash is identical across two independent runs", async () => {
    const run = async () => {
      const app = createApp({ plugins: [InspectionPlugin, VolumePlugin] });
      await app.start();
      const client = createInspectionClient(serveInspection(app));
      app.world.spawn([Transform], [Volume, { halfExtents: [3, 3, 3] }], [TriggerVolume]);
      const t = app.world.spawn([Transform, { translation: [5, 0, 0] }], [VolumeTarget]);
      app.step(1 / 60);
      app.world.insert(t, Transform, { translation: [0, 0, 0] });
      app.step(1 / 60);
      const { hash } = await client.call("world.hash", {});
      await app.dispose();
      return hash;
    };
    expect(await run()).toBe(await run());
  });
});

describe("volume.* Inspection Protocol methods", () => {
  test("lists volumes with domain kinds, queries points, reports overlaps and evaluates entities", async () => {
    const CustomZone = defineComponent("test.CustomZone", { level: f32 });
    const CustomPlugin = definePlugin({ name: "test.custom", register: [CustomZone] });
    const app = createApp({ plugins: [InspectionPlugin, VolumePlugin, CustomPlugin] });
    await app.start();
    const client = createInspectionClient(serveInspection(app));

    const v1 = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { shape: "box", halfExtents: [2, 2, 2], blendRadius: 2, priority: 1, channel: 3 }],
      [TriggerVolume],
      [CustomZone, { level: 5 }],
    );
    const v2 = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [
        Volume,
        { shape: "sphere", radius: 1, priority: 5, flags: VolumeFlag.Enabled | VolumeFlag.Unbound },
      ],
    );
    const target = app.world.spawn([Transform, { translation: [0, 0, 0] }], [VolumeTarget]);
    app.step(1 / 60);

    const listed = await client.call("volume.list", {});
    expect(listed.volumes).toHaveLength(2);
    expect(listed.volumes[0]).toMatchObject({
      entity: v1,
      shape: "box",
      priority: 1,
      blendRadius: 2,
      channel: 3,
      enabled: true,
      unbound: false,
    });
    expect(listed.volumes[0]?.kinds).toEqual(["icicle.TriggerVolume", "test.CustomZone"]);

    const queried = await client.call("volume.query_point", { point: [3, 0, 0] });
    expect(queried.volumes.map((v) => v.entity)).toEqual([v1, v2]);
    expect(queried.volumes[0]?.distance).toBeCloseTo(1, 5);
    expect(queried.volumes[0]?.weight).toBeCloseTo(0.5, 5);
    expect(queried.volumes[1]?.weight).toBe(1);

    const overlaps = await client.call("volume.overlaps", {});
    expect(overlaps.overlaps).toEqual([{ volume: v1, target, channel: 3 }]);

    const evaluated = await client.call("volume.evaluate", { entity: v1, point: [1, 0, 0] });
    expect(evaluated).toMatchObject({
      entity: v1,
      inside: true,
      weight: 1,
      enabled: true,
      unbound: false,
    });
    expect(evaluated.distance).toBeCloseTo(-1, 5);

    await app.dispose();
  });
});
