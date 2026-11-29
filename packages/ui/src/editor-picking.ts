import {
  ChildOf,
  type Entity,
  globalMatrix,
  type Nullable,
  type Optional,
  Transform,
  type World,
} from "@icicle-engine/core";
import {
  type CameraView,
  MeshExtract,
  MeshRenderer,
  RenderHidden,
  Visibility,
} from "@icicle-engine/render";

export interface ViewportRay {
  readonly origin: readonly [number, number, number];
  readonly direction: readonly [number, number, number];
}

const DEFAULT_LOCAL_AABB: readonly number[] = [-0.5, -0.5, -0.5, 0.5, 0.5, 0.5];

/** Computes the exact world-space 3x4 row-major matrix of `entity` by composing its `ChildOf` chain. */
export function worldMatrixOfEntity(w: World, entity: Entity): Optional<readonly number[]> {
  const chain: Entity[] = [];
  let cur: Optional<Entity> = entity;
  while (cur !== undefined && w.alive(cur)) {
    chain.push(cur);
    cur = w.get(cur, ChildOf)?.parent;
  }
  let mat: Optional<readonly number[]>;
  for (let i = chain.length - 1; i >= 0; i--) {
    const tx = w.get(chain[i] as Entity, Transform);
    if (tx) mat = globalMatrix(tx, mat);
  }
  return mat;
}

/**
 * Unprojects logical window pointer coordinates `(logicalX, logicalY)` into a world-space ray
 * through `view`. Returns `undefined` when the pointer lies outside `view.viewport`.
 */
export function unprojectViewportRay(
  view: CameraView,
  logicalX: number,
  logicalY: number,
  uiScale = 1,
): Optional<ViewportRay> {
  const s = Math.max(0.5, Math.min(2.5, uiScale));
  const px = logicalX * s;
  const py = logicalY * s;
  const [vpX, vpY, vpW, vpH] = view.viewport;
  if (vpW <= 0 || vpH <= 0 || px < vpX || py < vpY || px > vpX + vpW || py > vpY + vpH) {
    return undefined;
  }
  const ndcX = ((px - vpX) / vpW) * 2 - 1;
  const ndcY = 1 - ((py - vpY) / vpH) * 2;
  const p = view.projection;
  const m = view.transform;
  const camX = m[3] ?? 0;
  const camY = m[7] ?? 0;
  const camZ = m[11] ?? 0;

  const rotateCam = (vx: number, vy: number, vz: number): [number, number, number] => [
    (m[0] ?? 1) * vx + (m[1] ?? 0) * vy + (m[2] ?? 0) * vz,
    (m[4] ?? 0) * vx + (m[5] ?? 1) * vy + (m[6] ?? 0) * vz,
    (m[8] ?? 0) * vx + (m[9] ?? 0) * vy + (m[10] ?? 1) * vz,
  ];

  // Perspective camera (`p[11] === -1`): ray originates at camera position through view-space pixel.
  if (p[11] === -1) {
    const p0 = p[0] ?? 1;
    const p5 = p[5] ?? 1;
    if (Math.abs(p0) < 1e-6 || Math.abs(p5) < 1e-6) return undefined;
    const vx = (ndcX + (p[8] ?? 0)) / p0;
    const vy = (ndcY + (p[9] ?? 0)) / p5;
    const worldDir = rotateCam(vx, vy, -1);
    const len = Math.hypot(worldDir[0], worldDir[1], worldDir[2]) || 1;
    return {
      origin: [camX, camY, camZ],
      direction: [worldDir[0] / len, worldDir[1] / len, worldDir[2] / len],
    };
  }

  // Orthographic camera: ray originates on camera near plane (`ndcZ = 1` in reverse-Z) parallel to -Z.
  const p0 = p[0] ?? 1;
  const p5 = p[5] ?? 1;
  if (Math.abs(p0) < 1e-6 || Math.abs(p5) < 1e-6) return undefined;
  const vx = (ndcX - (p[12] ?? 0)) / p0;
  const vy = (ndcY - (p[13] ?? 0)) / p5;
  const p10 = p[10] ?? 0;
  const nearVz = Math.abs(p10) > 1e-6 ? (1 - (p[14] ?? 0)) / p10 : 0;
  const off = rotateCam(vx, vy, nearVz);
  const fwd = rotateCam(0, 0, -1);
  const len = Math.hypot(fwd[0], fwd[1], fwd[2]) || 1;
  return {
    origin: [camX + off[0], camY + off[1], camZ + off[2]],
    direction: [fwd[0] / len, fwd[1] / len, fwd[2] / len],
  };
}

