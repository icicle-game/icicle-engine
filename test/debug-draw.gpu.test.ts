import { fileURLToPath } from "node:url";
import {
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import { camera3d, defineRenderFeature, RenderPathKind, RenderPlugin } from "@icicle-engine/render";
import { expect, test } from "vitest";

const wallShader = /* wgsl */ `
struct Out { @builtin(position) position: vec4f, @location(0) color: vec4f }

// Instance 0 is a black backdrop at the far plane, instance 1 a grey wall in front of it.
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Out {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  let wall = f32(i);
  return Out(vec4f(p, 0.5 * wall, 1.0), vec4f(vec3f(0.3 * wall), 1.0));
}

@fragment fn fs(in: Out) -> @location(0) vec4f {
  return in.color;
}
`;

/**
 * A black backdrop with a grey wall over the left half of the View, 0.2 m in front of the camera;
 * its depth is published as `icicle.sceneDepth` (reversed: 0 is far).
 */
const wall = defineRenderFeature({
  id: "acme.wall",
  before: ["icicle.debug_draw"],
  publishes: ["icicle.sceneDepth"],
  setup(graph, view) {
    const depth = graph.createTexture("depth", { format: "depth32float", clear: 0 });
    graph.rasterPass("wall", { color: [view.target], depth }, (pass, { device }) => {
      const module = device.createShaderModule({ code: wallShader });
      pass.setPipeline(
        device.createRenderPipeline({
          layout: "auto",
          vertex: { module },
          fragment: { module, targets: [{ format: "rgba8unorm" }] },
          depthStencil: { format: "depth32float", depthWriteEnabled: true, depthCompare: "always" },
        }),
      );
      pass.draw(3, 1, 0, 0);
      pass.setScissorRect(0, 0, view.width / 2, view.height);
      pass.draw(3, 1, 0, 1);
    });
    graph.publish("icicle.sceneDepth", depth);
  },
});

const Game = definePlugin({
  name: "acme",
  requires: [RenderPlugin],
  register: [
    wall,
    RenderPathKind.define({ id: "acme.path", features: ["acme.wall", "icicle.debug_draw"] }),
    RenderPathKind.define({ id: "acme.lines", features: ["icicle.debug_draw"] }),
  ],
});

async function start(path: string) {
  const written = new Map<string, RgbaImage>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    async writeImage(path, image) {
      written.set(path, image);
    },
  };
  const app = createApp({
    plugins: [InspectionPlugin, Game],
    host,
    configure: { "icicle.render": { width: 64, height: 64 } },
  });
  await app.start();
  // 5 m from the z = 0 plane, where a 1 m square spans about 15 pixels.
  app.world.spawn(...camera3d({ path }), [Transform, { translation: [0, 0, 5] }]);
  app.step(1 / 60);
  const client = createInspectionClient(serveInspection(app));
  /** Screenshots the last Step's frame; the App stays paused. */
  const shot = async () => {
    const screenshot = await client.call("render.screenshot", {});
    return { ...screenshot, image: written.get(screenshot.path) as RgbaImage };
  };
  return { app, client, shot };
}

const red = [1, 0, 0, 1];
const green = [0, 1, 0, 1];
const blue = [0.2, 0.4, 1, 1];
const yellow = [1, 1, 0, 1];

