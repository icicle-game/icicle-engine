import { expect, test } from "vitest";
import { type CameraView, projectionMatrix } from "../extract/camera.ts";
import { project } from "../forward-plus/view-math.ts";
import { drawLibrary, shade } from "./draw.wesl.ts";
import { packView, viewLibrary, viewMatrices } from "./view-uniform.ts";

const lighting = {
  sunDirection: [0, 1, 0],
  sunColor: [3, 2, 1],
  sky: [0.25, 0.5, 0.75],
  ground: [0.125, 0.375, 0.625],
} as const;

// At (1, 2, 8), looking down -Z.
const view = {
  id: "main",
  viewport: [0, 0, 200, 100],
  projection: projectionMatrix(
    {
      kind: "perspective",
      fovY: Math.PI / 2,
      near: 1,
      far: 100,
      scaling: "pixelsPerUnit",
      pixelsPerUnit: 100,
      height: 10,
      matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
    },
    200,
    100,
  ),
  transform: [1, 0, 0, 1, 0, 1, 0, 2, 0, 0, 1, 8],
} as unknown as CameraView;
const shadow = { distance: 20, size: 100 };

/** The members of the struct the shader declares, each with the word its data starts at. */
function members(): Map<string, number> {
  const [declared = ""] = viewLibrary.modules["./lib.wesl"]?.match(/struct View \{[^}]*\}/) ?? [];
  const sizes: Record<string, number> = { mat4x4f: 16, vec4f: 4, vec4u: 4 };
  let at = 0;
  return new Map(
    [...declared.matchAll(/(\w+): (\w+)/g)].map(([, name, type]) => {
      const start = at;
      at += sizes[type as string] as number;
      return [name as string, start];
    }),
  );
}

test("a View's uniforms land where the shader's View struct reads them", () => {
  const matrices = viewMatrices(view, lighting.sunDirection, shadow);
  const words = packView(view, matrices, lighting, "wireframe", 1.5);
  const at = members();
  const read = (name: string, n = 4) => {
    const start = at.get(name) as number;
    return [...words.subarray(start, start + n)];
  };

  // 4 m ahead and 1 m to the right, with 90 degrees of view and twice as wide as high.
  const [x, y] = project(read("clip_from_world", 16), [2, 2, 4]);
  expect([x, y]).toEqual([expect.closeTo(0.125), expect.closeTo(0)]);
  expect(project(read("view_from_world", 16), [2, 2, 4])).toEqual([1, 0, -4]);
  expect(read("light_clip_from_world", 16)).toEqual([
    ...new Float32Array(matrices.cascade.clipFromWorld),
  ]);
  expect(read("camera")).toEqual([1, 2, 8, 1]);
  expect(read("sun_direction")).toEqual([0, 1, 0, 0]);
  expect(read("sun_color")).toEqual([3, 2, 1, 0]);
  expect(read("sky")).toEqual([0.25, 0.5, 0.75, 0]);
  expect(read("ground")).toEqual([0.125, 0.375, 0.625, 0]);
  const { texel, depthPerMeter } = matrices.cascade;
  expect(read("shadow")).toEqual([
    expect.closeTo(1.5 * texel, 6),
    expect.closeTo(texel * depthPerMeter, 6),
    0,
    0,
  ]);
  expect(new Uint32Array(words.buffer)[at.get("mode") as number]).toBe(3);
  expect(read("frame")).toEqual([1.5, 2, 1, 0]);
  expect(words.length).toBe(80);
});

test("jitter moves only what is drawn, not what is culled or shadowed", () => {
  const still = viewMatrices(view, lighting.sunDirection, shadow);
  const jittered = {
    ...view,
    jitteredProjection: view.projection.map((v, i) => (i === 8 ? v + 0.25 : v)),
    upscaling: { renderScale: 0.5 },
  } as unknown as CameraView;
  const matrices = viewMatrices(jittered, lighting.sunDirection, shadow);

  expect(matrices.clipFromWorld).not.toEqual(still.clipFromWorld);
  expect(matrices.cameraPlanes).toEqual(still.cameraPlanes);
  expect(matrices.cascade).toEqual(still.cascade);
  const words = packView(jittered, matrices, lighting, "lit", 0);
  expect(words[(members().get("frame") as number) + 2]).toBe(0.5);
});

test("cascade_shadow and lightmap shader helpers avoid copying full View or Instance structs by value", () => {
  const viewSrc = viewLibrary.modules["./lib.wesl"] ?? "";
  expect(viewSrc).toMatch(/fn cascade_shadow\([^)]*light_clip_from_world: mat4x4f/);
  expect(viewSrc).not.toMatch(/fn cascade_shadow\([^)]*:\s*View\b/);
  expect(viewSrc).toMatch(/return textureSampleCompareLevel\(map, compare, at, 0, [^;]+\);/);

  const lmSrc = drawLibrary([]).modules["./lightmap.wesl"] ?? "";
  expect(lmSrc).not.toMatch(/:\s*Instance\b/);
  expect(shade).not.toContain("apply_instance_lightmap(instances[input.instance]");
});
