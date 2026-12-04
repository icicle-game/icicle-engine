import {
  ChildOf,
  type ComponentOf,
  defineComponent,
  defineMethod,
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  enumOf,
  FixedTime,
  FixedUpdate,
  f32,
  type MethodOf,
  type ObjectResource,
  type Optional,
  type PlacedSystem,
  type Plugin,
  query,
  read,
  res,
  schema,
  Transform,
  TransformPlugin,
  type Tuple,
  u32,
  VolumePlugin,
  vec3f,
  type World,
  write,
} from "@icicle-engine/core";
import { Collider, ColliderFlags, PhysicsSet, RigidBody } from "../bodies.ts";
import { CharacterMove } from "../character.ts";
import {
  filterNavTrianglesByVolumes,
  NavBoundsVolume,
  NavModifierVolume,
  PhysicsVolumeSet,
} from "../volumes.ts";
import {
  type BakedNavMesh,
  bakeNavMesh,
  initNavWasm,
  type NavMeshBakeSettings,
} from "./nav-wasm.ts";

export type NavAgentStatus = "idle" | "moving" | "arrived" | "unreachable";

/** Navigational steering agent that follows NavMesh paths toward `target`. */
export interface NavAgent {
  target: Tuple<number, 3>;
  /** Desired horizontal movement speed in m/s. */
  speed: number;
  /** Distance threshold in meters at which the agent considers itself arrived. */
  stoppingDistance: number;
  /** Non-zero when actively steering toward `target`. */
  active: number;
}

/** Derived navigation status updated each FixedUpdate Step. */
export interface NavAgentState {
  status: NavAgentStatus;
  remainingDistance: number;
  nextWaypoint: Tuple<number, 3>;
}

export const NavAgentState: ComponentOf<NavAgentState> = defineComponent(
  "icicle.NavAgentState",
  {
    status: enumOf("idle", "moving", "arrived", "unreachable"),
    remainingDistance: f32,
    nextWaypoint: vec3f,
  },
  { derived: true },
);

export const NavAgent: ComponentOf<NavAgent> = defineComponent(
  "icicle.NavAgent",
  {
    target: vec3f,
    speed: f32.default(4).bounds({ min: 0 }),
    stoppingDistance: f32.default(0.25).bounds({ min: 0.01 }),
    active: u32,
  },
  { requires: [NavAgentState, Transform] },
);

/** Runtime NavMesh resource holding the active baked `BakedNavMesh` handle. */
export interface NavMeshStore {
  mesh: Optional<BakedNavMesh>;
  set(mesh: Optional<BakedNavMesh>): void;
  dispose(): void;
}

export const NavMesh: ObjectResource<NavMeshStore> = defineObjectResource<NavMeshStore>(
  "icicle.NavMesh",
  { state: false },
);

function createNavMeshStore(): NavMeshStore {
  let current: Optional<BakedNavMesh>;
  return {
    get mesh() {
      return current;
    },
    set mesh(v: Optional<BakedNavMesh>) {
      current?.dispose();
      current = v;
    },
    set(next) {
      current?.dispose();
      current = next;
    },
    dispose() {
      current?.dispose();
      current = undefined;
    },
  };
}

/** Composes local point `(x, y, z)` through `Transform` (scale → rotation → translation). */
function applyLocalTransform(
  p: readonly [number, number, number],
  tf: Readonly<Transform>,
): [number, number, number] {
  const sx = p[0] * tf.scale[0];
  const sy = p[1] * tf.scale[1];
  const sz = p[2] * tf.scale[2];
  const [qx, qy, qz, qw] = tf.rotation;
  const ix = qw * sx + qy * sz - qz * sy;
  const iy = qw * sy + qz * sx - qx * sz;
  const iz = qw * sz + qx * sy - qy * sx;
  const iw = -qx * sx - qy * sy - qz * sz;
  return [
    ix * qw + iw * -qx + iy * -qz - iz * -qy + tf.translation[0],
    iy * qw + iw * -qy + iz * -qx - ix * -qz + tf.translation[1],
    iz * qw + iw * -qz + ix * -qy - iy * -qx + tf.translation[2],
  ];
}

/** Transforms local point `p` to world space along the Entity's `ChildOf` hierarchy (works pre-Step too). */
function toWorldPoint(
  world: World,
  entity: Entity,
  p: readonly [number, number, number],
): [number, number, number] {
  let out: [number, number, number] = [p[0], p[1], p[2]];
  let cur: Optional<Entity> = entity;
  while (cur !== undefined) {
    const tf = world.get(cur, Transform);
    if (tf) out = applyLocalTransform(out, tf);
    cur = world.get(cur, ChildOf)?.parent;
  }
  return out;
}

