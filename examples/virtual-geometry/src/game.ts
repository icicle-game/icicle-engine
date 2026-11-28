import {
  AssetsResource,
  type ComponentOf,
  defineComponent,
  definePlugin,
  defineSystem,
  f32,
  type Plugin,
  query,
  read,
  res,
  Startup,
  Time,
  Transform,
  Update,
  world,
  write,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { ForwardPlus, MeshRenderer, RenderPlugin, RenderPlugins } from "@icicle-engine/render";

/** Turns its Entity about the world Y axis at `speed` radians per second. */
export const Spin: ComponentOf<{ readonly speed: number }> = defineComponent("vg.Spin", {
  speed: f32.default(0.5),
});

/** Orbits and sweeps a camera through the Virtual Geometry Citadel to exercise continuous LOD and HZB culling. */
export const OrbitCamera: ComponentOf<{
  readonly minRadius: number;
  readonly maxRadius: number;
  readonly height: number;
  readonly orbitSpeed: number;
  readonly zoomSpeed: number;
  readonly targetY: number;
}> = defineComponent("vg.OrbitCamera", {
  minRadius: f32.default(6.5),
  maxRadius: f32.default(28.0),
  height: f32.default(4.8),
  orbitSpeed: f32.default(0.24),
  zoomSpeed: f32.default(0.32),
  targetY: f32.default(2.4),
});

function lookAtQuat(
  eye: readonly [number, number, number],
  target: readonly [number, number, number],
): [number, number, number, number] {
  let zx = eye[0] - target[0];
  let zy = eye[1] - target[1];
  let zz = eye[2] - target[2];
  const zLen = Math.hypot(zx, zy, zz) || 1;
  zx /= zLen;
  zy /= zLen;
  zz /= zLen;

  let xx = zz;
  let xy = 0;
  let xz = -zx;
  const xLen = Math.hypot(xx, xy, xz) || 1;
  xx /= xLen;
  xy /= xLen;
  xz /= xLen;

  const yx = zy * xz - zz * xy;
  const yy = zz * xx - zx * xz;
  const yz = zx * xy - zy * xx;

  const trace = xx + yy + zz;
  if (trace > 0) {
    const s = Math.sqrt(trace + 1.0) * 2;
    return [(yz - zy) / s, (zx - xz) / s, (xy - yx) / s, 0.25 * s];
  }
  if (xx > yy && xx > zz) {
    const s = Math.sqrt(1.0 + xx - yy - zz) * 2;
    return [0.25 * s, (xy + yx) / s, (zx + xz) / s, (yz - zy) / s];
  }
  if (yy > zz) {
    const s = Math.sqrt(1.0 + yy - xx - zz) * 2;
    return [(xy + yx) / s, 0.25 * s, (yz + zy) / s, (zx - xz) / s];
  }
  const s = Math.sqrt(1.0 + zz - xx - yy) * 2;
  return [(zx + xz) / s, (yz + zy) / s, 0.25 * s, (xy - yx) / s];
}

const spinSystem = defineSystem({
  id: "vg.spin",
  on: Update,
  params: { q: query([read(Spin), write(Transform)]), time: res(Time) },
  run({ q, time }) {
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    });
  },
});

const orbitCameraSystem = defineSystem({
  id: "vg.orbitCamera",
  on: Update,
  params: { q: query([read(OrbitCamera), write(Transform)]), time: res(Time) },
  run({ q, time }) {
    const elapsed = time.elapsed;
    q.forEach((cfg, t) => {
      const angle = Math.sin(elapsed * cfg.orbitSpeed) * 0.85;
      const zoom = 0.5 - 0.5 * Math.cos(elapsed * cfg.zoomSpeed);
      const radius = cfg.minRadius + (cfg.maxRadius - cfg.minRadius) * zoom;
      const eye: [number, number, number] = [
        Math.sin(angle) * radius,
        cfg.height + 5.2 * zoom,
        Math.cos(angle) * radius + 4.0,
      ];
      t.translation = eye;
      t.rotation = lookAtQuat(eye, [0, cfg.targetY, -18.0]);
    });
  },
});

/** Deterministic LCG for reproducible large-scale citadel placement. */
function makeRng(seed: number): () => number {
  let state = seed >>> 0;
  return () => {
    state = (Math.imul(state, 1664525) + 1013904223) >>> 0;
    return state / 0x100000000;
  };
}

