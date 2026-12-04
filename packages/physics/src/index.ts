import "./protocol.ts";
import {
  array,
  ChildOf,
  type ComponentOf,
  defineComponent,
  defineMessage,
  definePlugin,
  defineResource,
  defineSystem,
  type Entity,
  entity,
  enumOf,
  FixedTime,
  FixedUpdate,
  f32,
  GlobalTransform,
  globalMatrix,
  hierarchy,
  type MessageOf,
  type Plugin,
  POSE,
  PostUpdate,
  placeSubtree,
  type Query,
  query,
  type ResourceOf,
  type RowWords,
  read,
  res,
  Transform,
  TransformPlugin,
  type Tuple,
  u32,
  VolumePlugin,
  vec2f,
  vec3f,
  write,
} from "@icicle-engine/core";
import {
  Collider,
  PhysicsHandle,
  PhysicsSet,
  RigidBody,
  rigidBodyFields,
  type Surface,
  surfaceFields,
  Velocity,
} from "./bodies.ts";

import {
  CharacterController,
  CharacterController2D,
  CharacterMove,
  CharacterMove2D,
  CharacterState,
  CharacterState2D,
} from "./character.ts";
import { PhysicsJoint } from "./joints.ts";
import { physicsMethods } from "./methods.ts";
import { PhysicsQueries } from "./queries.ts";
import { StepPoses } from "./step-poses.ts";
import {
  BlockingVolume,
  createApplyPhysicsVolumesSystem,
  NavBoundsVolume,
  NavModifierVolume,
  PhysicsVolume,
  PhysicsVolumeFlag,
  PhysicsVolumeSet,
  syncBlockingVolumes,
} from "./volumes.ts";

export {
  Collider,
  ColliderFlags,
  PhysicsHandle,
  PhysicsSet,
  RigidBody,
  RigidBodyFlags,
  Velocity,
} from "./bodies.ts";
export {
  CharacterController,
  CharacterController2D,
  type CharacterGroundState,
  CharacterMove,
  CharacterMove2D,
  CharacterMoveFlags,
  CharacterState,
  CharacterState2D,
} from "./character.ts";
export { PhysicsJoint, PhysicsJointFlags, type PhysicsJointKind } from "./joints.ts";
export {
  bakeNavMeshFromWorld,
  collectStaticColliderTriangles,
  NavAgent,
  NavAgentState,
  type NavAgentStatus,
  NavMesh,
  type NavMeshStore,
  NavPlugin,
  navBakeMethod,
  navClearMethod,
  navFindPathMethod,
  navNearestPointMethod,
  navPolygonsMethod,
  navStatsMethod,
  stepNavAgents,
} from "./nav/nav.ts";
export {
  type BakedNavMesh,
  bakeNavMesh,
  initNavWasm,
  type NavMeshBakeSettings,
  type NavMeshPoly,
  type NavMeshStats,
  type NavNearestPoint,
} from "./nav/nav-wasm.ts";
export type { PhysicsBody, PhysicsStats } from "./protocol.ts";
export {
  PhysicsQueries,
  type Pose,
  type Pose2D,
  type QueryFilter,
  type QueryHit,
  type QueryHit2D,
  type QueryShape,
  type QueryShape2D,
} from "./queries.ts";
export {
  BlockingVolume,
  NavBoundsVolume,
  NavModifierVolume,
  PhysicsVolume,
  PhysicsVolumeFlag,
  PhysicsVolumeSet,
};

/** Applied at every Physics Step until changed: force in N, torque in N·m, in world space. */
export interface ExternalForce {
  force: Tuple<number, 3>;
  torque: Tuple<number, 3>;
}

export const ExternalForce: ComponentOf<ExternalForce> = defineComponent("icicle.ExternalForce", {
  force: vec3f,
  torque: vec3f,
});

/** Applied at the next Physics Step, then cleared: linear in N·s, angular in N·m·s, in world space. */
export interface ExternalImpulse {
  linear: Tuple<number, 3>;
  angular: Tuple<number, 3>;
}

export const ExternalImpulse: ComponentOf<ExternalImpulse> = defineComponent(
  "icicle.ExternalImpulse",
  { linear: vec3f, angular: vec3f },
);

/** Velocity in the XY plane: m/s, and rad/s about Z. */
export interface Velocity2D {
  linear: Tuple<number, 2>;
  angular: number;
}

