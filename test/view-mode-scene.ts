import {
  type App,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  type InspectionClient,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import type { RgbaImage } from "@icicle-engine/host-node";
import { ImportersPlugin } from "@icicle-engine/importers";
import {
  camera2d,
  camera3d,
  MeshRenderer,
  RenderPlugins,
  Sorting,
  Sprite,
  ToonPlugin,
  type ViewMode,
} from "@icicle-engine/render";
import { expect } from "vitest";
import { cubeGlb } from "./cube-glb.ts";

export interface ModeScene {
  readonly app: App;
  readonly client: InspectionClient;
  /** A screenshot of the window in `mode`. */
  shot(mode: ViewMode): Promise<RgbaImage>;
}

export const pixel = ({ data, width }: RgbaImage, x: number, y: number): number[] => [
  ...data.subarray(4 * (y * width + x), 4 * (y * width + x) + 4),
];

/** Whether an RGBA pixel is gray: its channels within 24 of each other. */
export const gray = ([r = 0, g = 0, b = 0]: number[]): boolean =>
  Math.max(r, g, b) - Math.min(r, g, b) <= 24;

async function open(gpu: GPU, width: number, height: number, scene: (app: App) => void) {
  const images = new Map<string, RgbaImage>();
  const files = {
    "cube.glb": await cubeGlb(),
    "gray.material.json": JSON.stringify({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [0.5, 0.5, 0.5, 1], metallicFactor: 0, roughnessFactor: 0.5 },
    }),
    "toon.material.json": JSON.stringify({
      shadingModel: "icicle.toon@1",
      params: {
        baseColorFactor: [0.3, 0.6, 0.9, 1],
        outlineWidthMode: "worldCoordinates",
        outlineWidthFactor: 0.04,
        outlineColorFactor: [0.6, 0.1, 0.1],
      },
    }),
  };
  const Scene = definePlugin({
    name: "acme",
    requires: [RenderPlugins, ToonPlugin],
    build: (app) => void app.add(AssetSourceKind, memoryAssetSource("acme.files", files)),
  });
  const app = createApp({
    plugins: [InspectionPlugin, ImportersPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu,
      writeImage: async (path, image) => void images.set(path, image),
    },
    configure: { "icicle.render": { width, height } },
  });
  await app.start();
  scene(app);
  await app.assets.settled();
  app.step(1 / 60);
  const client = createInspectionClient(serveInspection(app));
  const shot = async (mode: ViewMode) => {
    await client.call("render.set_view_mode", { mode });
    const { path } = await client.call("render.screenshot", {});
    return images.get(path) as RgbaImage;
  };
  return { app, client, shot };
}

const half = (angle: number) => [Math.sin(angle / 2), Math.cos(angle / 2)] as const;
const [sx, cx] = half(Math.PI / 6);
const [sy, cy] = half(Math.PI / 4);
/** Turned 45° about Y, then tilted 30° about X toward the camera, so three faces show. */
const turned: [number, number, number, number] = [sx * cy, cx * sy, sx * sy, cx * cy];

/**
 * A 96x64 window from 3 m down -Z: a turned gray PBR cube near on the left, centered at pixel
 * (27, 32), a turned toon cube 2 m farther on the right with a Hull Outline, centered at
 * (60, 32), and a flat floor below whose top faces +Y, under pixel (48, 60).
 */
export async function modeScene(gpu: GPU): Promise<ModeScene> {
  return open(gpu, 96, 64, ({ world, assets }) => {
    type Vec3 = [number, number, number];
    const cube = (
      material: string | undefined,
      translation: Vec3,
      scale: Vec3,
      rotation = turned,
    ) =>
      world.spawn(
        [
          MeshRenderer,
          {
            mesh: assets.load("icicle.mesh:cube.glb#mesh/Cube"),
            material: material ? assets.load(`icicle.material:${material}.material.json`) : 0,
          },
        ],
        [Transform, { translation, rotation, scale }],
      );
    cube("gray", [-0.8, 0, 0], [0.8, 0.8, 0.8]);
    cube("toon", [0.8, 0, -2], [0.8, 0.8, 0.8]);
    cube(undefined, [0, -1.2, 0], [3, 0.05, 3], [0, 0, 0, 1]);
    world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
      Transform,
      { translation: [0, 0, 3] },
    ]);
  });
}