const populateCitadelSystem = defineSystem({
  id: "vg.populateCitadel",
  on: Startup,
  params: { w: world() },
  run({ w }) {
    // Procedurally populate 244 additional instances (on top of the 12 base scene entities = 256 total)
    // spanning a 96m x 96m terraced sculpture citadel for multi-million-triangle virtual geometry stress.
    const assets = w.resource(AssetsResource);
    if (!assets) return;

    const knotMesh = assets.load("icicle.mesh:models/sculptures.glb#mesh/TorusKnot");
    const sphereMesh = assets.load("icicle.mesh:models/sculptures.glb#mesh/DisplacedSphere");
    const boxMesh = assets.load("icicle.mesh:models/sculptures.glb#mesh/Box");
    const wallMat = assets.load("icicle.material:materials/wall.imaterial");
    const floorMat = assets.load("icicle.material:materials/floor.imaterial");

    const rng = makeRng(0x1c1c1e04);
    const spawnInst = (
      mesh: ReturnType<typeof assets.load>,
      translation: [number, number, number],
      scale: [number, number, number],
      material?: ReturnType<typeof assets.load>,
      spinSpeed = 0,
    ) => {
      const yaw = rng() * Math.PI * 2;
      const rot: [number, number, number, number] = [
        0,
        Math.sin(yaw * 0.5),
        0,
        Math.cos(yaw * 0.5),
      ];
      const meshData = material ? { mesh, material } : { mesh };
      const txData = { translation, scale, rotation: rot };
      if (spinSpeed !== 0) {
        w.spawn([MeshRenderer, meshData], [Transform, txData], [Spin, { speed: spinSpeed }]);
      } else {
        w.spawn([MeshRenderer, meshData], [Transform, txData]);
      }
    };

    // 1. Grand Plaza Terrace Extension & Elevated Tiers (4 structural decks)
    spawnInst(boxMesh, [0, -0.35, -34], [110, 0.4, 96], floorMat);
    spawnInst(boxMesh, [0, 2.4, -44], [64, 0.5, 22], floorMat);
    spawnInst(boxMesh, [-32, 3.6, -24], [14, 0.5, 42], floorMat);
    spawnInst(boxMesh, [32, 3.6, -24], [14, 0.5, 42], floorMat);

    // 2. Multi-Layer HZB Occluder Walls & Colonnade Arch Pillars (24 architectural occluders)
    for (let i = 0; i < 6; i++) {
      const z = -6 - i * 10;
      spawnInst(boxMesh, [-14, 3.2, z], [1.6, 6.8, 1.6], wallMat);
      spawnInst(boxMesh, [14, 3.2, z], [1.6, 6.8, 1.6], wallMat);
    }
    for (let i = 0; i < 6; i++) {
      const z = -12 - i * 9;
      spawnInst(boxMesh, [-24, 4.4, z], [5.2, 5.4, 0.7], wallMat);
      spawnInst(boxMesh, [24, 4.4, z], [5.2, 5.4, 0.7], wallMat);
    }

    // 3. Dense Multi-Tier Cluster DAG Sculpture Array (14 x 12 = 168 ground & mid-tier sculptures)
    for (let row = 0; row < 12; row++) {
      const z = -4.5 - row * 5.2;
      for (let col = 0; col < 14; col++) {
        const x = (col - 6.5) * 5.8 + (row % 2 === 0 ? 0.6 : -0.6);
        if (Math.abs(x) < 2.4 && z > -16) {
          spawnInst(
            (row + col) % 2 === 0 ? knotMesh : sphereMesh,
            [x * 4.2, 5.2 + (row % 3) * 1.4, -36 - row * 2.2],
            [1.6, 1.6, 1.6],
            undefined,
            (row + col) % 2 === 0 ? 0.35 : -0.3,
          );
          continue;
        }
        const isKnot = (row * 3 + col) % 2 === 0;
        const s = 0.85 + rng() * 0.85;
        const tierY = Math.abs(x) > 25 ? 4.8 : z < -34 ? 3.8 : 1.05 * s;
        const spin = (row + col) % 4 === 0 ? (isKnot ? 0.42 : -0.35) : 0;
        spawnInst(isKnot ? knotMesh : sphereMesh, [x, tierY, z], [s, s, s], undefined, spin);
      }
    }

    // 4. Monumental Elevated Sanctuary Towers & Crown Sculptures (48 towering distant LOD specimens)
    for (let i = 0; i < 48; i++) {
      const ring = i < 24 ? 0 : 1;
      const idx = i % 24;
      const angle = (idx / 24) * Math.PI * 1.6 - Math.PI * 0.8;
      const dist = ring === 0 ? 34 + (idx % 3) * 4.5 : 48 + (idx % 4) * 5.0;
      const x = Math.sin(angle) * dist;
      const z = -22 - Math.cos(angle) * dist * 0.85;
      const s = ring === 0 ? 2.1 + (idx % 3) * 0.35 : 2.8 + (idx % 3) * 0.5;
      const y = ring === 0 ? 4.2 + (idx % 4) * 1.6 : 6.5 + (idx % 5) * 2.1;
      spawnInst(
        i % 2 === 0 ? knotMesh : sphereMesh,
        [x, y, z],
        [s, s, s],
        undefined,
        i % 3 === 0 ? 0.25 : 0,
      );
    }
  },
});

/**
 * Large-scale Virtual Geometry Citadel: 256 total instanced high-poly Cluster DAG sculptures,
 * multi-tiered architectural colonnades, elevated sanctuaries, and deep occluder walls,
 * exercising Two-Pass Reversed-Z HZB culling, continuous Cluster DAG LOD, and page streaming.
 */
const game: Plugin = definePlugin({
  name: "vg",
  requires: [[RenderPlugin, { width: 320, height: 180 }], RenderPlugins, ImportersPlugin],
  register: [Spin, OrbitCamera, populateCitadelSystem, spinSystem, orbitCameraSystem],
  start({ world: w }) {
    const forwardPlus = w.resource(ForwardPlus);
    if (forwardPlus) {
      forwardPlus.lighting = {
        sunDirection: [0.65, 1.0, 0.55],
        sunColor: [2.8, 2.65, 2.45],
        sky: [0.3, 0.36, 0.48],
        ground: [0.12, 0.11, 0.1],
      };
    }
  },
});
export default game;