export const Velocity2D: ComponentOf<Velocity2D> = defineComponent("icicle.Velocity2D", {
  linear: vec2f,
  angular: f32,
});

/** A Rigid Body in the XY plane; it moves in x, y and about Z, and never touches 3D Rigid Bodies. */
export type RigidBody2D = RigidBody;

export const RigidBody2D: ComponentOf<RigidBody2D> = defineComponent(
  "icicle.RigidBody2D",
  rigidBodyFields(),
  { requires: [Velocity2D, PhysicsHandle, StepPoses], track: true },
);

/** A Collider in the XY plane of a 2D Rigid Body on the same Entity. */
export interface Collider2D extends Surface {
  shape: "circle" | "box" | "capsule" | "polygon";
  halfExtents: Tuple<number, 2>;
  radius: number;
  /** Half the length of a capsule's straight part, along Y. */
  halfHeight: number;
  /** A convex polygon's corners; only the first `vertexCount` count. */
  vertices: Tuple<Tuple<number, 2>, 8>;
  vertexCount: number;
}

export const Collider2D: ComponentOf<Collider2D> = defineComponent(
  "icicle.Collider2D",
  {
    shape: enumOf("circle", "box", "capsule", "polygon"),
    halfExtents: vec2f.default([0.5, 0.5]).bounds({ min: 0 }),
    radius: f32.default(0.5).bounds({ min: 0 }),
    halfHeight: f32.default(0.5).bounds({ min: 0 }),
    vertices: array(vec2f, 8),
    vertexCount: u32,
    ...surfaceFields(),
  },
  { track: true },
);

/** Like ExternalForce, in the XY plane: torque is about Z. */
export interface ExternalForce2D {
  force: Tuple<number, 2>;
  torque: number;
}

export const ExternalForce2D: ComponentOf<ExternalForce2D> = defineComponent(
  "icicle.ExternalForce2D",
  { force: vec2f, torque: f32 },
);

/** Like ExternalImpulse, in the XY plane: angular is about Z. */
export interface ExternalImpulse2D {
  linear: Tuple<number, 2>;
  angular: number;
}

export const ExternalImpulse2D: ComponentOf<ExternalImpulse2D> = defineComponent(
  "icicle.ExternalImpulse2D",
  { linear: vec2f, angular: f32 },
);

/** Acceleration of gravity in m/s²; 2D Rigid Bodies use its x and y. */
export interface Gravity {
  value: Tuple<number, 3>;
}

export const Gravity: ResourceOf<Gravity> = defineResource("icicle.Gravity", {
  value: vec3f.default([0, -9.81, 0]),
});

/** How the Physics Step runs: `collisionSteps` collision passes per step. */
export interface PhysicsSettings {
  collisionSteps: number;
}

export const PhysicsSettings: ResourceOf<PhysicsSettings> = defineResource(
  "icicle.PhysicsSettings",
  { collisionSteps: u32.default(1) },
);

/**
 * Two Colliders began touching or overlapping, where either is a Sensor or asks for events. One per
 * pair of Rigid Bodies, with `a` < `b`, sorted by (a, b); `normal` points from a to b. `flags` has
 * `ColliderFlags.sensor` when either is a Sensor.
 */
export interface CollisionStarted {
  a: Entity;
  b: Entity;
  point: Tuple<number, 3>;
  normal: Tuple<number, 3>;
  flags: number;
}

export const CollisionStarted: MessageOf<CollisionStarted> = defineMessage(
  "icicle.CollisionStarted",
  {
    a: entity,
    b: entity,
    point: vec3f,
    normal: vec3f,
    flags: u32,
  },
);

/** Two Colliders that started a collision stopped touching, or one of them is gone; ordered like CollisionStarted. */
export interface CollisionEnded {
  a: Entity;
  b: Entity;
  flags: number;
}

export const CollisionEnded: MessageOf<CollisionEnded> = defineMessage("icicle.CollisionEnded", {
  a: entity,
  b: entity,
  flags: u32,
});

// Empty slots the Backend replaces by id; replacing keeps their place in the Set and their order.
const prepare = defineSystem({
  id: "icicle.physics.prepare",
  on: FixedUpdate,
  in: [PhysicsSet],
  run() {},
});
const step = defineSystem({
  id: "icicle.physics.step",
  on: FixedUpdate,
  in: [PhysicsSet],
  after: [prepare],
  run() {},
});
const writeback = defineSystem({
  id: "icicle.physics.writeback",
  on: FixedUpdate,
  in: [PhysicsSet],
  after: [step],
  run() {},
});

