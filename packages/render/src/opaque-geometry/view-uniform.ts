import type { CameraView } from "../extract/camera.ts";
import type { Lighting } from "../extract/scene-lighting.ts";
import {
  type Cascade,
  fitCascade,
  fromAffine,
  frustumPlanes,
  invert,
  multiply,
} from "../forward-plus/view-math.ts";
import { type ViewMode, viewModes } from "../protocol.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";

const words = { mat4x4f: 16, vec4f: 4, vec4u: 4 } as const;

/** A View's uniforms in order, each a whole number of vec4s, so nothing pads them. */
const layout = {
  /** Jittered, when the View is. */
  clip_from_world: "mat4x4f",
  view_from_world: "mat4x4f",
  light_clip_from_world: "mat4x4f",
  camera: "vec4f",
  /** Toward the sun. */
  sun_direction: "vec4f",
  sun_color: "vec4f",
  sky: "vec4f",
  ground: "vec4f",
  /** x: normal offset in meters, y: depth bias, z: 1 when shadow sampling is disabled. */
  shadow: "vec4f",
  /** x: View Mode. */
  mode: "vec4u",
  /** x: icicle::frame::time, y: viewport width over height, z: texture gradient scale (renderScale). */
  frame: "vec4f",
} as const satisfies Record<string, keyof typeof words>;

const viewWords = Object.values(layout).reduce((n, type) => n + words[type], 0);

/** The bytes of a View's uniforms. */
export const viewBytes: number = 4 * viewWords;

/** `View`, a View's uniforms as `packView` packs them, and `cascade_shadow` under its sun. */
export const viewLibrary: ShaderLibrary = {
  name: "icicle_view",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": /* wgsl */ `
struct View {
${Object.entries(layout)
  .map(([name, type]) => `  ${name}: ${type},`)
  .join("\n")}
}

/** How much sun reaches \`world\`: 1 outside the cascade, filtered by the hardware compare otherwise. */
fn cascade_shadow(
  light_clip_from_world: mat4x4f,
  shadow: vec4f,
  map: texture_depth_2d_array,
  compare: sampler_comparison,
  world: vec3f,
  n: vec3f,
) -> f32 {
  if (shadow.z > 0.5) { return 1.0; }
  let p = light_clip_from_world * vec4f(world + n * shadow.x, 1.0);
  let at = p.xy * vec2f(0.5, -0.5) + 0.5;
  if (any(at < vec2f(0.0)) || any(at > vec2f(1.0)) || p.z < 0.0 || p.z > 1.0) { return 1.0; }
  return textureSampleCompareLevel(map, compare, at, 0, p.z + shadow.y);
}
`,
  },
};

export interface ViewMatrices {
  readonly viewFromWorld: readonly number[];
  /** Jittered, when the View is; everything below is not. */
  readonly clipFromWorld: readonly number[];
  readonly cameraPlanes: readonly number[];
  /** The sun's shadow cascade. */
  readonly cascade: Cascade;
  readonly shadowPlanes: readonly number[];
}

/** What a View is drawn, culled and shadowed with; its cascade reaches `distance` meters and has `size` texels a side. */
export function viewMatrices(
  view: CameraView,
  sunDirection: Lighting["sunDirection"],
  { distance, size }: { readonly distance: number; readonly size: number },
): ViewMatrices {
  const viewFromWorld = invert(fromAffine(view.transform));
  const unjittered = multiply(view.projection, viewFromWorld);
  const cascade = fitCascade(unjittered, sunDirection, { distance, casters: distance, size });
  return {
    viewFromWorld,
    clipFromWorld: view.jitteredProjection
      ? multiply(view.jitteredProjection, viewFromWorld)
      : unjittered,
    cameraPlanes: frustumPlanes(unjittered),
    cascade,
    shadowPlanes: frustumPlanes(cascade.clipFromWorld),
  };
}

/** A View's uniforms as the shader's `View` reads them. */
export function packView(
  view: CameraView,
  { viewFromWorld, clipFromWorld, cascade }: ViewMatrices,
  { sunDirection, sunColor, sky, ground }: Lighting,
  mode: ViewMode,
  time: number,
  skipShadow = false,
): Float32Array<ArrayBuffer> {
  const values: Record<keyof typeof layout, readonly number[]> = {
    clip_from_world: clipFromWorld,
    view_from_world: viewFromWorld,
    light_clip_from_world: cascade.clipFromWorld,
    camera: [...[3, 7, 11].map((i) => view.transform[i] as number), 1],
    sun_direction: sunDirection,
    sun_color: sunColor,
    sky,
    ground,
    shadow: [1.5 * cascade.texel, cascade.texel * cascade.depthPerMeter, skipShadow ? 1 : 0],
    mode: [viewModes.indexOf(mode)],
    frame: [
      time,
      view.viewport[2] / view.viewport[3],
      view.upscaling ? view.upscaling.renderScale : 1,
    ],
  };
  const packed = new Float32Array(viewWords);
  const uints = new Uint32Array(packed.buffer);
  let at = 0;
  for (const [name, type] of Object.entries(layout)) {
    (type === "vec4u" ? uints : packed).set(values[name as keyof typeof layout], at);
    at += words[type];
  }
  return packed;
}
