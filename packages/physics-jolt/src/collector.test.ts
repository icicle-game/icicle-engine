import type { Entity } from "@icicle-engine/core";
import { ColliderFlags } from "@icicle-engine/physics";
import type Jolt from "jolt-physics/wasm";
import { expect, test } from "vitest";
import { createContactChannel } from "./collector.ts";

async function loadJolt(): Promise<typeof Jolt> {
  return (await import("jolt-physics/wasm")).default();
}

/** Minimal single-layer Jolt world with a ContactChannel attached. */
function makeWorld(J: typeof Jolt, maxBodies = 64, capacity?: number) {
  const pairs = new J.ObjectLayerPairFilterTable(2);
  pairs.EnableCollision(0, 1);
  pairs.EnableCollision(1, 1);
  const broadPhase = new J.BroadPhaseLayerInterfaceTable(2, 1);
  const bpLayer = new J.BroadPhaseLayer(0);
  broadPhase.MapObjectToBroadPhaseLayer(0, bpLayer);
  broadPhase.MapObjectToBroadPhaseLayer(1, bpLayer);
  const settings = new J.JoltSettings();
  settings.mMaxBodies = maxBodies;
  settings.mMaxBodyPairs = 1024;
  settings.mMaxContactConstraints = 1024;
  settings.mObjectLayerPairFilter = pairs;
  settings.mBroadPhaseLayerInterface = broadPhase;
  settings.mObjectVsBroadPhaseLayerFilter = new J.ObjectVsBroadPhaseLayerFilterTable(
    broadPhase,
    1,
    pairs,
    2,
  );

  const channel = createContactChannel(J, maxBodies, capacity);
  const joltInterface = new J.JoltInterface(settings);
  J.destroy(settings);
  J.destroy(bpLayer);

  const physicsSystem = joltInterface.GetPhysicsSystem();
  channel.install(physicsSystem);
  const bi = physicsSystem.GetBodyInterface();
  const ids: Jolt.BodyID[] = [];
  const entities = new Map<number, Entity>();

  const addBox = (
    entity: Entity,
    y: number,
    dynamic: boolean,
    flags: number,
    halfExtents: [number, number, number] = [0.5, 0.5, 0.5],
    x = 0,
  ): number => {
    const ext = new J.Vec3(...halfExtents);
    const shape = new J.BoxShape(ext, 0.05);
    shape.AddRef();
    const pos = new J.RVec3(x, y, 0);
    const rot = new J.Quat(0, 0, 0, 1);
    const bodySettings = new J.BodyCreationSettings(
      shape,
      pos,
      rot,
      dynamic ? J.EMotionType_Dynamic : J.EMotionType_Static,
      dynamic ? 1 : 0,
    );
    bodySettings.mIsSensor = (flags & ColliderFlags.sensor) !== 0;
    const body = bi.CreateBody(bodySettings);
    for (const o of [ext, pos, rot, bodySettings]) J.destroy(o);
    shape.Release();
    const id = body.GetID();
    const handle = id.GetIndexAndSequenceNumber();
    const owned = new J.BodyID(handle);
    ids.push(owned);
    entities.set(handle, entity);
    channel.setReported(handle, flags);
    bi.AddBody(owned, J.EActivation_Activate);
    return handle;
  };

  const dispose = () => {
    for (const id of ids) J.destroy(id);
    J.destroy(joltInterface);
    channel.dispose();
  };

  return {
    channel,
    joltInterface,
    physicsSystem,
    bi,
    addBox,
    entityOf: (h: number) => entities.get(h),
    dispose,
  };
}

