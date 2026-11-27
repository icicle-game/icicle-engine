export interface SphereGeometryData {
  readonly positions: Float32Array;
  readonly normals: Float32Array;
  readonly uvs: Float32Array;
  readonly indices: Uint32Array;
  readonly vertexCount: number;
  readonly triangleCount: number;
}

export interface MaterialPreset {
  readonly name: string;
  readonly color: readonly [number, number, number];
  readonly metallic: number;
  readonly roughness: number;
}

/** 8 distinct PBR materials shared across all engines (linear RGB). */
export const MATERIAL_PRESETS: readonly MaterialPreset[] = [
  { name: "m0", color: [0.85, 0.22, 0.22], metallic: 0.1, roughness: 0.35 },
  { name: "m1", color: [0.22, 0.72, 0.38], metallic: 0.05, roughness: 0.55 },
  { name: "m2", color: [0.2, 0.45, 0.9], metallic: 0.85, roughness: 0.22 },
  { name: "m3", color: [0.92, 0.74, 0.2], metallic: 0.9, roughness: 0.28 },
  { name: "m4", color: [0.7, 0.28, 0.85], metallic: 0.2, roughness: 0.4 },
  { name: "m5", color: [0.18, 0.78, 0.82], metallic: 0.65, roughness: 0.3 },
  { name: "m6", color: [0.92, 0.48, 0.18], metallic: 0.15, roughness: 0.65 },
  { name: "m7", color: [0.82, 0.84, 0.88], metallic: 0.95, roughness: 0.18 },
];

/** Deterministic UV sphere: 16 rings x 24 segments = 768 triangles, 425 vertices. */
export function createSharedSphere(radius = 0.42, rings = 16, segments = 24): SphereGeometryData {
  const vertexCount = (rings + 1) * (segments + 1);
  const triangleCount = rings * segments * 2;
  const positions = new Float32Array(vertexCount * 3);
  const normals = new Float32Array(vertexCount * 3);
  const uvs = new Float32Array(vertexCount * 2);
  const indices = new Uint32Array(triangleCount * 3);

  let vi = 0;
  for (let r = 0; r <= rings; r++) {
    const theta = (Math.PI * r) / rings;
    const sinT = Math.sin(theta);
    const cosT = Math.cos(theta);
    for (let s = 0; s <= segments; s++) {
      const phi = (2 * Math.PI * s) / segments;
      const nx = sinT * Math.cos(phi);
      const ny = cosT;
      const nz = -sinT * Math.sin(phi);
      positions[vi * 3] = nx * radius;
      positions[vi * 3 + 1] = ny * radius;
      positions[vi * 3 + 2] = nz * radius;
      normals[vi * 3] = nx;
      normals[vi * 3 + 1] = ny;
      normals[vi * 3 + 2] = nz;
      uvs[vi * 2] = s / segments;
      uvs[vi * 2 + 1] = r / rings;
      vi++;
    }
  }

  let ii = 0;
  for (let r = 0; r < rings; r++) {
    for (let s = 0; s < segments; s++) {
      const a = r * (segments + 1) + s;
      const b = a + segments + 1;
      indices[ii++] = a;
      indices[ii++] = b;
      indices[ii++] = a + 1;
      indices[ii++] = a + 1;
      indices[ii++] = b;
      indices[ii++] = b + 1;
    }
  }

  return { positions, normals, uvs, indices, vertexCount, triangleCount };
}

export interface UniqueMaterialSpec {
  readonly kind: "pbr" | "unlit";
  readonly color: readonly [number, number, number];
  readonly metallic: number;
  readonly roughness: number;
  readonly doubleSided: boolean;
  readonly alphaMask: boolean;
}

