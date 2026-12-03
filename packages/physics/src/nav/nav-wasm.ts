import type { Optional, Tuple } from "@icicle-engine/core";
import { navWasmBase64 } from "./nav-wasm-bytes.ts";

interface NavWasmExports {
  readonly memory: WebAssembly.Memory;
  alloc(len: number): number;
  dealloc(ptr: number, len: number): void;
  bake_navmesh(
    trisPtr: number,
    triCount: number,
    cellSize: number,
    agentRadius: number,
    agentHeight: number,
    maxClimb: number,
    maxSlopeRad: number,
  ): number;
  nav_free(handle: number): void;
  nav_poly_count(handle: number): number;
  nav_portal_count(handle: number): number;
  nav_write_polys(handle: number, outPtr: number, maxPolys: number): number;
  nearest_point(handle: number, x: number, y: number, z: number, outPtr: number): number;
  find_path(
    handle: number,
    sx: number,
    sy: number,
    sz: number,
    gx: number,
    gy: number,
    gz: number,
    outPtr: number,
    maxPoints: number,
  ): number;
}

function decodeBase64(b64: string): Uint8Array<ArrayBuffer> {
  const bin = atob(b64);
  const bytes = new Uint8Array(new ArrayBuffer(bin.length));
  for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
  return bytes;
}

let cachedExports: Optional<NavWasmExports>;
let initPromise: Optional<Promise<NavWasmExports>>;

/**
 * Asynchronously compiles and instantiates the native Rust/Wasm NavMesh kernel so even browser
 * main threads (which disallow synchronous Wasm compilation > 4 KB) work without error.
 */
export async function initNavWasm(): Promise<void> {
  if (cachedExports) return;
  initPromise ??= WebAssembly.instantiate(decodeBase64(navWasmBase64), {}).then(({ instance }) => {
    cachedExports = instance.exports as unknown as NavWasmExports;
    return cachedExports;
  });
  await initPromise;
}

function navWasm(): NavWasmExports {
  if (!cachedExports) {
    const mod = new WebAssembly.Module(decodeBase64(navWasmBase64));
    const inst = new WebAssembly.Instance(mod, {});
    cachedExports = inst.exports as unknown as NavWasmExports;
  }
  return cachedExports;
}

/** Tuning parameters for baking a 2.5D heightfield NavMesh in native Rust/Wasm. */
export interface NavMeshBakeSettings {
  /** XZ voxel cell size in meters (defaults to 0.25). */
  readonly cellSize?: Optional<number>;
  /** Agent radius in meters used to erode walkable margins around obstacles (defaults to 0.35). */
  readonly agentRadius?: Optional<number>;
  /** Minimum vertical headroom required for walkable spans in meters (defaults to 1.8). */
  readonly agentHeight?: Optional<number>;
  /** Maximum step height between adjacent walkable spans in meters (defaults to 0.45). */
  readonly maxClimb?: Optional<number>;
  /** Maximum walkable slope angle in radians (defaults to ~45 deg). */
  readonly maxSlopeAngle?: Optional<number>;
}

export interface NavMeshPoly {
  readonly minX: number;
  readonly maxX: number;
  readonly minZ: number;
  readonly maxZ: number;
  readonly y: number;
}

export interface NavNearestPoint {
  readonly point: Tuple<number, 3>;
  readonly polyIndex: number;
}

export interface NavMeshStats {
  readonly polygons: number;
  readonly portals: number;
  readonly backend: "rust-wasm";
}

/** A baked NavMesh resident in the native Rust/Wasm navigation heap. */
export interface BakedNavMesh {
  readonly backend: "rust-wasm";
  stats(): NavMeshStats;
  polygons(): readonly NavMeshPoly[];
  nearestPoint(point: readonly [number, number, number]): Optional<NavNearestPoint>;
  findPath(
    start: readonly [number, number, number],
    goal: readonly [number, number, number],
    maxPoints?: number,
  ): readonly Tuple<number, 3>[];
  dispose(): void;
}

