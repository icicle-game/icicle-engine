import {
  AssetsResource,
  type ComponentOf,
  defineComponent,
  defineObjectResource,
  definePlugin,
  defineSystem,
  f32,
  memoryAssetSource,
  type Optional,
  type Plugin,
  query,
  read,
  res,
  Time,
  Transform,
  Update,
  type UpscaleQuality,
  type UpscalerKind,
  world,
  write,
} from "@icicle-engine/core";
import {
  type BakedMesh,
  camera3d,
  encodeBakedMesh,
  MeshRenderer,
  RenderPlugin,
  RenderPlugins,
  RenderViews,
} from "@icicle-engine/render";
import {
  type UiColor,
  type UiNode,
  UiPlugin,
  UiRuntime,
  UiTree,
  uiHudCamera,
  uiWorldCamera,
} from "@icicle-engine/ui";

function makeTexturedQuad(materialRef: string, halfW: number, halfH: number): BakedMesh {
  const attributes = new Uint32Array(12);
  const uv = new Float32Array(attributes.buffer);
  const uvs = [0, 1, 1, 1, 1, 0, 0, 0];
  for (let i = 0; i < 4; i++) {
    uv[i * 3] = uvs[i * 2] as number;
    uv[i * 3 + 1] = uvs[i * 2 + 1] as number;
    attributes[i * 3 + 2] = 0xffffffff;
  }
  return {
    bounds: new Float32Array([-halfW, -halfH, -0.01, halfW, halfH, 0.01]),
    sections: [{ material: materialRef, firstCluster: 0, clusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 4, 2]),
    clusterBounds: new Float32Array([0, 0, 0, Math.hypot(halfW, halfH), 0, 0, 1, 0.1]),
    clusterVertices: new Uint32Array([0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
    positions: new Float32Array([
      -halfW,
      -halfH,
      0,
      halfW,
      -halfH,
      0,
      halfW,
      halfH,
      0,
      -halfW,
      halfH,
      0,
    ]),
    normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
    attributes,
  };
}

function makeBoxMesh(materialRef: string, half = 0.35): BakedMesh {
  const h = half;
  const faces: readonly { n: [number, number, number]; v: [number, number, number][] }[] = [
    {
      n: [0, 0, 1],
      v: [
        [-h, -h, h],
        [h, -h, h],
        [h, h, h],
        [-h, h, h],
      ],
    },
    {
      n: [0, 0, -1],
      v: [
        [h, -h, -h],
        [-h, -h, -h],
        [-h, h, -h],
        [h, h, -h],
      ],
    },
    {
      n: [1, 0, 0],
      v: [
        [h, -h, h],
        [h, -h, -h],
        [h, h, -h],
        [h, h, h],
      ],
    },
    {
      n: [-1, 0, 0],
      v: [
        [-h, -h, -h],
        [-h, -h, h],
        [-h, h, h],
        [-h, h, -h],
      ],
    },
    {
      n: [0, 1, 0],
      v: [
        [-h, h, h],
        [h, h, h],
        [h, h, -h],
        [-h, h, -h],
      ],
    },
    {
      n: [0, -1, 0],
      v: [
        [-h, -h, -h],
        [h, -h, -h],
        [h, -h, h],
        [-h, -h, h],
      ],
    },
  ];
  const positions: number[] = [];
  const normals: number[] = [];
  const vertices: number[] = [];
  const triangles: number[] = [];
  for (let f = 0; f < faces.length; f++) {
    const face = faces[f] as (typeof faces)[number];
    const base = f * 4;
    for (let i = 0; i < 4; i++) {
      const p = face.v[i] as [number, number, number];
      positions.push(p[0], p[1], p[2]);
      normals.push(face.n[0], face.n[1], face.n[2], 1, 0, 0, 1);
      vertices.push(base + i);
    }
    triangles.push(base, base + 1, base + 2, base, base + 2, base + 3);
  }
  return {
    bounds: new Float32Array([-h, -h, -h, h, h, h]),
    sections: [{ material: materialRef, firstCluster: 0, clusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 24, 12]),
    clusterBounds: new Float32Array([0, 0, 0, h * 2, 0, 0, 1, -1]),
    clusterVertices: new Uint32Array(vertices),
    clusterTriangles: new Uint8Array(triangles),
    positions: new Float32Array(positions),
    normals: new Float32Array(normals),
    attributes: new Uint32Array(24 * 3),
  };
}

/** Orbits an Entity around the 3D UI panel so users see live depth occlusion + disocclusion. */
export const OrbitOccluder: ComponentOf<{
  readonly radius: number;
  readonly speed: number;
  readonly phase: number;
}> = defineComponent("uiupscale.OrbitOccluder", {
  radius: f32,
  speed: f32,
  phase: f32,
});

type BackendChoice = "none" | "auto" | UpscalerKind;

interface DemoState {
  backend: BackendChoice;
  quality: UpscaleQuality;
  errorText: Optional<string>;
  worldClicks: number;
  hudWidth: number;
  hudHeight: number;
  hudTree: Optional<UiTree>;
  worldTree: Optional<UiTree>;
  statusNode: Optional<UiNode>;
  errorNode: Optional<UiNode>;
  worldCounterNode: Optional<UiNode>;
  worldButtonNode: Optional<UiNode>;
  backendButtons: Map<BackendChoice, UiNode>;
  qualityButtons: Map<UpscaleQuality, UiNode>;
}

const DemoStateResource = defineObjectResource<DemoState>("uiupscale.demoState");

const activeBg: UiColor = [0.16, 0.48, 0.88, 0.96];
const idleBg: UiColor = [0.14, 0.17, 0.24, 0.9];
const errorBg: UiColor = [0.68, 0.14, 0.18, 0.96];
const worldIdleBg: UiColor = [0.22, 0.55, 0.92, 1];
const worldHoverBg: UiColor = [0.32, 0.68, 1, 1];
const worldActiveBg: UiColor = [0.12, 0.78, 0.52, 1];

const AssetsPlugin = definePlugin({
  name: "uiupscale.assets",
  register: [
    memoryAssetSource("uiupscale.files", {
      "world-panel.mesh": encodeBakedMesh(
        makeTexturedQuad("icicle.material:world-panel.imaterial", 1.35, 0.85),
      ),
      "world-panel.imaterial": JSON.stringify({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [1, 1, 1, 1], baseColorTexture: "icicle.image:0" },
      }),
      "occluder.mesh": encodeBakedMesh(makeBoxMesh("icicle.material:occluder.imaterial", 0.32)),
      "occluder.imaterial": JSON.stringify({
        shadingModel: "icicle.pbr@1",
        params: { emissiveFactor: [0.92, 0.36, 0.16] },
      }),
      "floor.mesh": encodeBakedMesh(makeTexturedQuad("icicle.material:floor.imaterial", 5.5, 5.5)),
      "floor.imaterial": JSON.stringify({
        shadingModel: "icicle.pbr@1",
        params: { emissiveFactor: [0.06, 0.08, 0.12] },
      }),
    }),
  ],
});

function createDemoState(hudWidth: number, hudHeight: number): DemoState {
  return {
    backend: "wgsl-fsr",
    quality: "quality",
    errorText: undefined,
    worldClicks: 0,
    hudWidth,
    hudHeight,
    hudTree: undefined,
    worldTree: undefined,
    statusNode: undefined,
    errorNode: undefined,
    worldCounterNode: undefined,
    worldButtonNode: undefined,
    backendButtons: new Map(),
    qualityButtons: new Map(),
  };
}

function syncButtonStyles(demo: DemoState): void {
  for (const [choice, btn] of demo.backendButtons) {
    btn.style = {
      ...btn.style,
      backgroundColor: choice === demo.backend ? activeBg : idleBg,
    };
  }
  for (const [q, btn] of demo.qualityButtons) {
    btn.style = {
      ...btn.style,
      backgroundColor: q === demo.quality ? activeBg : idleBg,
    };
  }
  if (demo.errorNode) {
    demo.errorNode.visible = demo.errorText !== undefined;
    demo.errorNode.text = demo.errorText ?? "";
  }
}

function buildHudTree(
  demo: DemoState,
  width: number,
  height: number,
  onSelectBackend: (b: BackendChoice) => void,
  onSelectQuality: (q: UpscaleQuality) => void,
): UiTree {
  demo.backendButtons.clear();
  demo.qualityButtons.clear();

  const backendChoices: readonly { id: BackendChoice; label: string }[] = [
    { id: "none", label: "OFF" },
    { id: "auto", label: "AUTO" },
    { id: "wgsl-fsr", label: "FSR2" },
    { id: "wgsl-fsr1", label: "FSR1" },
    { id: "fsr3", label: "FSR3" },
    { id: "xess", label: "XeSS" },
    { id: "dlss", label: "DLSS" },
  ];
  const qualityChoices: readonly { id: UpscaleQuality; label: string }[] = [
    { id: "quality", label: "Q 1.5x" },
    { id: "balanced", label: "B 1.7x" },
    { id: "performance", label: "P 2.0x" },
  ];

  const backendButtonNodes: UiNode[] = backendChoices.map((item) => {
    const node: UiNode = {
      id: `btn-backend-${item.id}`,
      kind: "button",
      text: item.label,
      style: {
        width: 58,
        height: 28,
        borderRadius: 6,
        backgroundColor: item.id === demo.backend ? activeBg : idleBg,
        color: [0.96, 0.98, 1, 1],
        fontSize: 13,
      },
      onClick: () => onSelectBackend(item.id),
    };
    demo.backendButtons.set(item.id, node);
    return node;
  });

  const qualityButtonNodes: UiNode[] = qualityChoices.map((item) => {
    const node: UiNode = {
      id: `btn-quality-${item.id}`,
      kind: "button",
      text: item.label,
      style: {
        width: 64,
        height: 28,
        borderRadius: 6,
        backgroundColor: item.id === demo.quality ? activeBg : idleBg,
        color: [0.96, 0.98, 1, 1],
        fontSize: 13,
      },
      onClick: () => onSelectQuality(item.id),
    };
    demo.qualityButtons.set(item.id, node);
    return node;
  });

  const statusNode: UiNode = {
    id: "hud-status",
    kind: "text",
    text: "HUD: Native | Upscale: wgsl-fsr (quality)",
    style: {
      fontSize: 13,
      color: [0.76, 0.86, 0.98, 1],
    },
  };
  demo.statusNode = statusNode;

  const errorNode: UiNode = {
    id: "hud-error",
    kind: "button",
    visible: false,
    text: "",
    style: {
      position: "absolute",
      left: 12,
      top: 86,
      width: Math.max(240, width - 24),
      height: 30,
      borderRadius: 6,
      backgroundColor: errorBg,
      color: [1, 0.95, 0.95, 1],
      fontSize: 13,
    },
    onClick: () => {
      demo.errorText = undefined;
      syncButtonStyles(demo);
    },
  };
  demo.errorNode = errorNode;

  const root: UiNode = {
    id: "hud-root",
    kind: "box",
    style: { width: "100%", height: "100%" },
    children: [
      {
        id: "hud-topbar",
        kind: "box",
        style: {
          position: "absolute",
          left: 12,
          top: 10,
          width: Math.max(240, width - 24),
          height: 68,
          borderRadius: 8,
          backgroundColor: [0.06, 0.08, 0.13, 0.86],
          borderColor: [0.22, 0.3, 0.44, 0.9],
          borderWidth: 1,
          padding: 8,
          gap: 6,
          flexDirection: "column",
        },
        children: [
          {
            id: "hud-title-row",
            kind: "box",
            style: { flexDirection: "row", justifyContent: "space-between", alignItems: "center" },
            children: [
              {
                id: "hud-title",
                kind: "text",
                text: "ICICLE GPU UI 超分演示",
                style: { fontSize: 15, color: [1, 1, 1, 1] },
              },
              statusNode,
            ],
          },
          {
            id: "hud-controls-row",
            kind: "box",
            style: { flexDirection: "row", gap: 6, alignItems: "center" },
            children: [...backendButtonNodes, ...qualityButtonNodes],
          },
        ],
      },
      errorNode,
    ],
  };

  return new UiTree(root, width, height);
}

function buildWorldUiTree(demo: DemoState): UiTree {
  const counterNode: UiNode = {
    id: "world-counter",
    kind: "text",
    text: "3D PANEL CLICKS: 0",
    style: { fontSize: 22, color: [0.95, 0.98, 1, 1] },
  };
  demo.worldCounterNode = counterNode;

  const actionBtn: UiNode = {
    id: "world-pulse-btn",
    kind: "button",
    text: "点击 3D 按钮 +1",
    style: {
      width: 280,
      height: 76,
      borderRadius: 12,
      backgroundColor: worldIdleBg,
      hoverBackgroundColor: worldHoverBg,
      color: [1, 1, 1, 1],
      fontSize: 20,
    },
    onClick: () => {
      demo.worldClicks += 1;
      if (demo.worldCounterNode) {
        demo.worldCounterNode.text = `3D PANEL CLICKS: ${demo.worldClicks}`;
      }
      actionBtn.style = {
        ...actionBtn.style,
        backgroundColor: demo.worldClicks % 2 === 1 ? worldActiveBg : worldIdleBg,
      };
    },
  };
  demo.worldButtonNode = actionBtn;

  const root: UiNode = {
    id: "world-root",
    kind: "box",
    style: {
      width: "100%",
      height: "100%",
      backgroundColor: [0.08, 0.11, 0.18, 0.96],
      borderColor: [0.25, 0.6, 0.95, 1],
      borderWidth: 4,
      borderRadius: 16,
      padding: 28,
      gap: 20,
      flexDirection: "column",
      alignItems: "center",
      justifyContent: "center",
    },
    children: [
      {
        id: "world-heading",
        kind: "text",
        text: "世界空间 3D UI 面板",
        style: { fontSize: 24, color: [0.55, 0.85, 1, 1] },
      },
      counterNode,
      actionBtn,
    ],
  };
  return new UiTree(root, 512, 320);
}

const orbitAndSync = defineSystem({
  id: "uiupscale.orbitAndSync",
  on: Update,
  params: {
    q: query([read(OrbitOccluder), write(Transform)]),
    time: res(Time),
    w: world(),
  },
  run({ q, time, w }) {
    const demo = w.resource(DemoStateResource);
    q.forEach(({ radius, speed, phase }, t) => {
      const a = time.elapsed * speed + phase;
      const x = Math.cos(a) * radius;
      const z = Math.sin(a) * radius;
      const half = a * 0.6;
      t.translation = [x, 0.05, z];
      t.rotation = [0, Math.sin(half), 0, Math.cos(half)];
    });

    if (!demo) return;
    const views = w.resource(RenderViews);
    const main3d = views?.views.find(
      (v) => v.window === "main" && v.path.id === "icicle.forwardPlus",
    );
    if (main3d) {
      const [, , dw, dh] = main3d.viewport;
      if (dw > 0 && dh > 0 && (dw !== demo.hudWidth || dh !== demo.hudHeight)) {
        demo.hudWidth = dw;
        demo.hudHeight = dh;
        if (demo.hudTree) {
          demo.hudTree.setViewport(dw, dh);
          if (demo.errorNode) {
            demo.errorNode.style = { ...demo.errorNode.style, width: Math.max(240, dw - 24) };
          }
        }
      }
      if (demo.statusNode) {
        const up = main3d.upscaling;
        const rs = main3d.renderSize;
        demo.statusNode.text = up
          ? `Upscale: ${up.backend} (${up.quality} ${rs?.[0]}x${rs?.[1]} -> ${dw}x${dh})`
          : `Upscale: OFF (Native ${dw}x${dh})`;
      }
    }
  },
});

const game: Plugin = definePlugin({
  name: "uiupscale",
  requires: [[RenderPlugin, { width: 1280, height: 720 }], RenderPlugins, UiPlugin, AssetsPlugin],
  register: [DemoStateResource, OrbitOccluder, orbitAndSync],
  start({ world: w }) {
    const views = w.resource(RenderViews);
    const winSize = views?.targets.windows.get("main");
    const demo = createDemoState(winSize?.width ?? 1280, winSize?.height ?? 720);
    w.insertResource(DemoStateResource, demo);

    const assets = w.resource(AssetsResource);
    if (!assets) return;
    const panelMesh = assets.load("icicle.mesh:world-panel.mesh");
    const occluderMesh = assets.load("icicle.mesh:occluder.mesh");
    const floorMesh = assets.load("icicle.mesh:floor.mesh");

    // 1. Offscreen 3D world-space UI camera rendering into icicle.image:0.
    w.spawn(...uiWorldCamera(0, 512, 320), [Transform, {}]);
    // 2. Main 3D camera looking at the world-space UI panel and orbiting occluder.
    w.spawn(...camera3d({ clearColor: [0.03, 0.05, 0.09, 1] }), [
      Transform,
      { translation: [0, 0.35, 3.8], rotation: [-0.04, 0, 0, Math.sqrt(1 - 0.04 * 0.04)] },
    ]);
    // 3. Floor plane and 3D world-space UI panel (reactiveMask = 1 via icicle.image:0).
    const halfSin = Math.SQRT1_2;
    w.spawn(
      [MeshRenderer, { mesh: floorMesh }],
      [Transform, { translation: [0, -1.1, 0], rotation: [-halfSin, 0, 0, halfSin] }],
    );
    const panelEntity = w.spawn(
      [MeshRenderer, { mesh: panelMesh }],
      [Transform, { translation: [0, 0.0, 0] }],
    );
    // 4. Orbiting foreground 3D box passing in front of and behind the 3D UI panel.
    w.spawn(
      [MeshRenderer, { mesh: occluderMesh }],
      [Transform, { translation: [1.5, 0.05, 0.8] }],
      [OrbitOccluder, { radius: 1.55, speed: 0.75, phase: 0.45 }],
    );
    // 5. Native-resolution 2D HUD overlay camera.
    w.spawn(...uiHudCamera(), [Transform, {}]);

    const applyUpscaling = (backend: BackendChoice, quality: UpscaleQuality) => {
      const rv = w.resource(RenderViews);
      if (!rv) return;
      try {
        if (backend === "none") {
          rv.setUpscaling("main", { enabled: false });
        } else {
          rv.setUpscaling("main", { enabled: true, backend, quality, sharpness: 0.3 });
        }
        demo.backend = backend;
        demo.quality = quality;
        demo.errorText = undefined;
      } catch (e) {
        // Never fall back silently: keep previous active backend and show an in-engine error banner.
        demo.errorText = e instanceof Error ? e.message : String(e);
      }
      syncButtonStyles(demo);
    };

    const ui = w.resource(UiRuntime);
    if (ui) {
      demo.hudTree = buildHudTree(
        demo,
        demo.hudWidth,
        demo.hudHeight,
        (b) => applyUpscaling(b, demo.quality),
        (q) => applyUpscaling(demo.backend, q),
      );
      demo.worldTree = buildWorldUiTree(demo);
      ui.setWindowUi("main", demo.hudTree);
      ui.setImageUi(0, demo.worldTree);
      ui.registerWorldSurface("ui-upscale-panel", {
        image: 0,
        entity: panelEntity,
        width: 2.7,
        height: 1.7,
      });
    }

    // Enable wgsl-fsr Quality by default so native HUD vs upscaled 3D contrast is visible immediately.
    applyUpscaling("wgsl-fsr", "quality");
  },
});

export default game;
