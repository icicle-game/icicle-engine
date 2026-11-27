import * as THREE from "three/webgpu";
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

export function createThreeRunner(): EngineRunner {
  let renderer: THREE.WebGPURenderer | null = null;
  let scene: THREE.Scene | null = null;
  let camera: THREE.PerspectiveCamera | null = null;
  let device: GPUDevice | null = null;
  let cameraRadius = 10;
  let cameraHeight = 4;

  let meshes: THREE.Mesh[] = [];
  let placements: readonly ObjectPlacement[] = [];
  let isStaticMode = false;

  return {
    engineName: "three",
    get device() {
      return device;
    },
    pipelineNote:
      "Three.js r187 WebGPURenderer (独立几何+独立材质, 6种交错管线状态, 无阴影, 1x MSAA)",

    async init(canvas: HTMLCanvasElement, mode: BenchMode, count: number): Promise<void> {
      const isHetero = mode.startsWith("hetero-");
      isStaticMode = mode === "static" || mode === "hetero-static";
      const isHierarchy = mode === "hierarchy" || mode === "hetero-hierarchy";

      renderer = new THREE.WebGPURenderer({ canvas, antialias: false });
      renderer.setPixelRatio(1);
      renderer.setSize(canvas.width, canvas.height, false);
      renderer.toneMapping = THREE.ACESFilmicToneMapping;
      renderer.toneMappingExposure = 1.0;
      await renderer.init();

      const backend = (renderer as unknown as { backend?: { device?: GPUDevice } }).backend;
      device = backend?.device ?? null;

      scene = new THREE.Scene();
      scene.background = new THREE.Color(0.04, 0.05, 0.09);

      const sun = new THREE.DirectionalLight(0xfff5e8, 2.5);
      sun.position.set(55, 85, 45);
      scene.add(sun);

      const hemi = new THREE.HemisphereLight(0x5973a6, 0x1f1a17, 0.85);
      scene.add(hemi);

      const layout = isHierarchy ? buildHierarchyPlacements(count) : buildPlacements(count);
      placements = layout.items;
      cameraRadius = layout.cameraRadius;
      cameraHeight = layout.cameraHeight;

      camera = new THREE.PerspectiveCamera(45, canvas.width / canvas.height, 0.5, 1000);
      camera.position.set(0, cameraHeight, cameraRadius);
      camera.lookAt(0, 0, 0);

      let sharedGeo: THREE.BufferGeometry | null = null;
      let sharedMats: THREE.Material[] = [];
      if (!isHetero) {
        const geoData = createSharedSphere();
        sharedGeo = new THREE.BufferGeometry();
        sharedGeo.setAttribute("position", new THREE.BufferAttribute(geoData.positions, 3));
        sharedGeo.setAttribute("normal", new THREE.BufferAttribute(geoData.normals, 3));
        sharedGeo.setAttribute("uv", new THREE.BufferAttribute(geoData.uvs, 2));
        sharedGeo.setIndex(new THREE.BufferAttribute(geoData.indices, 1));
        sharedMats = MATERIAL_PRESETS.map(
          (m) =>
            new THREE.MeshStandardMaterial({
              color: new THREE.Color().setRGB(
                m.color[0],
                m.color[1],
                m.color[2],
                THREE.LinearSRGBColorSpace,
              ),
              metalness: m.metallic,
              roughness: m.roughness,
            }),
        );
      }

      meshes = [];
      for (let i = 0; i < placements.length; i++) {
        const it = placements[i];
        if (!it) continue;
        let geo: THREE.BufferGeometry;
        let mat: THREE.Material;
        if (isHetero) {
          const gd = createUniqueMesh(i);
          geo = new THREE.BufferGeometry();
          geo.setAttribute("position", new THREE.BufferAttribute(gd.positions, 3));
          geo.setAttribute("normal", new THREE.BufferAttribute(gd.normals, 3));
          geo.setAttribute("uv", new THREE.BufferAttribute(gd.uvs, 2));
          geo.setIndex(new THREE.BufferAttribute(gd.indices, 1));

          const spec = createUniqueMaterialSpec(i);
          const color = new THREE.Color().setRGB(
            spec.color[0],
            spec.color[1],
            spec.color[2],
            THREE.LinearSRGBColorSpace,
          );
          const side = spec.doubleSided ? THREE.DoubleSide : THREE.FrontSide;
          mat =
            spec.kind === "pbr"
              ? new THREE.MeshStandardMaterial({
                  color,
                  metalness: spec.metallic,
                  roughness: spec.roughness,
                  side,
                  alphaTest: spec.alphaMask ? 0.5 : 0,
                })
              : new THREE.MeshBasicMaterial({ color, side });
        } else {
          const sharedMat = sharedMats[it.materialIndex];
          if (!sharedGeo || !sharedMat) continue;
          geo = sharedGeo;
          mat = sharedMat;
        }

        const mesh = new THREE.Mesh(geo, mat);
        mesh.position.set(it.x, it.y, it.z);
        const half = it.phase * 0.5;
        mesh.quaternion.set(0, Math.sin(half), 0, Math.cos(half));
        mesh.scale.setScalar(it.scale);
        if (it.parentIndex >= 0) {
          meshes[it.parentIndex]?.add(mesh);
        } else {
          scene.add(mesh);
        }
        meshes.push(mesh);
      }

      renderer.render(scene, camera);
      if (device) await device.queue.onSubmittedWorkDone();
    },

    step(_dt: number, elapsed: number): void {
      if (!renderer || !scene || !camera) return;
      const angle = elapsed * 0.35;
      camera.position.set(
        Math.sin(angle) * cameraRadius,
        cameraHeight,
        Math.cos(angle) * cameraRadius,
      );
      camera.lookAt(0, 0, 0);

      if (!isStaticMode) {
        for (let i = 0; i < meshes.length; i++) {
          const it = placements[i];
          const m = meshes[i];
          if (!it || !m) continue;
          const half = (it.phase + elapsed * it.speed) * 0.5;
          m.quaternion.set(0, Math.sin(half), 0, Math.cos(half));
        }
      }

      renderer.render(scene, camera);
    },

    dispose(): void {
      renderer?.dispose();
      renderer = null;
      scene = null;
      camera = null;
      meshes = [];
      device = null;
    },
  };
}