test("render.debug_draw draws each layer's lines, polylines and arcs over the frame; depth-tested ones hide behind the scene", async () => {
  const { app, client, shot } = await start("acme.path");
  await shot();
  const hash = worldHash(app.world).hash;

  await client.call("render.debug_draw", {
    layer: "axes",
    shapes: [
      {
        kind: "polyline",
        points: [
          [-2, 0.5, 0],
          [2, 0.5, 0],
        ],
        color: red,
      },
      {
        kind: "polyline",
        points: [
          [-2, -0.5, 0],
          [2, -0.5, 0],
        ],
        color: green,
        depthTest: false,
      },
    ],
  });
  await client.call("render.debug_draw", {
    layer: "bounds",
    shapes: [
      {
        kind: "polyline",
        points: [
          [-1, -1, 0],
          [1, -1, 0],
          [1, 1, 0],
          [-1, 1, 0],
        ],
        closed: true,
        color: yellow,
        depthTest: false,
      },
      { kind: "arc", center: [0, 0, 0], x: [1.5, 0, 0], y: [0, 1.5, 0], color: blue },
      {
        kind: "arc",
        center: [0, 0, 0],
        x: [0.5, 0, 0],
        y: [0, 0.5, 0],
        start: 0,
        end: Math.PI,
        color: red,
        depthTest: false,
      },
    ],
  });
  expect(worldHash(app.world).hash).toBe(hash);
  const { image } = await shot();

  const golden = fileURLToPath(new URL("golden/debug-draw.png", import.meta.url));
  const result = await expectGolden(image, golden);
  expect(result.status).toMatch(/^(match|updated)$/);
  await app.dispose();
});

test("a Debug Draw layer stays until it is set again: null clears it from the next frame and leaves other layers drawn", async () => {
  // No `icicle.sceneDepth` in this Render Path, so nothing hides depth-tested lines.
  const { app, client, shot } = await start("acme.lines");
  const hash = async () => (await shot()).pixelHash;
  const line = (y: number) => [
    {
      kind: "polyline" as const,
      points: [
        [-2, y, 0],
        [2, y, 0],
      ],
      color: red,
    },
  ];
  const plain = await hash();

  await client.call("render.debug_draw", { layer: "b", shapes: line(-1) });
  const onlyB = await hash();
  await client.call("render.debug_draw", { layer: "a", shapes: line(1) });
  const both = await hash();
  expect(new Set([plain, onlyB, both]).size).toBe(3);
  app.step(1 / 60);
  expect(await hash()).toBe(both);

  await client.call("render.debug_draw", { layer: "a", shapes: null });
  expect(await hash()).toBe(onlyB);
  await client.call("render.debug_draw", { layer: "b", shapes: [] });
  expect(await hash()).toBe(plain);

  await expect(
    client.call("render.debug_draw", {
      layer: "a",
      shapes: [{ kind: "polyline", points: [[0, 0]], color: red }],
    }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params" });
  await app.dispose();
});

test("render.debug_draw fills mesh shapes, depth-tested ones hidden behind the scene, and draws lines `width` pixels wide", async () => {
  const { app, client, shot } = await start("acme.path");
  await client.call("render.debug_draw", {
    layer: "handles",
    shapes: [
      {
        kind: "mesh",
        positions: [
          [-1.5, 0.2, 0],
          [1.5, 0.2, 0],
          [1.5, 1, 0],
          [-1.5, 1, 0],
        ],
        indices: [0, 1, 2, 0, 2, 3],
        color: red,
      },
      {
        kind: "mesh",
        positions: [
          [-1.5, -0.2, 0],
          [0, -1.2, 0],
          [1.5, -0.2, 0],
        ],
        color: green,
        depthTest: false,
      },
      {
        kind: "polyline",
        points: [
          [-2, -1.6, 0],
          [2, -1.6, 0],
        ],
        color: blue,
        width: 5,
        depthTest: false,
      },
    ],
  });
  const { image } = await shot();
  const at = (x: number, y: number) => [
    ...image.data.subarray(4 * (y * 64 + x), 4 * (y * 64 + x) + 4),
  ];
  const [r, g, b] = [
    [255, 0, 0, 255],
    [0, 255, 0, 255],
    [51, 102, 255, 255],
  ];

  // About 15 pixels to the meter around the center (32, 32), y up; the wall covers x < 32.
  expect(at(47, 23)).toEqual(r);
  expect(at(17, 23)).not.toEqual(r);
  expect(at(32, 39)).toEqual(g);
  expect(at(25, 37)).toEqual(g);
  const wide = Array.from({ length: 64 }, (_, y) => at(48, y)).filter((p) => `${p}` === `${b}`);
  expect(wide.length).toBeGreaterThanOrEqual(4);
  expect(wide.length).toBeLessThanOrEqual(6);
  await app.dispose();
});