/** The pixels of `image` with the color pixel (x, y) has in `mask`. */
function region(mask: RgbaImage, x: number, y: number, image: RgbaImage): number[][] {
  const key = pixel(mask, x, y).join();
  const out: number[][] = [];
  for (let i = 0; i < mask.width * mask.height; i++) {
    const [px, py] = [i % mask.width, Math.floor(i / mask.width)];
    if (pixel(mask, px, py).join() === key) out.push(pixel(image, px, py));
  }
  return out;
}

const luma = ([r = 0, g = 0, b = 0]: number[]) => 0.2126 * r + 0.7152 * g + 0.0722 * b;
const spread = (pixels: number[][]) =>
  Math.max(...pixels.map(luma)) - Math.min(...pixels.map(luma));

/**
 * Asserts what each mode of `modeScene` shows, those that differ from lit by more than their
 * output measured against the lit image; returns each mode's screenshot.
 */
export async function viewModeProperties({
  shot,
}: ModeScene): Promise<Partial<Record<ViewMode, RgbaImage>>> {
  const lit = await shot("lit");
  const instances = await shot("instances");
  const unlit = await shot("unlit");
  const lighting = await shot("lighting");
  const normals = await shot("normals");
  const depth = await shot("depth");
  const near = (x: number, y: number) => (image: RgbaImage) => region(instances, x, y, image);
  const [grayCube, toonCube] = [near(27, 32), near(60, 32)];

  // Instances: each instance its own color, the background black.
  expect(pixel(instances, 0, 0)).toEqual([0, 0, 0, 255]);
  expect(pixel(instances, 27, 32)).not.toEqual(pixel(instances, 60, 32));
  expect(pixel(instances, 27, 32)).not.toEqual(pixel(instances, 48, 60));
  expect(grayCube(instances).length).toBeGreaterThan(200);

  // Unlit: the gray cube's faces, lit and shaded alike, show one color.
  expect(spread(grayCube(lit))).toBeGreaterThan(20);
  expect(spread(grayCube(unlit))).toBeLessThanOrEqual(2);

  // Lighting Only: faces toward the sun brighter, and the blue toon cube gray.
  expect(spread(grayCube(lighting))).toBeGreaterThan(20);
  expect(toonCube(lit).every(gray)).toBe(false);
  expect(toonCube(lighting).every(gray)).toBe(true);

  // Normals: the floor's top, facing +Y, shows (128, 255, 128); the background black.
  const floor = pixel(normals, 48, 60);
  for (const [c, v] of [128, 255, 128].entries())
    expect(Math.abs((floor[c] ?? 0) - v)).toBeLessThanOrEqual(2);
  expect(pixel(normals, 0, 0)).toEqual([0, 0, 0, 255]);

  // Depth: the near gray cube brighter than the far toon cube, both gray; the background black.
  const [nearer, farther] = [pixel(depth, 27, 32), pixel(depth, 60, 32)];
  expect(gray(nearer) && gray(farther)).toBe(true);
  expect(luma(nearer)).toBeGreaterThan(luma(farther) + 4);
  expect(pixel(depth, 0, 0)).toEqual([0, 0, 0, 255]);

  return { lit, unlit, lighting, normals, depth, instances };
}

/** A 64x32 2D window: a green Sprite centered at pixel (16, 16) and a red one at (48, 16). */
export async function spriteScene(gpu: GPU): Promise<ModeScene> {
  return open(gpu, 64, 32, ({ world }) => {
    world.spawn(...camera2d({ clearColor: [0.02, 0.02, 0.05, 1] }));
    for (const [x, color] of [
      [-0.16, [0.2, 0.9, 0.3, 1]],
      [0.16, [0.9, 0.2, 0.3, 1]],
    ] as const) {
      world.spawn(
        [Sprite, { color: [...color], size: [0.12, 0.12] }],
        [Transform, { translation: [x, 0, 0] }],
        [Sorting, {}],
      );
    }
  });
}
