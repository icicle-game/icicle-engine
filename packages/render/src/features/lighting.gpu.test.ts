import { createGpuSession, createRenderGraph, type RenderFeature } from "@icicle-engine/gpu";
import { describe, expect, test } from "vitest";
import { type CameraView, projectionMatrix } from "../extract/camera.ts";
import { GPU_LIGHT_POINT, packLightBuffer } from "../extract/lighting.ts";
import { defaultLighting, type FrameInputs } from "../extract/scene-lighting.ts";
import { pbrShadingModel } from "../forward-plus/shading-models.ts";
import { readMaterial } from "../materials/material.ts";
import { forwardPlusScene, square } from "../test/forward-plus-scene.ts";
import { compositeFeature } from "./composite.ts";
import { skyFeature } from "./sky.ts";

async function readRgba(
  device: GPUDevice,
  texture: GPUTexture,
  width: number,
  height: number,
): Promise<Uint8Array> {
  const bytesPerRow = Math.ceil((width * 4) / 256) * 256;
  const readback = device.createBuffer({
    size: bytesPerRow * height,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const enc = device.createCommandEncoder();
  enc.copyTextureToBuffer({ texture }, { buffer: readback, bytesPerRow }, [width, height]);
  device.queue.submit([enc.finish()]);
  await readback.mapAsync(GPUMapMode.READ);
  const src = new Uint8Array(readback.getMappedRange());
  const out = new Uint8Array(width * height * 4);
  for (let y = 0; y < height; y++) {
    out.set(src.subarray(y * bytesPerRow, y * bytesPerRow + width * 4), y * width * 4);
  }
  readback.unmap();
  readback.destroy();
  return out;
}

describe("multi-light, procedural sky, and HDR post-processing (GPU)", () => {
  test("PointLight illuminates a dark PBR surface in Forward+", async () => {
    const pointLights = packLightBuffer([
      {
        kind: GPU_LIGHT_POINT,
        position: [0, 0.5, 2],
        range: 10,
        direction: [0, -1, 0],
        color: [0, 20, 0], // Pure bright green point light
        cosInner: 1,
        cosOuter: 1,
      },
    ]);
    const scene = await forwardPlusScene(navigator.gpu, "T1", [pbrShadingModel], 32);
    try {
      // Dark sun/sky so only the green PointLight illuminates the quad.
      Object.assign(scene.frame, {
        lighting: {
          sunDirection: [0, 1, 0],
          sunColor: [0, 0, 0],
          sky: [0, 0, 0],
          ground: [0, 0, 0],
        },
        lights: pointLights,
      });
      const mat = scene.forwardPlus.materials.add(
        readMaterial(
          {
            shadingModel: "icicle.pbr@2",
            params: {
              baseColorFactor: [1, 1, 1, 1],
              metallicFactor: 0,
              roughnessFactor: 0.9,
            },
          },
          [pbrShadingModel],
        ),
      );
      scene.add(square, mat);
      const pixels = await scene.render();
      // Center pixel (16, 16) should be bright green from the PointLight.
      const [r = 0, g = 0, b = 0] = scene.pixel(pixels, 16, 16);
      expect(g).toBeGreaterThan(80);
      expect(g).toBeGreaterThan(r + 40);
      expect(g).toBeGreaterThan(b + 40);
    } finally {
      scene.session.device.destroy();
    }
  });

  test("skyFeature draws gradient/procedural sky over background pixels without overwriting geometry", async () => {
    const session = await createGpuSession(navigator.gpu);
    const { device } = session;
    const width = 16;
    const height = 16;
    const target = device.createTexture({
      size: [width, height],
      format: "rgba8unorm",
      usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
    });
    const proj = projectionMatrix(
      {
        kind: "perspective",
        fovY: Math.PI / 3,
        near: 0.1,
        far: 100,
        scaling: "pixelsPerUnit",
        pixelsPerUnit: 100,
        height: 10,
        matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
      },
      width,
      height,
    );
    const frame: FrameInputs = {
      lighting: defaultLighting,
      time: 0,
      sky: {
        mode: "procedural",
        zenithColor: [0.05, 0.2, 0.9],
        horizonColor: [0.6, 0.7, 0.85],
        groundColor: [0.3, 0.15, 0.05],
        sunDiscSize: 0.02,
        sunDiscIntensity: 15,
        ambientIntensity: 1,
      },
    };
    const sceneFeature: RenderFeature = {
      id: "test.scene",
      publishes: ["icicle.sceneColor", "icicle.sceneDepth"],
      setup(graph) {
        const color = graph.createTexture("icicle.sceneColor", {
          format: "rgba16float",
          size: [width, height],
          clear: [0, 0, 0, 0],
        });
        const depth = graph.createTexture("icicle.sceneDepth", {
          format: "depth32float",
          size: [width, height],
          clear: 0,
        });
        graph.rasterPass("scene", { color: [color], depth }, () => {});
        graph.publish("icicle.sceneColor", color);
        graph.publish("icicle.sceneDepth", depth);
      },
    };
    const view: CameraView = {
      id: "main",
      path: { id: "test.sky", features: ["test.scene", "icicle.sky", "icicle.tonemap"] },
      target,
      camera: 0,
      window: "main",
      order: 0,
      viewport: [0, 0, width, height],
      clearColor: undefined,
      layers: 1,
      projection: proj,
      transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    };
    const graph = createRenderGraph(session, {
      features: [sceneFeature, skyFeature(session, frame), compositeFeature(session, frame)],
    });
    graph.render([view]);
    await session.pipelines.ready();
    device.pushErrorScope("validation");
    graph.render([view]);
    expect(await device.popErrorScope()).toBeNull();

    const pixels = await readRgba(device, target, width, height);
    device.destroy();
    // Top row looks skyward (high blue), bottom row looks toward ground (warm brown: R > B).
    const topIdx = (1 * width + 8) * 4;
    const botIdx = ((height - 2) * width + 8) * 4;
    expect(pixels[topIdx + 2] ?? 0).toBeGreaterThan(pixels[topIdx] ?? 0);
    expect(pixels[botIdx] ?? 0).toBeGreaterThan(pixels[botIdx + 2] ?? 0);
  });

  test("PostProcess Bloom, ACES tonemap, and Vignette run cleanly without validation errors", async () => {
    const session = await createGpuSession(navigator.gpu);
    const { device } = session;
    const width = 32;
    const height = 32;
    const target = device.createTexture({
      size: [width, height],
      format: "rgba8unorm",
      usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
    });
    const frame: FrameInputs = {
      lighting: defaultLighting,
      time: 0,
      postProcess: {
        tonemap: "aces",
        exposure: 0,
        bloomEnabled: true,
        bloomThreshold: 0.5,
        bloomIntensity: 0.6,
        bloomKnee: 0.5,
        fogMode: "none",
        fogColor: [0.5, 0.5, 0.5],
        fogStart: 10,
        fogEnd: 50,
        fogDensity: 0.01,
        vignetteIntensity: 0.6,
        vignetteSmoothness: 0.5,
      },
    };
    const sceneFeature: RenderFeature = {
      id: "test.scene",
      publishes: ["icicle.sceneColor"],
      setup(graph) {
        const color = graph.createTexture("icicle.sceneColor", {
          format: "rgba16float",
          size: [width, height],
          clear: [2.5, 1.5, 0.5, 1],
        });
        graph.rasterPass("scene", { color: [color] }, () => {});
        graph.publish("icicle.sceneColor", color);
      },
    };
    const view: CameraView = {
      id: "main",
      path: { id: "test.post", features: ["test.scene", "icicle.tonemap"] },
      target,
      camera: 0,
      window: "main",
      order: 0,
      viewport: [0, 0, width, height],
      clearColor: undefined,
      layers: 1,
      projection: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
      transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    };
    const graph = createRenderGraph(session, {
      features: [sceneFeature, compositeFeature(session, frame)],
    });
    graph.render([view]);
    await session.pipelines.ready();
    device.pushErrorScope("validation");
    graph.render([view]);
    expect(await device.popErrorScope()).toBeNull();

    const pixels = await readRgba(device, target, width, height);
    device.destroy();
    // Center is brighter than corner due to vignette.
    const center = (16 * width + 16) * 4;
    const corner = 0;
    expect(pixels[center] ?? 0).toBeGreaterThan((pixels[corner] ?? 0) + 20);
  });

  test("pre-upscale distance fog blends over 3D geometry in icicle.sky and 2D paths ignore 3D PostProcess", async () => {
    const session = await createGpuSession(navigator.gpu);
    const { device } = session;
    const width = 16;
    const height = 16;
    const target3d = device.createTexture({
      size: [width, height],
      format: "rgba8unorm",
      usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
    });
    const target2d = device.createTexture({
      size: [width, height],
      format: "rgba8unorm",
      usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
    });
    const proj = projectionMatrix(
      {
        kind: "perspective",
        fovY: Math.PI / 3,
        near: 0.1,
        far: 100,
        scaling: "pixelsPerUnit",
        pixelsPerUnit: 100,
        height: 10,
        matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
      },
      width,
      height,
    );
    const frame: FrameInputs = {
      lighting: defaultLighting,
      time: 0,
      postProcess: {
        tonemap: "none",
        exposure: -4, // Strongly darkens if applied!
        bloomEnabled: false,
        bloomThreshold: 1,
        bloomIntensity: 0,
        bloomKnee: 0.5,
        fogMode: "linear",
        fogColor: [0, 0, 1], // Pure blue fog
        fogStart: 0.01,
        fogEnd: 0.5,
        fogDensity: 0.1,
        vignetteIntensity: 0,
        vignetteSmoothness: 0.5,
      },
    };
    const sceneFeature: RenderFeature = {
      id: "test.scene",
      publishes: ["icicle.sceneColor", "icicle.sceneDepth"],
      setup(graph) {
        // Red geometry at non-zero Reversed-Z depth (0.1 -> ~1m away, well past fogEnd 0.5m).
        const color = graph.createTexture("icicle.sceneColor", {
          format: "rgba16float",
          size: [width, height],
          clear: [1, 0, 0, 1],
        });
        const depth = graph.createTexture("icicle.sceneDepth", {
          format: "depth32float",
          size: [width, height],
          clear: 0.1,
        });
        graph.rasterPass("scene", { color: [color], depth }, () => {});
        graph.publish("icicle.sceneColor", color);
        graph.publish("icicle.sceneDepth", depth);
      },
    };
    const view3d: CameraView = {
      id: "v3d",
      path: { id: "test.3d", features: ["test.scene", "icicle.sky", "icicle.tonemap"] },
      target: target3d,
      camera: 0,
      window: "main",
      order: 0,
      viewport: [0, 0, width, height],
      clearColor: undefined,
      layers: 1,
      projection: proj,
      transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    };
    const view2d: CameraView = {
      id: "v2d",
      path: {
        id: "icicle.2d",
        options: { postProcess: false },
        features: ["test.scene", "icicle.tonemap"],
      },
      target: target2d,
      camera: 1,
      window: "main",
      order: 1,
      viewport: [0, 0, width, height],
      clearColor: undefined,
      layers: 1,
      projection: proj,
      transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    };
    const graph = createRenderGraph(session, {
      features: [sceneFeature, skyFeature(session, frame), compositeFeature(session, frame)],
    });
    graph.render([view3d, view2d]);
    await session.pipelines.ready();
    device.pushErrorScope("validation");
    graph.render([view3d, view2d]);
    expect(await device.popErrorScope()).toBeNull();

    const p3d = await readRgba(device, target3d, width, height);
    const p2d = await readRgba(device, target2d, width, height);
    device.destroy();
    const idx = (8 * width + 8) * 4;
    // 3D view got blue fog (B > R).
    expect(p3d[idx + 2] ?? 0).toBeGreaterThan((p3d[idx] ?? 0) + 10);
    // 2D view bypassed 3D PostProcess exposure (-4 EV) and kept bright red!
    expect(p2d[idx] ?? 0).toBeGreaterThan(220);
    expect(p2d[idx + 2] ?? 0).toBeLessThan(10);
  });
});
