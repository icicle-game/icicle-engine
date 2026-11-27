import {
  addToScene,
  createDirectionalLight,
  createEngine,
  createFreeCamera,
  createHemisphericLight,
  createMeshFromData,
  createPbrMaterial,
  createSceneContext,
  createStandardMaterial,
  disposeEngine,
  disposeScene,
  type EngineContext,
  type FreeCamera,
  type Material,
  type Mesh,
  registerScene,
  renderFrame,
  type SceneContext,
  setPbrAlphaCutoff,
} from "@babylonjs/lite";
import {
  buildHierarchyPlacements,
  buildPlacements,
  createSharedSphere,
  createUniqueMaterialSpec,
  createUniqueMesh,
  MATERIAL_PRESETS,
  type ObjectPlacement,
} from "../geometry.ts";
import type { BenchMode, EngineRunner } from "./types.ts";

export function createBabylonLiteRunner(): EngineRunner {
  let engine: EngineContext | null = null;
  let scene: SceneContext | null = null;
  let camera: FreeCamera | null = null;
  let device: GPUDevice | null = null;
  let cameraRadius = 10;
  let cameraHeight = 4;

  let meshes: Mesh[] = [];
  let placements: readonly ObjectPlacement[] = [];
  let isStaticMode = false;

  return {
    engineName: "babylon-lite",
    get device() {
      return device;
    },
    pipelineNote:
      "Babylon Lite 1.42.0 WebGPU (独立几何+独立材质, 6种交错管线状态, 无阴影, 1x MSAA)",

    async init(canvas: HTMLCanvasElement, mode: BenchMode, count: number): Promise<void> {
      const isHetero = mode.startsWith("hetero-");
      isStaticMode = mode === "static" || mode === "hetero-static";
      const isHierarchy = mode === "hierarchy" || mode === "hetero-hierarchy";

      engine = await createEngine(canvas, { msaaSamples: 1, maxDevicePixelRatio: 1 });
      device = (engine as unknown as { _device?: GPUDevice })._device ?? null;

      scene = createSceneContext(engine);
      scene.clearColor = { r: 0.04, g: 0.05, b: 0.09, a: 1 };

      const sun = createDirectionalLight([-0.55, -0.85, -0.45], 2.5);
      addToScene(scene, sun);

      const hemi = createHemisphericLight([0, 1, 0], 0.85);
      addToScene(scene, hemi);

      const layout = isHierarchy ? buildHierarchyPlacements(count) : buildPlacements(count);
      placements = layout.items;
      cameraRadius = layout.cameraRadius;
      cameraHeight = layout.cameraHeight;

      camera = createFreeCamera([0, cameraHeight, cameraRadius], [0, 0, 0]);
      camera.fov = Math.PI / 4;
      camera.minZ = 0.5;
      camera.maxZ = 1000;
      addToScene(scene, camera);

      const sharedGeo = isHetero ? null : createSharedSphere();
      const sharedMats = isHetero
        ? []
        : MATERIAL_PRESETS.map((m) =>
            createPbrMaterial({
              baseColorFactor: [m.color[0], m.color[1], m.color[2], 1],
              metallicFactor: m.metallic,
              roughnessFactor: m.roughness,
            }),
          );

      meshes = [];
      for (let i = 0; i < placements.length; i++) {
        const it = placements[i];
        if (!it) continue;
        const gd = isHetero ? createUniqueMesh(i) : sharedGeo;
        if (!gd) continue;
        const mesh = createMeshFromData(
          engine,
          `s_${i}`,
          gd.positions,
          gd.normals,
          gd.indices,
          gd.uvs,
        );

        let mat: Material;
        if (isHetero) {
          const spec = createUniqueMaterialSpec(i);
          if (spec.kind === "pbr") {
            const pbr = createPbrMaterial({
              baseColorFactor: [spec.color[0], spec.color[1], spec.color[2], 1],
              metallicFactor: spec.metallic,
              roughnessFactor: spec.roughness,
              doubleSided: spec.doubleSided,
            });
            if (spec.alphaMask) setPbrAlphaCutoff(pbr, 0.5);
            mat = pbr;
          } else {
            const std = createStandardMaterial();
            std.disableLighting = true;
            std.emissiveColor = [spec.color[0], spec.color[1], spec.color[2]];
            std.diffuseColor = [1, 1, 1];
            std.specularColor = [0, 0, 0];
            std.backFaceCulling = !spec.doubleSided;
            mat = std;
          }
        } else {
          const sharedMat = sharedMats[it.materialIndex];
          if (!sharedMat) continue;
          mat = sharedMat;
        }

        mesh.material = mat;
        mesh.position.set(it.x, it.y, it.z);
        const half = it.phase * 0.5;
        mesh.rotationQuaternion.set(0, Math.sin(half), 0, Math.cos(half));
        mesh.scaling.set(it.scale, it.scale, it.scale);
        if (it.parentIndex >= 0) {
          const parent = meshes[it.parentIndex];
          if (parent) mesh.parent = parent;
        }
        addToScene(scene, mesh);
        meshes.push(mesh);
      }

      await registerScene(scene);
      renderFrame(engine, 16.666);
      if (device) await device.queue.onSubmittedWorkDone();
    },

    step(dt: number, elapsed: number): void {
      if (!engine || !camera) return;
      const angle = elapsed * 0.35;
      camera.position.set(
        Math.sin(angle) * cameraRadius,
        cameraHeight,
        Math.cos(angle) * cameraRadius,
      );
      camera.target.set(0, 0, 0);

      if (!isStaticMode) {
        for (let i = 0; i < meshes.length; i++) {
          const it = placements[i];
          const m = meshes[i];
          if (!it || !m) continue;
          const half = (it.phase + elapsed * it.speed) * 0.5;
          m.rotationQuaternion.set(0, Math.sin(half), 0, Math.cos(half));
        }
      }

      renderFrame(engine, dt * 1000);
    },

    dispose(): void {
      if (scene) disposeScene(scene);
      if (engine) disposeEngine(engine);
      scene = null;
      engine = null;
      camera = null;
      meshes = [];
      device = null;
    },
  };
}