type TransformRow = RowWords<typeof Transform>;
type PosesRow = RowWords<typeof StepPoses>;
/** Whether `n` values are the same; -0 is not 0, and NaN is itself. */
const same = (a: Float32Array, aAt: number, b: Float32Array, bAt: number, n: number): boolean => {
  for (let i = 0; i < n; i++) if (!Object.is(a[aAt + i], b[bAt + i])) return false;
  return true;
};
const copy = (from: Float32Array, at: number, to: Float32Array, toAt: number, n: number): void => {
  for (let i = 0; i < n; i++) to[toAt + i] = from[at + i] as number;
};
/** Whether the Transform is still the pose of the latest Physics Step. */
const atStep = (t: TransformRow, p: PosesRow): boolean =>
  same(t.f32, t.at.translation, p.f32, p.at.translation, 3) &&
  same(t.f32, t.at.rotation, p.f32, p.at.rotation, 4);
/** Whether the latest Physics Step left the pose as it was. */
const atRest = ({ f32, at }: PosesRow): boolean =>
  same(f32, at.previousTranslation, f32, at.translation, 3) &&
  same(f32, at.previousRotation, f32, at.rotation, 4);

/** The index of `static` among the kinds of both RigidBody and RigidBody2D. */
const STATIC = 0;

const record = defineSystem({
  id: "icicle.physics.record",
  on: FixedUpdate,
  in: [PhysicsSet],
  after: [writeback],
  params: {
    bodies: query([read(RigidBody), read(Transform), read(StepPoses)]),
    bodies2d: query([read(RigidBody2D), read(Transform), read(StepPoses)]),
    characters: query([read(CharacterController), read(Transform), read(StepPoses)]),
    characters2d: query([read(CharacterController2D), read(Transform), read(StepPoses)]),
    // Only stores reach this write Query, so resting bodies leave their Chunks unchanged.
    poses: query([write(StepPoses)]),
  },
  run({ bodies, bodies2d, characters, characters2d, poses }) {
    const p = poses.row(StepPoses);
    const { previousTranslation, previousRotation, translation, rotation } = p.at;
    const remember = (
      q: Pick<Query, "forEachChunk">,
      body: RowWords<ComponentOf<{ kind: string }>> | undefined,
      t: TransformRow,
    ) =>
      q.forEachChunk((chunk, from, to) => {
        for (let i = from; i < to; i++) {
          if (body) {
            body.load(chunk, i);
            if (body.u32[body.at.kind] === STATIC) continue;
          }
          t.load(chunk, i);
          p.load(chunk, i);
          if (atRest(p) && atStep(t, p)) continue;
          const { f32 } = p;
          // Before the first Physics Step there is no pose to move from.
          let first = true;
          for (let k = 0; k < 4; k++) first &&= f32[rotation + k] === 0;
          if (first) {
            copy(t.f32, t.at.translation, f32, translation, 3);
            copy(t.f32, t.at.rotation, f32, rotation, 4);
          }
          copy(f32, translation, f32, previousTranslation, 3);
          copy(f32, rotation, f32, previousRotation, 4);
          copy(t.f32, t.at.translation, f32, translation, 3);
          copy(t.f32, t.at.rotation, f32, rotation, 4);
          p.store(chunk, i);
        }
      });
    remember(bodies, bodies.row(RigidBody), bodies.row(Transform));
    remember(bodies2d, bodies2d.row(RigidBody2D), bodies2d.row(Transform));
    remember(characters, undefined, characters.row(Transform));
    remember(characters2d, undefined, characters2d.row(Transform));
  },
});

const shownTranslation: Tuple<number, 3> = [0, 0, 0];
const shownRotation: Tuple<number, 4> = [0, 0, 0, 0];
const shownScale: Tuple<number, 3> = [0, 0, 0];
/** Reused for each body: the Transform it shows. */
const shown: Transform = {
  translation: shownTranslation,
  rotation: shownRotation,
  scale: shownScale,
};