function pushQuad(
  out: number[],
  a: readonly [number, number, number],
  b: readonly [number, number, number],
  c: readonly [number, number, number],
  d: readonly [number, number, number],
): void {
  // CCW triangles (a, b, c) and (a, c, d)
  out.push(a[0], a[1], a[2], b[0], b[1], b[2], c[0], c[1], c[2]);
  out.push(a[0], a[1], a[2], c[0], c[1], c[2], d[0], d[1], d[2]);
}

/** Collects world-space triangles (respecting Hierarchy & scale) from all static non-sensor Colliders. */
export function collectStaticColliderTriangles(world: World): Float32Array {
  const tris: number[] = [];
  world
    .query(query([read(RigidBody), read(Collider), read(Transform)]))
    .forEach((rb, col, _tf, entity) => {
      if (rb.kind !== "static") return;
      if ((col.flags & ColliderFlags.sensor) !== 0) return;
      let hx: number;
      let hy: number;
      let hz: number;
      if (col.shape === "box") {
        hx = col.halfExtents[0];
        hy = col.halfExtents[1];
        hz = col.halfExtents[2];
      } else if (col.shape === "sphere") {
        hx = hy = hz = col.radius;
      } else {
        hx = hz = col.radius;
        hy = col.halfHeight + (col.shape === "capsule" ? col.radius : 0);
      }

      const v000 = toWorldPoint(world, entity, [-hx, -hy, -hz]);
      const v100 = toWorldPoint(world, entity, [hx, -hy, -hz]);
      const v110 = toWorldPoint(world, entity, [hx, hy, -hz]);
      const v010 = toWorldPoint(world, entity, [-hx, hy, -hz]);
      const v001 = toWorldPoint(world, entity, [-hx, -hy, hz]);
      const v101 = toWorldPoint(world, entity, [hx, -hy, hz]);
      const v111 = toWorldPoint(world, entity, [hx, hy, hz]);
      const v011 = toWorldPoint(world, entity, [-hx, hy, hz]);

      // +Y top (CCW looking from +Y -> normal = +Y)
      pushQuad(tris, v010, v011, v111, v110);
      // -Y bottom
      pushQuad(tris, v000, v100, v101, v001);
      // +X right
      pushQuad(tris, v100, v110, v111, v101);
      // -X left
      pushQuad(tris, v000, v001, v011, v010);
      // +Z front
      pushQuad(tris, v001, v101, v111, v011);
      // -Z back
      pushQuad(tris, v000, v010, v110, v100);
    });
  return filterNavTrianglesByVolumes(world, tris);
}

/** Bakes the world's static `Collider` geometry into `NavMesh` using the native Rust/Wasm baker. */
export function bakeNavMeshFromWorld(
  world: World,
  settings: NavMeshBakeSettings = {},
): BakedNavMesh {
  const tris = collectStaticColliderTriangles(world);
  const baked = bakeNavMesh(tris, settings);
  const store = world.resource(NavMesh);
  if (store) store.set(baked);
  return baked;
}

/**
 * Steers `NavAgent` entities along the active `NavMesh` in `FixedUpdate`, running before
 * `PhysicsSet` so `CharacterMove` velocities apply on the very same Physics Step with no lag.
 */