/** Deterministic HSV -> linear RGB conversion for distinct per-object colors. */
function hsvToLinearRgb(h: number, s: number, v: number): [number, number, number] {
  const i = Math.floor(h * 6);
  const f = h * 6 - i;
  const p = v * (1 - s);
  const q = v * (1 - f * s);
  const t = v * (1 - (1 - f) * s);
  let r = 0,
    g = 0,
    b = 0;
  switch (i % 6) {
    case 0:
      r = v;
      g = t;
      b = p;
      break;
    case 1:
      r = q;
      g = v;
      b = p;
      break;
    case 2:
      r = p;
      g = v;
      b = t;
      break;
    case 3:
      r = p;
      g = q;
      b = v;
      break;
    case 4:
      r = t;
      g = p;
      b = v;
      break;
    default:
      r = v;
      g = p;
      b = q;
      break;
  }
  return [r * r, g * g, b * b];
}

/**
 * Deterministic unique material spec for object `index`, alternating across 6 distinct GPU pipeline
 * states (pbr/unlit x opaque/alphaMask x single/doubleSided) in strict order.
 */
export function createUniqueMaterialSpec(index: number): UniqueMaterialSpec {
  const variant = index % 6;
  const hue = (index * 0.61803398875) % 1;
  const sat = 0.55 + ((index * 13) % 10) * 0.04;
  const val = 0.72 + ((index * 17) % 7) * 0.04;
  return {
    kind: variant < 4 ? "pbr" : "unlit",
    color: hsvToLinearRgb(hue, sat, val),
    metallic: ((index * 29) % 100) / 100,
    roughness: 0.15 + ((index * 43) % 80) / 100,
    doubleSided: (variant & 1) === 1,
    alphaMask: variant === 2 || variant === 3,
  };
}

/**
 * Deterministic unique procedural mesh for object `index`: 10 rings x 16 segments (187 verts, 320 tris)
 * with per-object harmonic deformation, aspect ratio, and recomputed smooth normals.
 */
export function createUniqueMesh(index: number): SphereGeometryData {
  const rings = 10;
  const segments = 16;
  const vertexCount = (rings + 1) * (segments + 1);
  const triangleCount = rings * segments * 2;
  const positions = new Float32Array(vertexCount * 3);
  const normals = new Float32Array(vertexCount * 3);
  const uvs = new Float32Array(vertexCount * 2);
  const indices = new Uint32Array(triangleCount * 3);

  const kTheta = 2 + (index % 4);
  const kPhi = 2 + ((index >> 2) % 4);
  const amp = 0.08 + ((index * 19) % 15) * 0.012;
  const phase = (index * 0.37) % (Math.PI * 2);
  const sx = 0.8 + ((index * 11) % 9) * 0.05;
  const sy = 0.8 + ((index * 7) % 9) * 0.05;
  const sz = 0.8 + ((index * 13) % 9) * 0.05;

  let vi = 0;
  for (let r = 0; r <= rings; r++) {
    const theta = (Math.PI * r) / rings;
    const sinT = Math.sin(theta);
    const cosT = Math.cos(theta);
    for (let s = 0; s <= segments; s++) {
      const phi = (2 * Math.PI * s) / segments;
      const deform = 0.36 * (1 + amp * Math.sin(kTheta * theta + phase) * Math.cos(kPhi * phi));
      const nx = sinT * Math.cos(phi);
      const ny = cosT;
      const nz = -sinT * Math.sin(phi);
      positions[vi * 3] = nx * deform * sx;
      positions[vi * 3 + 1] = ny * deform * sy;
      positions[vi * 3 + 2] = nz * deform * sz;
      uvs[vi * 2] = s / segments;
      uvs[vi * 2 + 1] = r / rings;
      vi++;
    }
  }

  let ii = 0;
  for (let r = 0; r < rings; r++) {
    for (let s = 0; s < segments; s++) {
      const a = r * (segments + 1) + s;
      const b = a + segments + 1;
      indices[ii++] = a;
      indices[ii++] = b;
      indices[ii++] = a + 1;
      indices[ii++] = a + 1;
      indices[ii++] = b;
      indices[ii++] = b + 1;
    }
  }

  // Accumulate area-weighted triangle normals for exact shading on deformed meshes.
  for (let t = 0; t < triangleCount; t++) {
    const i0 = indices[3 * t] ?? 0;
    const i1 = indices[3 * t + 1] ?? 0;
    const i2 = indices[3 * t + 2] ?? 0;
    const ax = positions[3 * i0] ?? 0;
    const ay = positions[3 * i0 + 1] ?? 0;
    const az = positions[3 * i0 + 2] ?? 0;
    const ex1 = (positions[3 * i1] ?? 0) - ax;
    const ey1 = (positions[3 * i1 + 1] ?? 0) - ay;
    const ez1 = (positions[3 * i1 + 2] ?? 0) - az;
    const ex2 = (positions[3 * i2] ?? 0) - ax;
    const ey2 = (positions[3 * i2 + 1] ?? 0) - ay;
    const ez2 = (positions[3 * i2 + 2] ?? 0) - az;
    const cx = ey1 * ez2 - ez1 * ey2;
    const cy = ez1 * ex2 - ex1 * ez2;
    const cz = ex1 * ey2 - ey1 * ex2;
    for (const idx of [i0, i1, i2]) {
      normals[3 * idx] = (normals[3 * idx] ?? 0) + cx;
      normals[3 * idx + 1] = (normals[3 * idx + 1] ?? 0) + cy;
      normals[3 * idx + 2] = (normals[3 * idx + 2] ?? 0) + cz;
    }
  }
  for (let v = 0; v < vertexCount; v++) {
    const nx = normals[3 * v] ?? 0;
    const ny = normals[3 * v + 1] ?? 0;
    const nz = normals[3 * v + 2] ?? 0;
    const len = Math.hypot(nx, ny, nz) || 1;
    normals[3 * v] = nx / len;
    normals[3 * v + 1] = ny / len;
    normals[3 * v + 2] = nz / len;
  }

  return { positions, normals, uvs, indices, vertexCount, triangleCount };
}