// Inside icicle.transform, so whatever reads GlobalTransform after the set sees interpolated poses;
// after the Pose Modifiers, so it moves the subtrees they posed along with each body.
const interpolate = defineSystem({
  id: "icicle.physics.interpolate",
  on: PostUpdate,
  in: ["icicle.transform"],
  after: ["icicle.transform.propagate", POSE],
  edit: "skip",
  params: {
    fixed: res(FixedTime),
    hierarchy: hierarchy(),
    // A child moves with its parent, which its StepPoses leave out.
    bodies: query([read(Transform), read(StepPoses), read(GlobalTransform)], {
      without: [ChildOf],
    }),
    // Only stores reach this write Query, so only the Chunks of redrawn Entities count as changed.
    globals: query([read(Transform), write(GlobalTransform)]),
  },
  run({ fixed, hierarchy, bodies, globals }) {
    const a = fixed.step > 0 ? fixed.accumulator / fixed.step : 0;
    const t = bodies.row(Transform);
    const p = bodies.row(StepPoses);
    const g = globals.row(GlobalTransform);
    const at = g.at.matrix;
    bodies.forEachChunk((chunk, from, to) => {
      for (let i = from; i < to; i++) {
        t.load(chunk, i);
        p.load(chunk, i);
        // Moved since the latest Physics Step, or never stepped: it shows its Transform.
        if (!atStep(t, p)) continue;
        for (let k = 0; k < 3; k++) {
          shownTranslation[k] = t.f32[t.at.translation + k] as number;
          shownScale[k] = t.f32[t.at.scale + k] as number;
        }
        for (let k = 0; k < 4; k++) shownRotation[k] = t.f32[t.at.rotation + k] as number;
        if (!atRest(p)) {
          const { f32 } = p;
          let dot = 0;
          for (let k = 0; k < 3; k++) {
            const was = f32[p.at.previousTranslation + k] as number;
            shownTranslation[k] = was + ((f32[p.at.translation + k] as number) - was) * a;
          }
          for (let k = 0; k < 4; k++) {
            dot += (f32[p.at.previousRotation + k] as number) * (f32[p.at.rotation + k] as number);
          }
          // q and -q are the same rotation; blend toward the nearer one.
          const sign = dot < 0 ? -a : a;
          for (let k = 0; k < 4; k++) {
            const was = f32[p.at.previousRotation + k] as number;
            shownRotation[k] = was * (1 - a) + (f32[p.at.rotation + k] as number) * sign;
          }
          const [x, y, z, w] = shownRotation;
          const n = Math.hypot(x, y, z, w);
          for (let k = 0; k < 4; k++) shownRotation[k] = (shownRotation[k] as number) / n;
        }
        const m = globalMatrix(shown);
        g.load(chunk, i);
        let moved = false;
        for (let k = 0; k < 12; k++) {
          const to = Math.fround(m[k] as number);
          moved ||= to !== g.f32[at + k];
          g.f32[at + k] = to;
        }
        if (!moved) continue;
        g.store(chunk, i);
        const e = chunk.entities[i] as Entity;
        if (!hierarchy.hasChildren(e)) continue;
        const matrix = g.f32.subarray(at, at + 12);
        hierarchy.forEachChild(e, (child) => placeSubtree(child, globals, hierarchy, matrix));
      }
    });
  },
});

/** The backend-neutral physics contract; an App also needs a Backend that provides `icicle.physics`. */
export const PhysicsPlugin: Plugin = definePlugin({
  name: "icicle.physics",
  requires: ["icicle.physics", TransformPlugin, VolumePlugin],
  register: [
    StepPoses,
    PhysicsHandle,
    Velocity,
    RigidBody,
    Collider,
    ExternalForce,
    ExternalImpulse,
    Velocity2D,
    RigidBody2D,
    Collider2D,
    ExternalForce2D,
    ExternalImpulse2D,
    CharacterMove,
    CharacterState,
    CharacterController,
    CharacterMove2D,
    CharacterState2D,
    CharacterController2D,
    PhysicsJoint,
    PhysicsVolume,
    BlockingVolume,
    physicsMethods,
    Gravity,
    PhysicsSettings,
    PhysicsQueries,
    CollisionStarted,
    CollisionEnded,
    PhysicsSet,
    PhysicsVolumeSet,
    syncBlockingVolumes,
    createApplyPhysicsVolumesSystem(Gravity),
    prepare,
    step,
    writeback,
    record,
    interpolate,
  ],
});