/**
 * Bakes a 2.5D NavMesh from world-space triangles (`Float32Array` of length `9 * triCount`:
 * `[ax, ay, az, bx, by, bz, cx, cy, cz, ...]`) using the native Rust/Wasm heightfield baker.
 */
export function bakeNavMesh(
  triangles: Float32Array,
  settings: NavMeshBakeSettings = {},
): BakedNavMesh {
  const wasm = navWasm();
  const triCount = Math.floor(triangles.length / 9);
  const byteLen = Math.max(4, triCount * 9 * 4);
  const inPtr = wasm.alloc(byteLen);
  if (triCount > 0) {
    new Float32Array(wasm.memory.buffer, inPtr, triCount * 9).set(
      triangles.subarray(0, triCount * 9),
    );
  }
  const handle = wasm.bake_navmesh(
    inPtr,
    triCount,
    settings.cellSize ?? 0.25,
    settings.agentRadius ?? 0.35,
    settings.agentHeight ?? 1.8,
    settings.maxClimb ?? 0.45,
    settings.maxSlopeAngle ?? 0.7853982,
  );
  wasm.dealloc(inPtr, byteLen);

  let disposed = false;

  return {
    backend: "rust-wasm",
    stats() {
      if (disposed) return { polygons: 0, portals: 0, backend: "rust-wasm" };
      return {
        polygons: wasm.nav_poly_count(handle),
        portals: wasm.nav_portal_count(handle),
        backend: "rust-wasm",
      };
    },
    polygons() {
      if (disposed) return [];
      const count = wasm.nav_poly_count(handle);
      if (count === 0) return [];
      const bytes = count * 5 * 4;
      const outPtr = wasm.alloc(bytes);
      const written = wasm.nav_write_polys(handle, outPtr, count);
      const view = new Float32Array(wasm.memory.buffer, outPtr, written * 5);
      const polys: NavMeshPoly[] = [];
      for (let i = 0; i < written; i++) {
        polys.push({
          minX: view[i * 5] ?? 0,
          maxX: view[i * 5 + 1] ?? 0,
          minZ: view[i * 5 + 2] ?? 0,
          maxZ: view[i * 5 + 3] ?? 0,
          y: view[i * 5 + 4] ?? 0,
        });
      }
      wasm.dealloc(outPtr, bytes);
      return polys;
    },
    nearestPoint([x, y, z]) {
      if (disposed) return undefined;
      const outPtr = wasm.alloc(16);
      const hit = wasm.nearest_point(handle, x, y, z, outPtr);
      let result: Optional<NavNearestPoint>;
      if (hit !== 0) {
        const v = new Float32Array(wasm.memory.buffer, outPtr, 4);
        result = {
          point: [v[0] ?? 0, v[1] ?? 0, v[2] ?? 0],
          polyIndex: Math.round(v[3] ?? 0),
        };
      }
      wasm.dealloc(outPtr, 16);
      return result;
    },
    findPath([sx, sy, sz], [gx, gy, gz], maxPoints = 512) {
      if (disposed || maxPoints <= 0) return [];
      const bytes = maxPoints * 3 * 4;
      const outPtr = wasm.alloc(bytes);
      const count = wasm.find_path(handle, sx, sy, sz, gx, gy, gz, outPtr, maxPoints);
      const out: Tuple<number, 3>[] = [];
      if (count > 0) {
        const v = new Float32Array(wasm.memory.buffer, outPtr, count * 3);
        for (let i = 0; i < count; i++) {
          out.push([v[i * 3] ?? 0, v[i * 3 + 1] ?? 0, v[i * 3 + 2] ?? 0]);
        }
      }
      wasm.dealloc(outPtr, bytes);
      return out;
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      wasm.nav_free(handle);
    },
  };
}