test("contact channel reports contacts for flagged bodies, ends them on removeBody, and tracks asleep handles", async () => {
  const J = await loadJolt();
  const w = makeWorld(J);
  try {
    // Unreported pair does not emit events.
    w.addBox(1 as Entity, -0.5, false, 0, [5, 0.5, 5], -10);
    w.addBox(2 as Entity, 0.5, true, 0, [0.5, 0.5, 0.5], -10);
    w.joltInterface.Step(1 / 60, 1);
    expect(w.channel.drain(w.entityOf)).toMatchObject({ started: [], ended: [] });
    expect(w.channel.stats()).toEqual({ contacts: 0, droppedEvents: 0, workerThreads: 0 });

    // Reported pair emits a sorted CollisionStarted and ends immediately on removeBody.
    const floor = 10 as Entity;
    const box = 3 as Entity;
    w.addBox(floor, -0.5, false, ColliderFlags.events, [5, 0.5, 5], 10);
    const boxHandle = w.addBox(box, 0.45, true, ColliderFlags.sensor, [0.5, 0.5, 0.5], 10);
    w.joltInterface.Step(1 / 60, 1);
    const first = w.channel.drain(w.entityOf);
    expect(first.started).toHaveLength(1);
    expect(first.started[0]).toMatchObject({
      a: box,
      b: floor,
      flags: ColliderFlags.sensor,
    });
    expect(w.channel.stats().contacts).toBe(1);

    w.channel.removeBody(boxHandle);
    expect(w.channel.stats().contacts).toBe(0);
    const second = w.channel.drain(w.entityOf);
    expect(second.ended).toEqual([{ a: box, b: floor, flags: ColliderFlags.sensor }]);

    // Letting the resting unreported box sleep yields its handle in `asleep`.
    const asleep = new Set<number>();
    for (let i = 0; i < 180; i++) {
      w.joltInterface.Step(1 / 60, 1);
      for (const h of w.channel.drain(w.entityOf).asleep) asleep.add(h);
    }
    expect(asleep.size).toBeGreaterThan(0);
  } finally {
    w.dispose();
  }
});

test("contact channel counts records past capacity in droppedEvents", async () => {
  const J = await loadJolt();
  const w = makeWorld(J, 64, 1);
  try {
    w.addBox(1 as Entity, -0.5, false, ColliderFlags.events, [20, 0.5, 20]);
    for (let i = 0; i < 4; i++) {
      w.addBox((i + 2) as Entity, 0.45, true, ColliderFlags.events, [0.5, 0.5, 0.5], i * 3);
    }
    w.joltInterface.Step(1 / 60, 1);
    w.channel.drain(w.entityOf);
    expect(w.channel.stats().droppedEvents).toBeGreaterThanOrEqual(3);
  } finally {
    w.dispose();
  }
});

test("contact channel dispose frees its Wasm heap allocations and is idempotent", async () => {
  const J = await loadJolt();
  const cycle = () => {
    const w = makeWorld(J, 64, 128);
    const used = w.joltInterface.sGetTotalMemory() - w.joltInterface.sGetFreeMemory();
    w.dispose();
    // Second dispose is a no-op and must not corrupt the Wasm allocator.
    w.channel.dispose();
    return used;
  };
  cycle();
  const baseline = cycle();
  let last = baseline;
  for (let i = 0; i < 10; i++) last = cycle();
  expect(last).toBe(baseline);
});

test("contacts that come and go leave no wrapper of what they were about behind", async () => {
  const J = await loadJolt();
  const w = makeWorld(J, 64);
  const wrappers = () =>
    [J.BodyID, J.SubShapeIDPair].map(
      (c) => Object.keys((J as unknown as { getCache(c: unknown): object }).getCache(c)).length,
    );
  try {
    w.addBox(1 as Entity, -0.5, false, 0, [40, 0.5, 1]);
    const handles = Array.from({ length: 20 }, (_, i) =>
      w.addBox((i + 2) as Entity, 0.45, true, 0, [0.5, 0.5, 0.5], i * 2 - 20),
    );
    const before = wrappers();
    const up = new J.Vec3(0, 8, 0);
    for (let round = 0; round < 3; round++) {
      for (const h of handles) {
        const id = new J.BodyID(h);
        w.bi.SetLinearVelocity(id, up);
        J.destroy(id);
      }
      for (let i = 0; i < 300; i++) w.joltInterface.Step(1 / 60, 1);
      // They fell back and lie still.
      w.channel.drain(w.entityOf);
    }
    J.destroy(up);
    const [ids, pairs] = wrappers();
    // One body is asked where Jolt keeps its id.
    expect(ids).toBeLessThanOrEqual((before[0] as number) + 1);
    expect(pairs).toBe(0);
  } finally {
    w.dispose();
  }
});