export const stepNavAgents: PlacedSystem = defineSystem({
  id: "icicle.nav.step",
  on: FixedUpdate,
  before: [PhysicsVolumeSet, PhysicsSet],
  edit: "skip",
  pinned: true,
  params: {
    store: res(NavMesh),
    fixed: res(FixedTime),
    agents: query([read(NavAgent), write(NavAgentState), write(Transform)]),
    moves: query([write(CharacterMove)]),
  },
  run({ store, fixed, agents, moves }) {
    const dt = fixed.step;
    const entities: Entity[] = [];
    agents.forEach((_agent, _state, _tf, entity) => {
      entities.push(entity);
    });
    entities.sort((a, b) => a - b);

    for (const entity of entities) {
      const row = agents.get(entity);
      if (!row) continue;
      const [agent, state, tf] = row;
      const pos: Tuple<number, 3> = [tf.translation[0], tf.translation[1], tf.translation[2]];
      const target: Tuple<number, 3> = [agent.target[0], agent.target[1], agent.target[2]];
      const moveRow = moves.get(entity);
      const move = moveRow?.[0];

      if (agent.active === 0) {
        state.status = "idle";
        state.remainingDistance = 0;
        state.nextWaypoint = pos;
        continue;
      }

      const distToGoal = Math.hypot(target[0] - pos[0], target[2] - pos[2]);
      if (distToGoal <= agent.stoppingDistance) {
        state.status = "arrived";
        state.remainingDistance = distToGoal;
        state.nextWaypoint = target;
        if (move) {
          move.velocity = [0, move.velocity[1], 0];
        }
        continue;
      }

      const mesh = store.mesh;
      if (!mesh) {
        state.status = "unreachable";
        state.remainingDistance = 0;
        state.nextWaypoint = pos;
        continue;
      }

      const path = mesh.findPath(pos, target);
      if (path.length < 2) {
        state.status = "unreachable";
        state.remainingDistance = 0;
        state.nextWaypoint = pos;
        continue;
      }

      let wpIdx = 1;
      let wp = path[1] as Tuple<number, 3>;
      while (wpIdx + 1 < path.length) {
        const d = Math.hypot(wp[0] - pos[0], wp[2] - pos[2]);
        if (d > 0.05) break;
        wpIdx++;
        wp = path[wpIdx] as Tuple<number, 3>;
      }

      let remaining = Math.hypot(wp[0] - pos[0], wp[2] - pos[2]);
      for (let i = wpIdx; i + 1 < path.length; i++) {
        const p0 = path[i] as Tuple<number, 3>;
        const p1 = path[i + 1] as Tuple<number, 3>;
        remaining += Math.hypot(p1[0] - p0[0], p1[2] - p0[2]);
      }

      const dx = wp[0] - pos[0];
      const dz = wp[2] - pos[2];
      const len = Math.hypot(dx, dz);
      const vx = len > 1e-5 ? (dx / len) * agent.speed : 0;
      const vz = len > 1e-5 ? (dz / len) * agent.speed : 0;

      if (move) {
        move.velocity = [vx, move.velocity[1], vz];
      } else {
        const stepDist = Math.min(len, agent.speed * dt);
        const nx = len > 1e-5 ? pos[0] + (dx / len) * stepDist : pos[0];
        const nz = len > 1e-5 ? pos[2] + (dz / len) * stepDist : pos[2];
        tf.translation = [nx, wp[1], nz];
      }

      state.status = "moving";
      state.remainingDistance = remaining;
      state.nextWaypoint = wp;
    }
  },
});

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "nav.bake": {
      readonly params: {
        readonly cellSize?: Optional<number>;
        readonly agentRadius?: Optional<number>;
        readonly agentHeight?: Optional<number>;
        readonly maxClimb?: Optional<number>;
        readonly maxSlopeAngle?: Optional<number>;
      };
      readonly result: {
        readonly polygons: number;
        readonly portals: number;
        readonly backend: string;
      };
    };
    "nav.find_path": {
      readonly params: {
        readonly start: number[];
        readonly goal: number[];
        readonly maxPoints?: Optional<number>;
      };
      readonly result: { readonly points: number[][] };
    };
    "nav.nearest_point": {
      readonly params: { readonly point: number[] };
      readonly result: {
        readonly found: boolean;
        readonly point?: Optional<number[]>;
        readonly polyIndex?: Optional<number>;
      };
    };
    "nav.stats": {
      readonly params: Record<string, never>;
      readonly result: {
        readonly baked: boolean;
        readonly polygons: number;
        readonly portals: number;
        readonly backend: string;
      };
    };
    "nav.polygons": {
      readonly params: Record<string, never>;
      readonly result: {
        readonly polygons: {
          readonly minX: number;
          readonly maxX: number;
          readonly minZ: number;
          readonly maxZ: number;
          readonly y: number;
        }[];
      };
    };
    "nav.clear": {
      readonly params: Record<string, never>;
      readonly result: { readonly cleared: boolean };
    };
  }
}

export const navBakeMethod: MethodOf<"nav.bake"> = defineMethod({
  id: "nav.bake",
  summary: "Bakes the World's static Colliders into the active NavMesh via native Rust/Wasm.",
  effect: "write",
  params: schema.object({
    cellSize: schema.optional(schema.number()),
    agentRadius: schema.optional(schema.number()),
    agentHeight: schema.optional(schema.number()),
    maxClimb: schema.optional(schema.number()),
    maxSlopeAngle: schema.optional(schema.number()),
  }),
  result: schema.object({
    polygons: schema.number(),
    portals: schema.number(),
    backend: schema.string(),
  }),
  handle(params, app) {
    const baked = bakeNavMeshFromWorld(app.world, params);
    return baked.stats();
  },
});

