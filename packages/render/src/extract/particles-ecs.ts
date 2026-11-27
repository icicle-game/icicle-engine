import {
  asset,
  type Component,
  type ComponentValue,
  defineComponent,
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  enumOf,
  type Field,
  f32,
  type ObjectResource,
  type Optional,
  type Plugin,
  query,
  res,
  Time,
  Transform,
  TransformPlugin,
  type Tuple,
  Update,
  u32,
  vec3f,
  write,
} from "@icicle-engine/core";
import {
  countIntervalSpawns,
  cumulativeEmitterSpawns,
  type IntervalSpawnResult,
  type ParticleLoopMode,
} from "../particles/vfx-asset.ts";
import { InheritedVisibility, VisibilityPlugin } from "./visibility.ts";

export {
  countIntervalSpawns,
  cumulativeEmitterSpawns,
  type IntervalSpawnResult,
  type ParticleLoopMode,
};

export type ParticleForceKind = "wind" | "attractor" | "repulsor" | "vortex" | "turbulence";
export type ParticleForceShape = "global" | "sphere" | "box";

/** Instantiates a VFX Effect on an Entity with a deterministic playback clock and seed. */
export const ParticleSystem: Component<{
  readonly effect: Field<number>;
  readonly playing: Field<number>;
  readonly loop: Field<ParticleLoopMode>;
  readonly playbackSpeed: Field<number>;
  readonly seed: Field<number>;
  readonly emissionScale: Field<number>;
  readonly time: Field<number>;
  readonly stepCount: Field<number>;
  readonly resetNonce: Field<number>;
}> = defineComponent(
  "icicle.ParticleSystem",
  {
    effect: asset("icicle.vfx"),
    playing: u32.default(1),
    loop: enumOf("asset", "on", "off"),
    playbackSpeed: f32.default(1.0).bounds({ min: 0, max: 10 }),
    seed: u32.default(0),
    emissionScale: f32.default(1.0).bounds({ min: 0, max: 100 }),
    time: f32.default(0.0),
    stepCount: u32.default(0),
    resetNonce: u32.default(0),
  },
  { track: true, requires: [Transform, InheritedVisibility] },
);
export type ParticleSystem = ComponentValue<typeof ParticleSystem>;

/** Global or volume-bounded force field accelerating GPU particles during simulation. */
export const ParticleForceField: Component<{
  readonly kind: Field<ParticleForceKind>;
  readonly shape: Field<ParticleForceShape>;
  readonly strength: Field<number>;
  readonly radius: Field<number>;
  readonly falloff: Field<number>;
  readonly direction: Field<Tuple<number, 3>>;
  readonly halfExtents: Field<Tuple<number, 3>>;
  readonly frequency: Field<number>;
  readonly enabled: Field<number>;
}> = defineComponent(
  "icicle.ParticleForceField",
  {
    kind: enumOf("wind", "attractor", "repulsor", "vortex", "turbulence"),
    shape: enumOf("global", "sphere", "box"),
    strength: f32.default(5.0),
    radius: f32.default(5.0).bounds({ min: 0.001, max: 10000 }),
    falloff: f32.default(1.0).bounds({ min: 0, max: 4 }),
    direction: vec3f.default([1, 0, 0]),
    halfExtents: vec3f.default([1, 1, 1]),
    frequency: f32.default(1.0).bounds({ min: 0.001, max: 100 }),
    enabled: u32.default(1),
  },
  { requires: [Transform] },
);
export type ParticleForceField = ComponentValue<typeof ParticleForceField>;

/** One Entity's deterministic time advance recorded by the `Update` step system for Extract. */
export interface ParticleStepCommand {
  entity: Entity;
  prevTime: number;
  nextTime: number;
  dt: number;
  stepCount: number;
  resetNonce: number;
}

/** One runtime burst injected via Inspection Protocol or gameplay code. */
export interface PendingParticleBurst {
  readonly entity: Entity;
  readonly emitter?: Optional<string | number>;
  readonly count: number;
}

/** Reusable per-step deterministic command buffer shared between `Update` and `Extract`. */
export interface ParticleStepBuffer {
  count: number;
  readonly commands: ParticleStepCommand[];
  readonly pendingBursts: PendingParticleBurst[];
  reset(): void;
  push(
    entity: Entity,
    prevTime: number,
    nextTime: number,
    dt: number,
    stepCount: number,
    resetNonce: number,
  ): void;
  queueBurst(burst: PendingParticleBurst): void;
  drainBursts(): PendingParticleBurst[];
}

export function createParticleStepBuffer(): ParticleStepBuffer {
  const commands: ParticleStepCommand[] = [];
  const pendingBursts: PendingParticleBurst[] = [];
  const buffer: ParticleStepBuffer = {
    count: 0,
    commands,
    pendingBursts,
    reset() {
      buffer.count = 0;
    },
    push(entity, prevTime, nextTime, dt, stepCount, resetNonce) {
      const idx = buffer.count++;
      const existing = commands[idx];
      if (existing) {
        existing.entity = entity;
        existing.prevTime = prevTime;
        existing.nextTime = nextTime;
        existing.dt = dt;
        existing.stepCount = stepCount;
        existing.resetNonce = resetNonce;
      } else {
        commands.push({ entity, prevTime, nextTime, dt, stepCount, resetNonce });
      }
    },
    queueBurst(burst) {
      pendingBursts.push(burst);
    },
    drainBursts() {
      if (pendingBursts.length === 0) return [];
      return pendingBursts.splice(0, pendingBursts.length);
    },
  };
  return buffer;
}

export const ParticleStepState: ObjectResource<ParticleStepBuffer> =
  defineObjectResource<ParticleStepBuffer>("icicle.ParticleStepState", { state: false });

/** Advances active `ParticleSystem` clocks deterministically on `Update` (skipped in Edit Mode). */
const stepParticles = defineSystem({
  id: "icicle.particles.step",
  on: Update,
  params: {
    systems: query([write(ParticleSystem)]),
    time: res(Time),
    stepState: res(ParticleStepState),
  },
  run({ systems, time, stepState }) {
    stepState.reset();
    const baseDt = Math.max(0, time.dt);
    systems.forEach((sys, entity) => {
      if (sys.playing === 0) return;
      const dtEff = baseDt * Math.max(0, sys.playbackSpeed);
      if (dtEff <= 0) return;
      const prevTime = sys.time;
      const nextTime = prevTime + dtEff;
      const nextStep = (sys.stepCount + 1) >>> 0;
      sys.time = nextTime;
      sys.stepCount = nextStep;
      stepState.push(entity, prevTime, nextTime, dtEff, nextStep, sys.resetNonce);
    });
  },
});

/** Registers `icicle.ParticleSystem`, `icicle.ParticleForceField`, and the deterministic `Update` step. */
export const ParticleEcsPlugin: Plugin = definePlugin({
  name: "icicle.particleEcs",
  requires: [TransformPlugin, VisibilityPlugin],
  register: [ParticleSystem, ParticleForceField, ParticleStepState, stepParticles],
  start({ world }) {
    world.insertResource(ParticleStepState, createParticleStepBuffer());
  },
});