export interface ObjectPlacement {
  readonly x: number;
  readonly y: number;
  readonly z: number;
  readonly materialIndex: number;
  readonly speed: number;
  readonly phase: number;
  /** Parent item index in the same list, or -1 for roots (used by hierarchy mode). */
  readonly parentIndex: number;
  readonly scale: number;
}

/** Deterministic 3D cubic lattice centered at origin, sized so objects stay cleanly framed. */
export function buildPlacements(count: number): {
  readonly items: readonly ObjectPlacement[];
  readonly cameraRadius: number;
  readonly cameraHeight: number;
} {
  const side = Math.ceil(Math.cbrt(count));
  const spacing = 1.35;
  const offset = ((side - 1) * spacing) / 2;
  const items: ObjectPlacement[] = new Array(count);
  for (let i = 0; i < count; i++) {
    const ix = i % side;
    const iy = Math.floor(i / side) % side;
    const iz = Math.floor(i / (side * side));
    items[i] = {
      x: ix * spacing - offset,
      y: iy * spacing - offset,
      z: iz * spacing - offset,
      materialIndex: i % MATERIAL_PRESETS.length,
      speed: 0.6 + ((i * 7) % 11) * 0.12,
      phase: (i * 0.61803398875) % (Math.PI * 2),
      parentIndex: -1,
      scale: 1,
    };
  }
  const extent = side * spacing;
  return {
    items,
    cameraRadius: Math.max(8, extent * 1.45),
    cameraHeight: Math.max(3, extent * 0.42),
  };
}

/**
 * Deterministic 3-level hierarchy forest (10 nodes per tree: 1 root -> 3 children -> 6 grandchildren).
 * Every node has local offset, scale, and spin speed; child indices always follow their parent.
 */