export const navFindPathMethod: MethodOf<"nav.find_path"> = defineMethod({
  id: "nav.find_path",
  summary: "Computes a smoothed 3D NavMesh path from start to goal.",
  effect: "read",
  params: schema.object({
    start: schema.array(schema.number()),
    goal: schema.array(schema.number()),
    maxPoints: schema.optional(schema.integer(1)),
  }),
  result: schema.object({ points: schema.array(schema.array(schema.number())) }),
  handle(params, app) {
    const mesh = app.world.resource(NavMesh)?.mesh;
    if (!mesh) return { points: [] };
    const s: [number, number, number] = [
      params.start[0] ?? 0,
      params.start[1] ?? 0,
      params.start[2] ?? 0,
    ];
    const g: [number, number, number] = [
      params.goal[0] ?? 0,
      params.goal[1] ?? 0,
      params.goal[2] ?? 0,
    ];
    return { points: mesh.findPath(s, g, params.maxPoints).map((p) => [p[0], p[1], p[2]]) };
  },
});

export const navNearestPointMethod: MethodOf<"nav.nearest_point"> = defineMethod({
  id: "nav.nearest_point",
  summary: "Projects a 3D point onto the nearest walkable NavMesh polygon.",
  effect: "read",
  params: schema.object({ point: schema.array(schema.number()) }),
  result: schema.object({
    found: schema.boolean(),
    point: schema.optional(schema.array(schema.number())),
    polyIndex: schema.optional(schema.number()),
  }),
  handle(params, app) {
    const mesh = app.world.resource(NavMesh)?.mesh;
    if (!mesh) return { found: false };
    const hit = mesh.nearestPoint([
      params.point[0] ?? 0,
      params.point[1] ?? 0,
      params.point[2] ?? 0,
    ]);
    if (!hit) return { found: false };
    return {
      found: true,
      point: [hit.point[0], hit.point[1], hit.point[2]],
      polyIndex: hit.polyIndex,
    };
  },
});

export const navStatsMethod: MethodOf<"nav.stats"> = defineMethod({
  id: "nav.stats",
  summary: "Reports polygon and portal counts of the active baked NavMesh.",
  effect: "read",
  params: schema.object({}),
  result: schema.object({
    baked: schema.boolean(),
    polygons: schema.number(),
    portals: schema.number(),
    backend: schema.string(),
  }),
  handle(_params, app) {
    const mesh = app.world.resource(NavMesh)?.mesh;
    if (!mesh) return { baked: false, polygons: 0, portals: 0, backend: "rust-wasm" };
    return { baked: true, ...mesh.stats() };
  },
});

export const navPolygonsMethod: MethodOf<"nav.polygons"> = defineMethod({
  id: "nav.polygons",
  summary: "Returns the walkable polygon rectangles of the active baked NavMesh.",
  effect: "read",
  params: schema.object({}),
  result: schema.object({
    polygons: schema.array(
      schema.object({
        minX: schema.number(),
        maxX: schema.number(),
        minZ: schema.number(),
        maxZ: schema.number(),
        y: schema.number(),
      }),
    ),
  }),
  handle(_params, app) {
    const mesh = app.world.resource(NavMesh)?.mesh;
    if (!mesh) return { polygons: [] };
    return { polygons: [...mesh.polygons()] };
  },
});

export const navClearMethod: MethodOf<"nav.clear"> = defineMethod({
  id: "nav.clear",
  summary: "Disposes and clears the active baked NavMesh.",
  effect: "write",
  params: schema.object({}),
  result: schema.object({ cleared: schema.boolean() }),
  handle(_params, app) {
    const store = app.world.resource(NavMesh);
    const had = store?.mesh !== undefined;
    store?.set(undefined);
    return { cleared: had };
  },
});

/** Registers native Rust/Wasm `NavMesh`, `NavAgent`, `NavAgentState`, steering, and `nav.*` methods. */
export const NavPlugin: Plugin = definePlugin({
  name: "icicle.nav",
  requires: [TransformPlugin, VolumePlugin],
  register: [
    NavMesh,
    NavAgentState,
    NavAgent,
    NavBoundsVolume,
    NavModifierVolume,
    stepNavAgents,
    navBakeMethod,
    navFindPathMethod,
    navNearestPointMethod,
    navStatsMethod,
    navPolygonsMethod,
    navClearMethod,
  ],
  async start({ world }) {
    await initNavWasm();
    world.insertResource(NavMesh, createNavMeshStore());
  },
  dispose({ world }) {
    world.resource(NavMesh)?.dispose();
  },
});
