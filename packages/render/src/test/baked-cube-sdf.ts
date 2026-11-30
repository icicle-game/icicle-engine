import type { BakedMeshSdf } from "../pools/baked-mesh.ts";

function packVoxel(dist: number, maxDist: number, u: number, v: number): number {
  const norm = Math.max(-1, Math.min(1, dist / maxDist));
  const s16 = Math.round(norm * 32767) & 0xffff;
  const u8 = Math.round(Math.max(0, Math.min(1, u)) * 255) & 0xff;
  const v8 = Math.round(Math.max(0, Math.min(1, v)) * 255) & 0xff;
  return (s16 | (u8 << 16) | (v8 << 24)) >>> 0;
}

/** Analytic unit-box BakedMeshSdf over [-0.75, 0.75]^3 at 8^3 resolution. */
export function bakedCubeSdf(): BakedMeshSdf {
  const dims: [number, number, number] = [8, 8, 8];
  const min: [number, number, number] = [-0.75, -0.75, -0.75];
  const max: [number, number, number] = [0.75, 0.75, 0.75];
  const maxDist = Math.hypot(1.5, 1.5, 1.5);
  const voxels = new Uint32Array(8 * 8 * 8);
  for (let z = 0; z < 8; z++) {
    const pz = min[2] + ((z + 0.5) / 8) * 1.5;
    for (let y = 0; y < 8; y++) {
      const py = min[1] + ((y + 0.5) / 8) * 1.5;
      for (let x = 0; x < 8; x++) {
        const px = min[0] + ((x + 0.5) / 8) * 1.5;
        const qx = Math.abs(px) - 0.5;
        const qy = Math.abs(py) - 0.5;
        const qz = Math.abs(pz) - 0.5;
        const out = Math.hypot(Math.max(qx, 0), Math.max(qy, 0), Math.max(qz, 0));
        const inside = Math.min(Math.max(qx, Math.max(qy, qz)), 0);
        const dist = out + inside;
        voxels[(z * 8 + y) * 8 + x] = packVoxel(dist, maxDist, px + 0.5, py + 0.5);
      }
    }
  }
  return { min, max, dims, maxDist, flags: 0, voxels };
}