export function buildHierarchyPlacements(count: number): {
  readonly items: readonly ObjectPlacement[];
  readonly cameraRadius: number;
  readonly cameraHeight: number;
} {
  const treeCount = Math.ceil(count / 10);
  const side = Math.ceil(Math.cbrt(treeCount));
  const spacing = 4.2;
  const offset = ((side - 1) * spacing) / 2;
  const items: ObjectPlacement[] = [];

  for (let t = 0; t < treeCount && items.length < count; t++) {
    const ix = t % side;
    const iy = Math.floor(t / side) % side;
    const iz = Math.floor(t / (side * side));
    const rootIdx = items.length;
    items.push({
      x: ix * spacing - offset,
      y: iy * spacing - offset,
      z: iz * spacing - offset,
      materialIndex: t % MATERIAL_PRESETS.length,
      speed: 0.5 + ((t * 7) % 9) * 0.1,
      phase: (t * 0.61803398875) % (Math.PI * 2),
      parentIndex: -1,
      scale: 1.0,
    });

    for (let c = 0; c < 3 && items.length < count; c++) {
      const a = (c * Math.PI * 2) / 3;
      const childIdx = items.length;
      items.push({
        x: Math.cos(a) * 1.25,
        y: 0.25 * (c - 1),
        z: Math.sin(a) * 1.25,
        materialIndex: (t + c + 1) % MATERIAL_PRESETS.length,
        speed: 0.9 + c * 0.25,
        phase: a,
        parentIndex: rootIdx,
        scale: 0.65,
      });

      for (let g = 0; g < 2 && items.length < count; g++) {
        const ga = g * Math.PI;
        items.push({
          x: Math.cos(ga) * 0.95,
          y: g === 0 ? 0.55 : -0.55,
          z: Math.sin(ga) * 0.95,
          materialIndex: (t + c + g + 3) % MATERIAL_PRESETS.length,
          speed: 1.4 + g * 0.35,
          phase: ga + c,
          parentIndex: childIdx,
          scale: 0.55,
        });
      }
    }
  }

  const extent = side * spacing;
  return {
    items,
    cameraRadius: Math.max(11, extent * 1.35),
    cameraHeight: Math.max(4, extent * 0.42),
  };
}

/** Camera orbit position + lookAt-origin quaternion [x, y, z, w] for right-handed -Z forward camera. */
export function orbitCamera(
  angle: number,
  radius: number,
  height: number,
): {
  readonly pos: [number, number, number];
  readonly quat: [number, number, number, number];
} {
  const px = Math.sin(angle) * radius;
  const py = height;
  const pz = Math.cos(angle) * radius;
  // Forward = normalize(target - pos) = normalize(-pos), camera looks down -Z so local +Z = normalize(pos).
  const len = Math.hypot(px, py, pz) || 1;
  const zx = px / len,
    zy = py / len,
    zz = pz / len;
  // Right = normalize(cross(worldUp, Z))
  let rx = zz,
    ry = 0,
    rz = -zx;
  const rLen = Math.hypot(rx, ry, rz) || 1;
  rx /= rLen;
  ry /= rLen;
  rz /= rLen;
  // Up = cross(Z, R)
  const ux = zy * rz - zz * ry;
  const uy = zz * rx - zx * rz;
  const uz = zx * ry - zy * rx;

  // Rotation matrix columns = [R, U, Z] -> quaternion
  const m00 = rx,
    m01 = ux,
    m02 = zx;
  const m10 = ry,
    m11 = uy,
    m12 = zy;
  const m20 = rz,
    m21 = uz,
    m22 = zz;
  const trace = m00 + m11 + m22;
  let qx: number, qy: number, qz: number, qw: number;
  if (trace > 0) {
    const s = Math.sqrt(trace + 1) * 2;
    qw = 0.25 * s;
    qx = (m21 - m12) / s;
    qy = (m02 - m20) / s;
    qz = (m10 - m01) / s;
  } else if (m00 > m11 && m00 > m22) {
    const s = Math.sqrt(1 + m00 - m11 - m22) * 2;
    qw = (m21 - m12) / s;
    qx = 0.25 * s;
    qy = (m01 + m10) / s;
    qz = (m02 + m20) / s;
  } else if (m11 > m22) {
    const s = Math.sqrt(1 + m11 - m00 - m22) * 2;
    qw = (m02 - m20) / s;
    qx = (m01 + m10) / s;
    qy = 0.25 * s;
    qz = (m12 + m21) / s;
  } else {
    const s = Math.sqrt(1 + m22 - m00 - m11) * 2;
    qw = (m10 - m01) / s;
    qx = (m02 + m20) / s;
    qy = (m12 + m21) / s;
    qz = 0.25 * s;
  }
  return { pos: [px, py, pz], quat: [qx, qy, qz, qw] };
}