/** Exact Kay-Kajiya slab intersection between ray `(origin, dir)` and local-space AABB `[minX..maxZ]`. */
export function rayIntersectLocalAabb(
  origin: readonly [number, number, number],
  dir: readonly [number, number, number],
  aabb: readonly number[],
): Nullable<number> {
  let tMin = -Infinity;
  let tMax = Infinity;
  for (let i = 0; i < 3; i++) {
    const o = origin[i] as number;
    const d = dir[i] as number;
    const lo = aabb[i] as number;
    const hi = aabb[i + 3] as number;
    if (Math.abs(d) < 1e-8) {
      if (o < lo || o > hi) return null;
    } else {
      let t0 = (lo - o) / d;
      let t1 = (hi - o) / d;
      if (t0 > t1) {
        const tmp = t0;
        t0 = t1;
        t1 = tmp;
      }
      if (t0 > tMin) tMin = t0;
      if (t1 < tMax) tMax = t1;
      if (tMin > tMax) return null;
    }
  }
  if (tMax < 0) return null;
  return tMin >= 0 ? tMin : tMax;
}

function invertMat3x4ToLocalRay(
  m: readonly number[],
  origin: readonly [number, number, number],
  dir: readonly [number, number, number],
): Optional<{
  readonly localOrigin: readonly [number, number, number];
  readonly localDir: readonly [number, number, number];
}> {
  const a00 = m[0] ?? 1;
  const a01 = m[1] ?? 0;
  const a02 = m[2] ?? 0;
  const tx = m[3] ?? 0;
  const a10 = m[4] ?? 0;
  const a11 = m[5] ?? 1;
  const a12 = m[6] ?? 0;
  const ty = m[7] ?? 0;
  const a20 = m[8] ?? 0;
  const a21 = m[9] ?? 0;
  const a22 = m[10] ?? 1;
  const tz = m[11] ?? 0;

  const c00 = a11 * a22 - a12 * a21;
  const c01 = -(a10 * a22 - a12 * a20);
  const c02 = a10 * a21 - a11 * a20;
  const det = a00 * c00 + a01 * c01 + a02 * c02;
  if (Math.abs(det) < 1e-9) return undefined;
  const invDet = 1 / det;

  const i00 = c00 * invDet;
  const i01 = -(a01 * a22 - a02 * a21) * invDet;
  const i02 = (a01 * a12 - a02 * a11) * invDet;
  const i10 = c01 * invDet;
  const i11 = (a00 * a22 - a02 * a20) * invDet;
  const i12 = -(a00 * a12 - a02 * a10) * invDet;
  const i20 = c02 * invDet;
  const i21 = -(a00 * a21 - a01 * a20) * invDet;
  const i22 = (a00 * a11 - a01 * a10) * invDet;

  const ox = origin[0] - tx;
  const oy = origin[1] - ty;
  const oz = origin[2] - tz;

  return {
    localOrigin: [
      i00 * ox + i01 * oy + i02 * oz,
      i10 * ox + i11 * oy + i12 * oz,
      i20 * ox + i21 * oy + i22 * oz,
    ],
    localDir: [
      i00 * dir[0] + i01 * dir[1] + i02 * dir[2],
      i10 * dir[0] + i11 * dir[1] + i12 * dir[2],
      i20 * dir[0] + i21 * dir[1] + i22 * dir[2],
    ],
  };
}

/**
 * Picks the closest visible 3D `MeshRenderer` entity in `w` hit by a ray unprojected from
 * logical window coordinates `(logicalX, logicalY)` through `view`. Works identically in Edit Mode
 * and Play Mode without GPU readback stalls.
 */
export function pickSceneEntity(
  w: World,
  view: CameraView,
  logicalX: number,
  logicalY: number,
  uiScale = 1,
): Nullable<Entity> {
  const ray = unprojectViewportRay(view, logicalX, logicalY, uiScale);
  if (!ray) return null;

  const meshes = (() => {
    try {
      return w.resource(MeshExtract);
    } catch {
      return undefined;
    }
  })();
  const renderHidden = (() => {
    try {
      return w.resource(RenderHidden);
    } catch {
      return undefined;
    }
  })();

  let bestEntity: Nullable<Entity> = null;
  let bestT = Infinity;

  const visit = (
    entity: Entity,
    parentHidden: boolean,
    parentMat: Optional<readonly number[]>,
  ): void => {
    const vis = w.get(entity, Visibility);
    const hidden = parentHidden || vis?.mode === "hidden";
    const renderAllowed = !renderHidden || renderHidden.entities.has(entity) === renderHidden.only;
    const tx = w.get(entity, Transform);
    const mat = tx ? globalMatrix(tx, parentMat) : parentMat;

    if (!hidden && renderAllowed && mat) {
      const renderer = w.get(entity, MeshRenderer);
      if (renderer) {
        const local = invertMat3x4ToLocalRay(mat, ray.origin, ray.direction);
        if (local) {
          const aabb =
            meshes?.resolve(renderer.mesh, renderer.material)?.mesh.aabb ?? DEFAULT_LOCAL_AABB;
          const hitT = rayIntersectLocalAabb(local.localOrigin, local.localDir, aabb);
          if (hitT !== null && hitT < bestT) {
            bestT = hitT;
            bestEntity = entity;
          }
        }
      }
    }

    for (const child of w.children(entity)) {
      visit(child, hidden, mat);
    }
  };

  for (const root of w.roots()) {
    visit(root, false, undefined);
  }

  return bestEntity;
}
