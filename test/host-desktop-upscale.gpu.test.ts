import {
  type AssetStore,
  AssetsResource,
  createInspectionClient,
  definePlugin,
  memoryAssetSource,
  type Optional,
  type PluginContext,
  Transform,
  tomlText,
} from "@icicle-engine/core";
import {
  createDesktopAppHost,
  probeDesktopUpscalers,
  runDesktopApp,
} from "@icicle-engine/host-desktop";
import {
  type BakedMesh,
  camera3d,
  encodeBakedMesh,
  MeshRenderer,
  RenderPlugins,
  RenderViews,
} from "@icicle-engine/render";
import { expect, test } from "vitest";

const activeAdapter: "hardware" | "software" =
  process.env.ICICLE_GPU === "hardware" ? "hardware" : "software";

function makeQuadMesh(materialRef: string, halfSize = 1.2): BakedMesh {
  const s = halfSize;
  return {
    bounds: new Float32Array([-s, -s, -0.01, s, s, 0.01]),
    sections: [{ material: materialRef, firstCluster: 0, clusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 4, 2]),
    clusterBounds: new Float32Array([0, 0, 0, s * 1.5, 0, 0, 1, 0.1]),
    clusterVertices: new Uint32Array([0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
    positions: new Float32Array([-s, -s, 0, s, -s, 0, s, s, 0, -s, s, 0]),
    normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
    attributes: new Uint32Array(12),
  };
}

const DesktopSceneAssets = definePlugin({
  name: "game.desktop_upscale_assets",
  register: [
    memoryAssetSource("game.desktopFiles", {
      "quad.mesh": encodeBakedMesh(makeQuadMesh("icicle.material:quad.material.toml")),
      "quad.material.toml": tomlText({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [0.2, 0.75, 0.95, 1] },
      }),
    }),
  ],
});

test("the desktop App Host drives RenderPlugins with upscaling enabled, dispatching native Vulkan Compute on hardware or WGSL FSR on software", async () => {
  const probe = probeDesktopUpscalers();
  const expectedBackend =
    activeAdapter === "hardware" && probe.upscalers.preferredNative
      ? probe.upscalers.preferredNative
      : "wgsl-fsr";

  let game: Optional<PluginContext>;
  const desktop = await createDesktopAppHost({
    app: {
      game: definePlugin({
        name: "game",
        requires: [RenderPlugins, DesktopSceneAssets],
        start(ctx) {
          game = ctx;
        },
      }),
      gpu: activeAdapter,
    },
    width: 320,
    height: 180,
    headless: true,
    upscaler: "auto",
  });

  try {
    const { world } = game as unknown as PluginContext;
    const assets = world.resource(AssetsResource) as AssetStore;
    const mesh = assets.load("icicle.mesh:quad.mesh");
    world.spawn(
      ...camera3d({
        clearColor: [0.05, 0.08, 0.14, 1],
      }),
      [Transform, { translation: [0, 0, 4] }],
    );
    world.spawn([MeshRenderer, { mesh }], [Transform, { translation: [0, 0, 0] }]);

    const client = createInspectionClient(desktop.appHost.connect("main"));
    await assets.settled();
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "auto",
      quality: "quality",
      sharpness: 0.2,
    });
    // The Driver passes frames without a Step while the GPU is behind.
    for (let i = 0; desktop.window.presentation.presentedFrames < 6; i++) {
      desktop.frame((i * 1000) / 60);
      await new Promise((r) => setTimeout(r, 10));
    }
    await client.call("render.ready", {});

    const snap = await client.call("render.graph_snapshot", {});
    expect(snap.passes.some((p) => p.feature === "icicle.upscale")).toBe(true);
    if (expectedBackend === "fsr3") {
      expect(snap.passes.some((p) => p.kind === "external" && p.feature === "icicle.upscale")).toBe(
        true,
      );
    }
    const views = world.resource(RenderViews);
    const activeView = views?.views[0];
    expect(activeView?.upscaling?.backend).toBe(expectedBackend);
    expect(activeView?.renderSize?.[0]).toBeLessThan(320);
    await desktop.window.flush();
    expect(desktop.window.presentation.uploadedFrames).toBeGreaterThanOrEqual(1);
    expect(desktop.window.presentation.rendererName.length).toBeGreaterThan(0);

    // Screenshot confirms the rendered quad survived upscaling + tonemapping without blank frames.
    const shot = await client.call("render.screenshot", {});
    expect(shot.width).toBe(320);
    expect(shot.height).toBe(180);
    expect(shot.likelyBlank).toBe(false);
    expect(shot.failedPipelines).toBeUndefined();
  } finally {
    await desktop.close();
  }
});

test("runDesktopApp applies upscaleQuality/upscaleSharpness and rejects unavailable explicit native backends", async () => {
  const GamePlugin = definePlugin({
    name: "acme.desktopDriverGame",
    requires: [RenderPlugins, DesktopSceneAssets],
    register: [],
  });

  const okResult = await runDesktopApp({
    app: { game: GamePlugin, gpu: "software" },
    headless: true,
    width: 320,
    height: 180,
    upscaler: "wgsl-fsr",
    upscaleQuality: "performance",
    upscaleSharpness: 0.4,
    maxFrames: 2,
    fixedDt: 1 / 60,
  });
  expect(okResult.ok).toBe(true);
  expect(okResult.upscalerDiagnostic).toMatchObject({
    requested: "wgsl-fsr",
    available: true,
    resolved: "wgsl-fsr",
  });

  await expect(
    runDesktopApp({
      app: { game: GamePlugin, gpu: "software" },
      headless: true,
      upscaler: "metalfx",
      maxFrames: 1,
    }),
  ).rejects.toMatchObject({ kind: "icicle.bad_state", path: "upscaler" });
});
