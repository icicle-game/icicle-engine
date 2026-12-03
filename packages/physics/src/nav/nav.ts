import {
  type ComponentOf,
  defineComponent,
  defineMethod,
  defineObjectResource,
  definePlugin,
  defineSystem,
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
  schema,
  Transform,
  TransformPlugin,
  type Tuple,
  u32,
  vec3f,
  type World,
  world as worldParam,
} from "@icicle-engine/core";
import { Collider, ColliderFlags, RigidBody } from "../bodies.ts";
import { CharacterMove } from "../character.ts";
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

/** Rotates local point `(x, y, z)` by quaternion `(qx, qy, qz, qw)` and translates by `(tx, ty, tz)`. */
function xform(
  x: number,
  y: number,
  z: number,
  q: readonly [number, number, number, number],
  t: readonly [number, number, number],
): [number, number, number] {
  const [qx, qy, qz, qw] = q;
  const ix = qw * x + qy * z - qz * y;
  const iy = qw * y + qz * x - qx * z;
  const iz = qw * z + qx * y - qy * x;
  const iw = -qx * x - qy * y - qz * z;
  return [
    ix * qw + iw * -qx + iy * -qz - iz * -qy + t[0],
    iy * qw + iw * -qy + iz * -qx - ix * -qz + t[1],
    iz * qw + iw * -qz + ix * -qy - iy * -qx + t[2],
  ];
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

/** Collects world-space triangles from all static non-sensor `RigidBody` + `Collider` entities in `world`. */
export function collectStaticColliderTriangles(world: World): Float32Array {
  const tris: number[] = [];
  world.query(query([read(RigidBody), read(Collider), read(Transform)])).forEach((rb, col, tf) => {
    if (rb.kind !== "static") return;
    if ((col.flags & ColliderFlags.sensor) !== 0) return;
    const t: [number, number, number] = [tf.translation[0], tf.translation[1], tf.translation[2]];
    const q: [number, number, number, number] = [
      tf.rotation[0],
      tf.rotation[1],
      tf.rotation[2],
      tf.rotation[3],
    ];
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

    const v000 = xform(-hx, -hy, -hz, q, t);
    const v100 = xform(hx, -hy, -hz, q, t);
    const v110 = xform(hx, hy, -hz, q, t);
    const v010 = xform(-hx, hy, -hz, q, t);
    const v001 = xform(-hx, -hy, hz, q, t);
    const v101 = xform(hx, -hy, hz, q, t);
    const v111 = xform(hx, hy, hz, q, t);
    const v011 = xform(-hx, hy, hz, q, t);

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
  return new Float32Array(tris);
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

export const stepNavAgents: PlacedSystem = defineSystem({
  id: "icicle.nav.step",
  on: FixedUpdate,
  edit: "skip",
  pinned: true,
  params: { world: worldParam() },
  run({ world }) {
    const store = world.resource(NavMesh);
    const mesh = store?.mesh;
    const dt = world.resource(FixedTime).step;

    const agents: Array<{
      readonly entity: number;
      readonly target: Tuple<number, 3>;
      readonly speed: number;
      readonly stoppingDistance: number;
      readonly active: number;
      readonly pos: Tuple<number, 3>;
    }> = [];

    world.query(query([read(NavAgent), read(Transform)])).forEach((agent, tf, entity) => {
      agents.push({
        entity,
        target: [agent.target[0], agent.target[1], agent.target[2]],
        speed: agent.speed,
        stoppingDistance: agent.stoppingDistance,
        active: agent.active,
        pos: [tf.translation[0], tf.translation[1], tf.translation[2]],
      });
    });

    agents.sort((a, b) => a.entity - b.entity);

    for (const a of agents) {
      const hasCharMove = world.get(a.entity, CharacterMove) !== undefined;
      if (a.active === 0) {
        world.insert(a.entity, NavAgentState, {
          status: "idle",
          remainingDistance: 0,
          nextWaypoint: a.pos,
        });
        continue;
      }

      const distToGoal = Math.hypot(a.target[0] - a.pos[0], a.target[2] - a.pos[2]);
      if (distToGoal <= a.stoppingDistance) {
        world.insert(a.entity, NavAgentState, {
          status: "arrived",
          remainingDistance: distToGoal,
          nextWaypoint: a.target,
        });
        if (hasCharMove) {
          const cur = world.get(a.entity, CharacterMove);
          world.insert(a.entity, CharacterMove, {
            velocity: [0, cur?.velocity[1] ?? 0, 0],
            flags: cur?.flags ?? 0,
          });
        }
        continue;
      }

      if (!mesh) {
        world.insert(a.entity, NavAgentState, {
          status: "unreachable",
          remainingDistance: 0,
          nextWaypoint: a.pos,
        });
        continue;
      }

      const path = mesh.findPath(a.pos, a.target);
      if (path.length < 2) {
        world.insert(a.entity, NavAgentState, {
          status: "unreachable",
          remainingDistance: 0,
          nextWaypoint: a.pos,
        });
        continue;
      }

      // Pick first waypoint past a tiny epsilon from current XZ position.
      let wp = path[1] as Tuple<number, 3>;
      let wpIdx = 1;
      while (wpIdx + 1 < path.length) {
        const d = Math.hypot(wp[0] - a.pos[0], wp[2] - a.pos[2]);
        if (d > 0.05) break;
        wpIdx++;
        wp = path[wpIdx] as Tuple<number, 3>;
      }

      let remaining = Math.hypot(wp[0] - a.pos[0], wp[2] - a.pos[2]);
      for (let i = wpIdx; i + 1 < path.length; i++) {
        const p0 = path[i] as Tuple<number, 3>;
        const p1 = path[i + 1] as Tuple<number, 3>;
        remaining += Math.hypot(p1[0] - p0[0], p1[2] - p0[2]);
      }

      const dx = wp[0] - a.pos[0];
      const dz = wp[2] - a.pos[2];
      const len = Math.hypot(dx, dz);
      const vx = len > 1e-5 ? (dx / len) * a.speed : 0;
      const vz = len > 1e-5 ? (dz / len) * a.speed : 0;

      if (hasCharMove) {
        const cur = world.get(a.entity, CharacterMove);
        world.insert(a.entity, CharacterMove, {
          velocity: [vx, cur?.velocity[1] ?? 0, vz],
          flags: cur?.flags ?? 0,
        });
      } else {
        const stepDist = Math.min(len, a.speed * dt);
        const nx = len > 1e-5 ? a.pos[0] + (dx / len) * stepDist : a.pos[0];
        const nz = len > 1e-5 ? a.pos[2] + (dz / len) * stepDist : a.pos[2];
        const tf = world.get(a.entity, Transform);
        if (tf) {
          world.insert(a.entity, Transform, {
            translation: [nx, wp[1], nz],
            rotation: [tf.rotation[0], tf.rotation[1], tf.rotation[2], tf.rotation[3]],
            scale: [tf.scale[0], tf.scale[1], tf.scale[2]],
          });
        }
      }

      world.insert(a.entity, NavAgentState, {
        status: "moving",
        remainingDistance: remaining,
        nextWaypoint: wp,
      });
    }
  },
});

declare module "@icicle-engine/core" {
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
      readonly params: { readonly start: number[]; readonly goal: number[] };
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
    return { points: mesh.findPath(s, g).map((p) => [p[0], p[1], p[2]]) };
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

/** Registers native Rust/Wasm `NavMesh`, `NavAgent`, `NavAgentState`, steering, and `nav.*` methods. */
export const NavPlugin: Plugin = definePlugin({
  name: "icicle.nav",
  requires: [TransformPlugin],
  register: [
    NavMesh,
    NavAgentState,
    NavAgent,
    stepNavAgents,
    navBakeMethod,
    navFindPathMethod,
    navNearestPointMethod,
    navStatsMethod,
  ],
  async start({ world }) {
    await initNavWasm();
    world.insertResource(NavMesh, createNavMeshStore());
  },
  dispose({ world }) {
    world.resource(NavMesh)?.dispose();
  },
});
