import {
  type App,
  ChildOf,
  createApp,
  defineComponent,
  definePlugin,
  defineSystem,
  type Entity,
  f32,
  type Host,
  memoryAssetSource,
  query,
  read,
  res,
  Time,
  Transform,
  tomlText,
  Update,
  write,
} from "@icicle-engine/core";
import {
  type BakedMesh,
  camera3d,
  encodeBakedMesh,
  ForwardPlus,
  MeshRenderer,
  Projection,
  pbrShadingModel,
  Renderer,
  RenderPlugins,
  readMaterial,
  SceneLighting,
  unlitShadingModel,
} from "@icicle-engine/render";
import {
  buildHierarchyPlacements,
  buildPlacements,
  createSharedSphere,
  createUniqueMaterialSpec,
  createUniqueMesh,
  MATERIAL_PRESETS,
  orbitCamera,
  type SphereGeometryData,
} from "../geometry.ts";
import type { BenchMode, EngineRunner } from "./types.ts";

function buildBakedMeshData(geo: SphereGeometryData, defaultMaterialRef: string): BakedMesh {
  const { positions, normals, uvs, indices, vertexCount, triangleCount } = geo;
  const clusters: number[] = [];
  const clusterBounds: number[] = [];
  const slots: number[] = [];
  const triangles: number[] = [];

  let bMinX = Infinity,
    bMinY = Infinity,
    bMinZ = Infinity;
  let bMaxX = -Infinity,
    bMaxY = -Infinity,
    bMaxZ = -Infinity;

  for (let t = 0; t < triangleCount; ) {
    const local = new Map<number, number>();
    const firstSlots = slots.length;
    const firstTris = triangles.length;
    let count = 0;
    let minX = Infinity,
      minY = Infinity,
      minZ = Infinity;
    let maxX = -Infinity,
      maxY = -Infinity,
      maxZ = -Infinity;
    while (t < triangleCount && count < 128) {
      const i0 = indices[3 * t] ?? 0;
      const i1 = indices[3 * t + 1] ?? 0;
      const i2 = indices[3 * t + 2] ?? 0;
      let needed = 0;
      if (!local.has(i0)) needed++;
      if (!local.has(i1) && i1 !== i0) needed++;
      if (!local.has(i2) && i2 !== i0 && i2 !== i1) needed++;
      if (local.size + needed > 256) break;
      for (const v of [i0, i1, i2]) {
        if (!local.has(v)) {
          local.set(v, local.size);
          slots.push(v);
          const x = positions[3 * v] ?? 0;
          const y = positions[3 * v + 1] ?? 0;
          const z = positions[3 * v + 2] ?? 0;
          if (x < minX) minX = x;
          if (x > maxX) maxX = x;
          if (y < minY) minY = y;
          if (y > maxY) maxY = y;
          if (z < minZ) minZ = z;
          if (z > maxZ) maxZ = z;
          if (x < bMinX) bMinX = x;
          if (x > bMaxX) bMaxX = x;
          if (y < bMinY) bMinY = y;
          if (y > bMaxY) bMaxY = y;
          if (z < bMinZ) bMinZ = z;
          if (z > bMaxZ) bMaxZ = z;
        }
        triangles.push(local.get(v) ?? 0);
      }
      count++;
      t++;
    }
    const cx = (minX + maxX) * 0.5;
    const cy = (minY + maxY) * 0.5;
    const cz = (minZ + maxZ) * 0.5;
    const r = Math.hypot(maxX - cx, maxY - cy, maxZ - cz) + 0.01;
    clusters.push(firstSlots, firstTris, local.size, count);
    clusterBounds.push(cx, cy, cz, r, 0, 0, 0, 1);
  }

  const attributes = new Uint32Array(3 * vertexCount);
  const f32View = new Float32Array(attributes.buffer);
  for (let v = 0; v < vertexCount; v++) {
    f32View[3 * v] = uvs[2 * v] ?? 0;
    f32View[3 * v + 1] = uvs[2 * v + 1] ?? 0;
    attributes[3 * v + 2] = 0xffffffff;
  }

  const packedNormals = new Float32Array(7 * vertexCount);
  for (let v = 0; v < vertexCount; v++) {
    packedNormals[7 * v] = normals[3 * v] ?? 0;
    packedNormals[7 * v + 1] = normals[3 * v + 1] ?? 0;
    packedNormals[7 * v + 2] = normals[3 * v + 2] ?? 0;
    packedNormals[7 * v + 3] = 1;
    packedNormals[7 * v + 4] = 0;
    packedNormals[7 * v + 5] = 0;
    packedNormals[7 * v + 6] = 1;
  }

  return {
    bounds: new Float32Array([bMinX, bMinY, bMinZ, bMaxX, bMaxY, bMaxZ]),
    sections: [
      { material: defaultMaterialRef, firstCluster: 0, clusterCount: clusters.length / 4 },
    ],
    clusters: new Uint32Array(clusters),
    clusterBounds: new Float32Array(clusterBounds),
    clusterVertices: new Uint32Array(slots),
    clusterTriangles: new Uint8Array(triangles),
    positions: new Float32Array(positions),
    normals: packedNormals,
    attributes,
  };
}

