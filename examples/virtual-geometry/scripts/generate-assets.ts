/**
 * Generates high-poly procedural GLB meshes for the Virtual Geometry example:
 * - `TorusKnot`: high-subdivision (p=3, q=2) torus knot (4,608 triangles) for multi-level Cluster DAGs.
 * - `DisplacedSphere`: sculpted high-subdivision sphere (5,120 triangles) with organic harmonic ridges.
 * - `Box`: unit cube for the gallery floor and foreground HZB occluder walls.
 *
 * Run from anywhere: `node examples/virtual-geometry/scripts/generate-assets.ts`.
 */
import { mkdir, writeFile } from "node:fs/promises";
import { Document, type Material, type Mesh, WebIO } from "@gltf-transform/core";

const assets = new URL("../assets/", import.meta.url);

interface GeometryPart {
  readonly positions: number[];
  readonly normals: number[];
  readonly uvs: number[];
  readonly indices: number[];
  readonly material: Material;
}

function addMesh(doc: Document, name: string, parts: readonly GeometryPart[]): Mesh {
  const buffer = doc.getRoot().listBuffers()[0] ?? null;
  const vec3 = (arr: number[]) =>
    doc.createAccessor().setType("VEC3").setArray(new Float32Array(arr)).setBuffer(buffer);
  const vec2 = (arr: number[]) =>
    doc.createAccessor().setType("VEC2").setArray(new Float32Array(arr)).setBuffer(buffer);
  const idx = (arr: number[]) =>
    doc.createAccessor().setType("SCALAR").setArray(new Uint16Array(arr)).setBuffer(buffer);
  const m = doc.createMesh(name);
  for (const part of parts) {
    m.addPrimitive(
      doc
        .createPrimitive()
        .setAttribute("POSITION", vec3(part.positions))
        .setAttribute("NORMAL", vec3(part.normals))
        .setAttribute("TEXCOORD_0", vec2(part.uvs))
        .setIndices(idx(part.indices))
        .setMaterial(part.material),
    );
  }
  return m;
}

function boxPart(material: Material): GeometryPart {
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];
  for (const n of [
    [1, 0, 0],
    [-1, 0, 0],
    [0, 1, 0],
    [0, -1, 0],
    [0, 0, 1],
    [0, 0, -1],
  ]) {
    const axis = n.findIndex((c) => c !== 0);
    const u = [0, 0, 0];
    const v = [0, 0, 0];
    u[(axis + 1) % 3] = 1;
    v[(axis + 2) % 3] = n[axis] as number;
    const first = positions.length / 3;
    for (const [a, b, uu, vv] of [
      [-1, -1, 0, 0],
      [1, -1, 1, 0],
      [1, 1, 1, 1],
      [-1, 1, 0, 1],
    ] as const) {
      positions.push(...n.map((c, i) => 0.5 * (c + a * (u[i] as number) + b * (v[i] as number))));
      normals.push(...n);
      uvs.push(uu, vv);
    }
    indices.push(first, first + 1, first + 2, first, first + 2, first + 3);
  }
  return { positions, normals, uvs, indices, material };
}

function torusKnotPart(material: Material): GeometryPart {
  const p = 3;
  const q = 2;
  const major = 0.72;
  const minor = 0.24;
  const uSteps = 96;
  const vSteps = 24;
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];

  const spine = (t: number): [number, number, number] => {
    const r = major + minor * Math.cos(q * t);
    return [r * Math.cos(p * t), minor * Math.sin(q * t) * 1.4, r * Math.sin(p * t)];
  };

  const tubeRadius = 0.16;
  for (let i = 0; i <= uSteps; i++) {
    const u = i / uSteps;
    const t = u * Math.PI * 2;
    const c = spine(t);
    const cNext = spine(t + 1e-3);
    const tx = cNext[0] - c[0];
    const ty = cNext[1] - c[1];
    const tz = cNext[2] - c[2];
    const tLen = Math.hypot(tx, ty, tz) || 1;
    const T: [number, number, number] = [tx / tLen, ty / tLen, tz / tLen];
    // Stable radial normal from center.
    const rx = c[0];
    const ry = c[1];
    const rz = c[2];
    const dotRT = rx * T[0] + ry * T[1] + rz * T[2];
    let nx = rx - dotRT * T[0];
    let ny = ry - dotRT * T[1];
    let nz = rz - dotRT * T[2];
    const nLen = Math.hypot(nx, ny, nz) || 1;
    nx /= nLen;
    ny /= nLen;
    nz /= nLen;
    const bx = T[1] * nz - T[2] * ny;
    const by = T[2] * nx - T[0] * nz;
    const bz = T[0] * ny - T[1] * nx;

    for (let j = 0; j <= vSteps; j++) {
      const v = j / vSteps;
      const phi = v * Math.PI * 2;
      const cp = Math.cos(phi);
      const sp = Math.sin(phi);
      const nrmX = cp * nx + sp * bx;
      const nrmY = cp * ny + sp * by;
      const nrmZ = cp * nz + sp * bz;
      const ridge = 1 + 0.1 * Math.sin(phi * 6 + t * 12);
      positions.push(
        c[0] + tubeRadius * ridge * nrmX,
        c[1] + tubeRadius * ridge * nrmY,
        c[2] + tubeRadius * ridge * nrmZ,
      );
      normals.push(nrmX, nrmY, nrmZ);
      uvs.push(u * 6, v);
    }
  }

  for (let i = 0; i < uSteps; i++) {
    for (let j = 0; j < vSteps; j++) {
      const a = i * (vSteps + 1) + j;
      const b = a + vSteps + 1;
      indices.push(a, a + 1, b, a + 1, b + 1, b);
    }
  }
  return { positions, normals, uvs, indices, material };
}