function buildBakedMesh(geo: SphereGeometryData, defaultMaterialRef: string): Uint8Array {
  return encodeBakedMesh(buildBakedMeshData(geo, defaultMaterialRef));
}

const Spin = defineComponent("bench.Spin", {
  speed: f32,
  phase: f32,
});

const OrbitCam = defineComponent("bench.OrbitCam", {
  radius: f32,
  height: f32,
});

export function createIcicleRunner(): EngineRunner {
  let app: App | null = null;
  let device: GPUDevice | null = null;

  return {
    engineName: "icicle",
    get device() {
      return device;
    },
    pipelineNote:
      "Forward+ (GPU compute cull + 2048 shadow + prepass + indirect PBR/Unlit + tonemap, 1x MSAA)",

    async init(canvas: HTMLCanvasElement, mode: BenchMode, count: number): Promise<void> {
      const ctx = canvas.getContext("webgpu");
      if (!ctx) throw new Error("Failed to acquire WebGPU canvas context");

      const isHetero = mode.startsWith("hetero-");
      const isStatic = mode === "static" || mode === "hetero-static";
      const isHierarchy = mode === "hierarchy" || mode === "hetero-hierarchy";

      const files: Record<string, Uint8Array> = {};
      const enc = new TextEncoder();

      if (!isHetero) {
        const geo = createSharedSphere();
        for (const m of MATERIAL_PRESETS) {
          files[`${m.name}.material.toml`] = enc.encode(
            tomlText({
              shadingModel: "icicle.pbr@2",
              params: {
                baseColorFactor: [m.color[0], m.color[1], m.color[2], 1],
                metallicFactor: m.metallic,
                roughnessFactor: m.roughness,
              },
            }),
          );
        }
        files["sphere.mesh"] = buildBakedMesh(geo, "icicle.material:m0.material.toml");
      }

      const FilesPlugin = definePlugin({
        name: "bench.files",
        register: [memoryAssetSource("bench.files", files)],
      });

      const rot: [number, number, number, number] = [0, 0, 0, 1];
      const spinSystem = defineSystem({
        id: "bench.spin",
        on: Update,
        params: { q: query([read(Spin), write(Transform)]), time: res(Time) },
        run({ q, time }) {
          const t = time.elapsed;
          q.forEach(({ speed, phase }, tr) => {
            const half = (phase + t * speed) * 0.5;
            rot[1] = Math.sin(half);
            rot[3] = Math.cos(half);
            tr.rotation = rot;
          });
        },
      });

      const orbitSystem = defineSystem({
        id: "bench.orbit",
        on: Update,
        params: { q: query([read(OrbitCam), write(Transform)]), time: res(Time) },
        run({ q, time }) {
          const angle = time.elapsed * 0.35;
          q.forEach(({ radius, height }, tr) => {
            const cam = orbitCamera(angle, radius, height);
            tr.translation = cam.pos;
            tr.rotation = cam.quat;
          });
        },
      });

      const BenchPlugin = definePlugin({
        name: "bench.game",
        requires: [RenderPlugins],
        register: isStatic
          ? [Spin, OrbitCam, orbitSystem]
          : [Spin, OrbitCam, spinSystem, orbitSystem],
      });

      const host: Host = {
        name: "browser",
        sharedMemory: false,
        threads: false,
        canBlock: false,
        coreBudget: navigator.hardwareConcurrency || 4,
        now: performance.now.bind(performance),
        timeOrigin: performance.timeOrigin,
        gpu: navigator.gpu,
        presentationTargets: new Map([["main", ctx]]),
      };

      app = createApp({
        plugins: [FilesPlugin, BenchPlugin],
        host,
        configure: { "icicle.render": { width: canvas.width, height: canvas.height } },
      });
      await app.start();

      const renderer = app.world.resource(Renderer);
      device = renderer?.session.device ?? null;
      const forwardPlus = app.world.resource(ForwardPlus);
      app.world.insertResource(SceneLighting, {
        sunDirection: [0.55, 0.85, 0.45],
        sunColor: [2.6, 2.5, 2.35],
        sky: [0.35, 0.45, 0.65],
        ground: [0.12, 0.1, 0.09],
      });

      const placement = isHierarchy ? buildHierarchyPlacements(count) : buildPlacements(count);
      const cam = orbitCamera(0, placement.cameraRadius, placement.cameraHeight);
      app.world.spawn(
        ...camera3d({ clearColor: [0.04, 0.05, 0.09, 1] }),
        [Projection, { kind: "perspective", fovY: Math.PI / 4, near: 0.5, far: 1000 }],
        [Transform, { translation: cam.pos, rotation: cam.quat, scale: [1, 1, 1] }],
        [OrbitCam, { radius: placement.cameraRadius, height: placement.cameraHeight }],
      );

      const sharedMesh = isHetero ? 0 : app.assets.load("icicle.mesh:sphere.mesh");
      const sharedMats = isHetero
        ? []
        : MATERIAL_PRESETS.map((m) => app.assets.load(`icicle.material:${m.name}.material.toml`));
      const models = [pbrShadingModel, unlitShadingModel];

      const items = placement.items;
      const spawned: Entity[] = new Array(items.length);
      for (let i = 0; i < items.length; i++) {
        const it = items[i];
        if (!it) continue;
        const half = it.phase * 0.5;
        const sc: [number, number, number] = [it.scale, it.scale, it.scale];
        let meshHandle: number;
        let matHandle: number;
        if (isHetero) {
          const spec = createUniqueMaterialSpec(i);
          const matRef = `icicle.material:#mat_${i}`;
          const mat = readMaterial(
            spec.kind === "pbr"
              ? {
                  shadingModel: "icicle.pbr@2",
                  params: {
                    baseColorFactor: [spec.color[0], spec.color[1], spec.color[2], 1],
                    metallicFactor: spec.metallic,
                    roughnessFactor: spec.roughness,
                  },
                  renderState: {
                    alphaMode: spec.alphaMask ? "mask" : "opaque",
                    alphaCutoff: 0.5,
                    doubleSided: spec.doubleSided,
                  },
                }
              : {
                  shadingModel: "icicle.unlit@2",
                  params: {
                    baseColorFactor: [spec.color[0], spec.color[1], spec.color[2], 1],
                  },
                  renderState: {
                    alphaMode: "opaque",
                    doubleSided: spec.doubleSided,
                  },
                },
            models,
          );
          matHandle = app.assets.create(matRef, mat);
          meshHandle = app.assets.create(
            `icicle.mesh:#mesh_${i}`,
            buildBakedMeshData(createUniqueMesh(i), matRef),
          );
        } else {
          meshHandle = sharedMesh;
          matHandle = sharedMats[it.materialIndex] ?? 0;
        }

        if (isStatic) {
          spawned[i] = app.world.spawn(
            [
              Transform,
              {
                translation: [it.x, it.y, it.z],
                rotation: [0, Math.sin(half), 0, Math.cos(half)],
                scale: sc,
              },
            ],
            [MeshRenderer, { mesh: meshHandle, material: matHandle }],
          );
        } else if (it.parentIndex >= 0) {
          const parent = spawned[it.parentIndex];
          spawned[i] = app.world.spawn(
            [
              Transform,
              {
                translation: [it.x, it.y, it.z],
                rotation: [0, Math.sin(half), 0, Math.cos(half)],
                scale: sc,
              },
            ],
            [MeshRenderer, { mesh: meshHandle, material: matHandle }],
            [Spin, { speed: it.speed, phase: it.phase }],
            ...(parent !== undefined ? ([[ChildOf, { parent }]] as const) : []),
          );
        } else {
          spawned[i] = app.world.spawn(
            [
              Transform,
              {
                translation: [it.x, it.y, it.z],
                rotation: [0, Math.sin(half), 0, Math.cos(half)],
                scale: sc,
              },
            ],
            [MeshRenderer, { mesh: meshHandle, material: matHandle }],
            [Spin, { speed: it.speed, phase: it.phase }],
          );
        }
      }

      await app.assets.settled();
      app.step(0);
      await app.assets.settled();
      if (forwardPlus) {
        forwardPlus.drawBuckets();
        await forwardPlus.ready();
      }
      app.step(1 / 60);
      if (device) await device.queue.onSubmittedWorkDone();
    },

    step(dt: number, _elapsed: number): void {
      if (!app) return;
      app.step(dt);
    },

    async dispose(): Promise<void> {
      if (app) {
        await app.dispose();
        app = null;
      }
      device = null;
    },
  };
}