function displacedSpherePart(material: Material): GeometryPart {
  const rings = 40;
  const segments = 64;
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];

  const radiusAt = (theta: number, phi: number): number =>
    0.85 + 0.11 * Math.sin(theta * 5) * Math.sin(phi * 4) + 0.05 * Math.cos(theta * 9 - phi * 6);

  const samplePos = (theta: number, phi: number): [number, number, number] => {
    const r = radiusAt(theta, phi);
    const sp = Math.sin(phi);
    return [r * sp * Math.cos(theta), r * Math.cos(phi), -r * sp * Math.sin(theta)];
  };

  for (let r = 0; r <= rings; r++) {
    const v = r / rings;
    const phi = v * Math.PI;
    for (let s = 0; s <= segments; s++) {
      const u = s / segments;
      const theta = u * Math.PI * 2;
      const p = samplePos(theta, phi);
      positions.push(p[0], p[1], p[2]);
      uvs.push(u, v);

      const eps = 1e-3;
      const pPhi = samplePos(theta, Math.min(Math.PI, phi + eps));
      const pTheta = samplePos(theta + eps, Math.max(eps, Math.min(Math.PI - eps, phi)));
      const dPhi = [pPhi[0] - p[0], pPhi[1] - p[1], pPhi[2] - p[2]] as const;
      const dTheta = [pTheta[0] - p[0], pTheta[1] - p[1], pTheta[2] - p[2]] as const;
      let nx = dPhi[1] * dTheta[2] - dPhi[2] * dTheta[1];
      let ny = dPhi[2] * dTheta[0] - dPhi[0] * dTheta[2];
      let nz = dPhi[0] * dTheta[1] - dPhi[1] * dTheta[0];
      const len = Math.hypot(nx, ny, nz);
      if (len < 1e-6) {
        nx = Math.sin(phi) * Math.cos(theta);
        ny = Math.cos(phi);
        nz = -Math.sin(phi) * Math.sin(theta);
      } else {
        nx /= len;
        ny /= len;
        nz /= len;
      }
      normals.push(nx, ny, nz);
    }
  }

  for (let r = 0; r < rings; r++) {
    for (let s = 0; s < segments; s++) {
      const a = r * (segments + 1) + s;
      const b = a + segments + 1;
      indices.push(a, b, a + 1, a + 1, b, b + 1);
    }
  }
  return { positions, normals, uvs, indices, material };
}

async function sculptures(): Promise<Uint8Array> {
  const doc = new Document();
  doc.createBuffer();
  const bronze = doc
    .createMaterial("Bronze")
    .setBaseColorFactor([0.84, 0.56, 0.32, 1])
    .setMetallicFactor(0.85)
    .setRoughnessFactor(0.28);
  const ceramic = doc
    .createMaterial("Ceramic")
    .setBaseColorFactor([0.32, 0.66, 0.86, 1])
    .setMetallicFactor(0.15)
    .setRoughnessFactor(0.35);
  const stone = doc
    .createMaterial("Stone")
    .setBaseColorFactor([0.72, 0.68, 0.62, 1])
    .setMetallicFactor(0)
    .setRoughnessFactor(0.8);

  const scene = doc.createScene("Sculptures");
  scene.addChild(
    doc.createNode("TorusKnot").setMesh(addMesh(doc, "TorusKnot", [torusKnotPart(bronze)])),
  );
  scene.addChild(
    doc
      .createNode("DisplacedSphere")
      .setMesh(addMesh(doc, "DisplacedSphere", [displacedSpherePart(ceramic)])),
  );
  scene.addChild(doc.createNode("Box").setMesh(addMesh(doc, "Box", [boxPart(stone)])));
  return new WebIO().writeBinary(doc);
}

await mkdir(new URL("models/", assets), { recursive: true });
await writeFile(new URL("models/sculptures.glb", assets), await sculptures());
