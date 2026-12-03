import {
  type Component,
  type ComponentValue,
  createField,
  defineComponent,
  definePlugin,
  defineSystem,
  Extract,
  enumOf,
  type Field,
  f32,
  GlobalTransform,
  type Optional,
  type PlacedSystem,
  type Plugin,
  query,
  read,
  Transform,
  TransformPlugin,
  type Tuple,
  vec3f,
  type World,
  world as worldParam,
} from "@icicle-engine/core";
import { RenderPlugin } from "./render-plugin.ts";
import {
  defaultLighting,
  EMPTY_LIGHTS_BUFFER,
  ExtractedLighting,
  type ExtractedLightingData,
  type FogMode,
  type Lighting,
  type PostProcessSettings,
  SceneLighting,
  type SkyMode,
  type SkySettings,
  type TonemapOperator,
} from "./scene-lighting.ts";
import { drawn, InheritedVisibility, RenderHidden, VisibilityPlugin } from "./visibility.ts";

const boolField = (fallback: boolean): Field<boolean> =>
  createField<boolean>({
    size: 4,
    align: 4,
    json: { type: "boolean", default: fallback },
    read: (words, at) => words.u32[at] !== 0,
    write: (words, at, value) => {
      words.u32[at] = value ? 1 : 0;
    },
  }).default(fallback);

type Rgb = readonly [number, number, number];
type Vec3Field = Field<Tuple<number, 3>>;

/** Maximum number of dynamic lights packed into the GPU `LightBuffer` per frame. */
export const MAX_DYNAMIC_LIGHTS = 256;

/** Light kinds packed into `GpuLight.dir_kind.w`. */
export const GPU_LIGHT_DIRECTIONAL = 0;
export const GPU_LIGHT_POINT = 1;
export const GPU_LIGHT_SPOT = 2;

/** Directional sun or moon light; emits along local `-Z` (`Transform`). */
export const DirectionalLight: Component<{
  readonly color: Vec3Field;
  readonly intensity: Field<number>;
  readonly castShadows: Field<boolean>;
  readonly shadowDistance: Field<number>;
}> = defineComponent(
  "icicle.DirectionalLight",
  {
    color: vec3f.color().default([1, 1, 1]).animatable(),
    intensity: f32.default(3).bounds({ min: 0, max: 1000 }).animatable(),
    castShadows: boolField(true),
    shadowDistance: f32.default(50).bounds({ min: 1, max: 500 }),
  },
  { requires: [Transform, InheritedVisibility] },
);
export type DirectionalLight = ComponentValue<typeof DirectionalLight>;

/** Omnidirectional point light with inverse-square range falloff. */
export const PointLight: Component<{
  readonly color: Vec3Field;
  readonly intensity: Field<number>;
  readonly range: Field<number>;
}> = defineComponent(
  "icicle.PointLight",
  {
    color: vec3f.color().default([1, 1, 1]).animatable(),
    intensity: f32.default(10).bounds({ min: 0, max: 10000 }).animatable(),
    range: f32.default(10).bounds({ min: 0.01, max: 1000 }).animatable(),
  },
  { requires: [Transform, InheritedVisibility] },
);
export type PointLight = ComponentValue<typeof PointLight>;

/** Cone spot light emitting along local `-Z` with inner/outer penumbra angles (radians). */
export const SpotLight: Component<{
  readonly color: Vec3Field;
  readonly intensity: Field<number>;
  readonly range: Field<number>;
  readonly innerAngle: Field<number>;
  readonly outerAngle: Field<number>;
}> = defineComponent(
  "icicle.SpotLight",
  {
    color: vec3f.color().default([1, 1, 1]).animatable(),
    intensity: f32.default(20).bounds({ min: 0, max: 10000 }).animatable(),
    range: f32.default(15).bounds({ min: 0.01, max: 1000 }).animatable(),
    innerAngle: f32.default(0.35).bounds({ min: 0, max: 1.55 }).animatable(),
    outerAngle: f32.default(0.55).bounds({ min: 0.01, max: 1.56 }).animatable(),
  },
  { requires: [Transform, InheritedVisibility] },
);
export type SpotLight = ComponentValue<typeof SpotLight>;

/** Procedural or gradient sky background and hemisphere ambient environment. */
export const SkyEnvironment: Component<{
  readonly mode: Field<SkyMode>;
  readonly zenithColor: Vec3Field;
  readonly horizonColor: Vec3Field;
  readonly groundColor: Vec3Field;
  readonly sunDiscSize: Field<number>;
  readonly sunDiscIntensity: Field<number>;
  readonly ambientIntensity: Field<number>;
}> = defineComponent(
  "icicle.SkyEnvironment",
  {
    mode: enumOf("procedural", "gradient", "solid"),
    zenithColor: vec3f.color().default([0.16, 0.34, 0.72]).animatable(),
    horizonColor: vec3f.color().default([0.62, 0.76, 0.92]).animatable(),
    groundColor: vec3f.color().default([0.14, 0.12, 0.1]).animatable(),
    sunDiscSize: f32.default(0.02).bounds({ min: 0, max: 0.5 }).animatable(),
    sunDiscIntensity: f32.default(20).bounds({ min: 0, max: 200 }).animatable(),
    ambientIntensity: f32.default(1).bounds({ min: 0, max: 10 }).animatable(),
  },
  { requires: [InheritedVisibility] },
);
export type SkyEnvironment = ComponentValue<typeof SkyEnvironment>;

/** Scene HDR post-processing stack: Bloom, Distance Fog, Exposure, Tonemapping, and Vignette. */
export const PostProcess: Component<{
  readonly tonemap: Field<TonemapOperator>;
  readonly exposure: Field<number>;
  readonly bloomEnabled: Field<boolean>;
  readonly bloomThreshold: Field<number>;
  readonly bloomIntensity: Field<number>;
  readonly bloomKnee: Field<number>;
  readonly fogMode: Field<FogMode>;
  readonly fogColor: Vec3Field;
  readonly fogStart: Field<number>;
  readonly fogEnd: Field<number>;
  readonly fogDensity: Field<number>;
  readonly vignetteIntensity: Field<number>;
  readonly vignetteSmoothness: Field<number>;
}> = defineComponent(
  "icicle.PostProcess",
  {
    tonemap: enumOf("pbrNeutral", "aces", "agx", "reinhard", "none"),
    exposure: f32.default(0).bounds({ min: -10, max: 10 }).animatable(),
    bloomEnabled: boolField(false),
    bloomThreshold: f32.default(1.0).bounds({ min: 0, max: 10 }).animatable(),
    bloomIntensity: f32.default(0.35).bounds({ min: 0, max: 4 }).animatable(),
    bloomKnee: f32.default(0.5).bounds({ min: 0, max: 1 }),
    fogMode: enumOf("none", "linear", "exp2"),
    fogColor: vec3f.color().default([0.62, 0.74, 0.88]).animatable(),
    fogStart: f32.default(20).bounds({ min: 0, max: 5000 }),
    fogEnd: f32.default(120).bounds({ min: 0.1, max: 10000 }),
    fogDensity: f32.default(0.015).bounds({ min: 0, max: 1 }),
    vignetteIntensity: f32.default(0).bounds({ min: 0, max: 1 }).animatable(),
    vignetteSmoothness: f32.default(0.5).bounds({ min: 0.01, max: 1 }),
  },
  { requires: [InheritedVisibility] },
);
export type PostProcess = ComponentValue<typeof PostProcess>;

/** A single packed dynamic light ready for GPU upload. */
export interface PackedLight {
  readonly kind: 0 | 1 | 2;
  readonly position: Rgb;
  readonly range: number;
  readonly direction: Rgb;
  readonly color: Rgb;
  readonly cosInner: number;
  readonly cosOuter: number;
}

export { EMPTY_LIGHTS_BUFFER };

/**
 * Packs up to `MAX_DYNAMIC_LIGHTS` lights into the GPU `LightBuffer` layout:
 * - Header (16 bytes): `u32 count, 0, 0, 0`
 * - `max(1, count)` entries of 64 bytes (`4 * vec4f`):
 *   - `pos_range: vec4f` (xyz = world position, w = range)
 *   - `dir_kind: vec4f` (xyz = normalized direction, w = kind 0/1/2)
 *   - `color_inner: vec4f` (rgb = linear color * intensity, w = cos(innerAngle))
 *   - `spot_outer: vec4f` (x = cos(outerAngle), yzw = 0)
 */
export function packLightBuffer(lights: readonly PackedLight[]): ArrayBuffer {
  const count = Math.min(lights.length, MAX_DYNAMIC_LIGHTS);
  const slots = Math.max(1, count);
  const buffer = new ArrayBuffer(16 + slots * 64);
  const u32 = new Uint32Array(buffer, 0, 4);
  u32[0] = count;
  const f32View = new Float32Array(buffer, 16);
  for (let i = 0; i < count; i++) {
    const l = lights[i] as PackedLight;
    const base = i * 16;
    f32View[base + 0] = l.position[0];
    f32View[base + 1] = l.position[1];
    f32View[base + 2] = l.position[2];
    f32View[base + 3] = l.range;
    f32View[base + 4] = l.direction[0];
    f32View[base + 5] = l.direction[1];
    f32View[base + 6] = l.direction[2];
    f32View[base + 7] = l.kind;
    f32View[base + 8] = l.color[0];
    f32View[base + 9] = l.color[1];
    f32View[base + 10] = l.color[2];
    f32View[base + 11] = l.cosInner;
    f32View[base + 12] = l.cosOuter;
  }
  return buffer;
}

function normalize3(x: number, y: number, z: number, fallback: Rgb): Rgb {
  const len = Math.hypot(x, y, z);
  if (len < 1e-6) return fallback;
  return [x / len, y / len, z / len];
}

function buffersEqual(a: ArrayBuffer, b: ArrayBuffer): boolean {
  if (a.byteLength !== b.byteLength) return false;
  const ua = new Uint32Array(a);
  const ub = new Uint32Array(b);
  for (let i = 0; i < ua.length; i++) {
    if (ua[i] !== ub[i]) return false;
  }
  return true;
}

/** Extracts scene lights, sky, and post-processing into `ExtractedLighting` deterministically. */
export function extractLightingFromWorld(
  world: World,
  previous?: Optional<ExtractedLightingData>,
): ExtractedLightingData {
  const base: Lighting = world.resource(SceneLighting) ?? defaultLighting;
  const hidden = world.resource(RenderHidden);

  // 1. Directional lights (sorted by ascending entity id for determinism).
  const dirEntries: Array<{
    readonly entity: number;
    readonly color: Rgb;
    readonly intensity: number;
    readonly castShadows: boolean;
    readonly shadowDistance: number;
    readonly toward: Rgb;
  }> = [];
  world
    .query(query([read(DirectionalLight), read(GlobalTransform), read(InheritedVisibility)]))
    .forEach((light, gt, vis, entity) => {
      if (!drawn(vis, hidden, entity)) return;
      const m = gt.matrix;
      // Local -Z is emission direction, so +Z column points toward the light.
      const toward = normalize3(m[2] ?? 0, m[6] ?? 1, m[10] ?? 0, [0, 1, 0]);
      dirEntries.push({
        entity,
        color: [light.color[0], light.color[1], light.color[2]],
        intensity: light.intensity,
        castShadows: light.castShadows,
        shadowDistance: light.shadowDistance,
        toward,
      });
    });
  dirEntries.sort((a, b) => a.entity - b.entity);

  // 2. Sky environment (first visible entity in ascending entity id order).
  let skyEntity = Number.POSITIVE_INFINITY;
  let sky: Optional<SkySettings>;
  world
    .query(query([read(SkyEnvironment), read(InheritedVisibility)]))
    .forEach((s, vis, entity) => {
      if (!drawn(vis, hidden, entity)) return;
      if (entity < skyEntity) {
        skyEntity = entity;
        sky = {
          mode: s.mode,
          zenithColor: [s.zenithColor[0], s.zenithColor[1], s.zenithColor[2]],
          horizonColor: [s.horizonColor[0], s.horizonColor[1], s.horizonColor[2]],
          groundColor: [s.groundColor[0], s.groundColor[1], s.groundColor[2]],
          sunDiscSize: s.sunDiscSize,
          sunDiscIntensity: s.sunDiscIntensity,
          ambientIntensity: s.ambientIntensity,
        };
      }
    });

  // 3. Post-process settings (first visible entity in ascending entity id order).
  let postEntity = Number.POSITIVE_INFINITY;
  let postProcess: Optional<PostProcessSettings>;
  world.query(query([read(PostProcess), read(InheritedVisibility)])).forEach((p, vis, entity) => {
    if (!drawn(vis, hidden, entity)) return;
    if (entity < postEntity) {
      postEntity = entity;
      postProcess = {
        tonemap: p.tonemap,
        exposure: p.exposure,
        bloomEnabled: p.bloomEnabled,
        bloomThreshold: p.bloomThreshold,
        bloomIntensity: p.bloomIntensity,
        bloomKnee: p.bloomKnee,
        fogMode: p.fogMode,
        fogColor: [p.fogColor[0], p.fogColor[1], p.fogColor[2]],
        fogStart: p.fogStart,
        fogEnd: p.fogEnd,
        fogDensity: p.fogDensity,
        vignetteIntensity: p.vignetteIntensity,
        vignetteSmoothness: p.vignetteSmoothness,
      };
    }
  });

  // 4. Primary sun & hemisphere lighting.
  let sunDirection: Rgb = base.sunDirection;
  let sunColor: Rgb = base.sunColor;
  let castShadows = true;
  let shadowDistance: Optional<number>;
  const primary = dirEntries[0];
  if (primary) {
    sunDirection = primary.toward;
    sunColor = [
      primary.color[0] * primary.intensity,
      primary.color[1] * primary.intensity,
      primary.color[2] * primary.intensity,
    ];
    castShadows = primary.castShadows;
    shadowDistance = primary.shadowDistance;
  }

  let skyAmbient: Rgb = base.sky;
  let groundAmbient: Rgb = base.ground;
  if (sky) {
    const a = sky.ambientIntensity;
    // Blend zenith and horizon for hemisphere sky ambient.
    skyAmbient = [
      (sky.zenithColor[0] * 0.5 + sky.horizonColor[0] * 0.5) * a,
      (sky.zenithColor[1] * 0.5 + sky.horizonColor[1] * 0.5) * a,
      (sky.zenithColor[2] * 0.5 + sky.horizonColor[2] * 0.5) * a,
    ];
    groundAmbient = [sky.groundColor[0] * a, sky.groundColor[1] * a, sky.groundColor[2] * a];
  }

  // 5. Dynamic lights (extra directional lights + point lights + spot lights).
  const dynamicEntries: Array<{ readonly entity: number; readonly packed: PackedLight }> = [];
  for (let i = 1; i < dirEntries.length; i++) {
    const d = dirEntries[i];
    if (!d) continue;
    dynamicEntries.push({
      entity: d.entity,
      packed: {
        kind: GPU_LIGHT_DIRECTIONAL,
        position: [0, 0, 0],
        range: 0,
        direction: d.toward,
        color: [d.color[0] * d.intensity, d.color[1] * d.intensity, d.color[2] * d.intensity],
        cosInner: 1,
        cosOuter: 1,
      },
    });
  }

  world
    .query(query([read(PointLight), read(GlobalTransform), read(InheritedVisibility)]))
    .forEach((light, gt, vis, entity) => {
      if (!drawn(vis, hidden, entity)) return;
      if (light.intensity <= 0 || light.range <= 0) return;
      const m = gt.matrix;
      dynamicEntries.push({
        entity,
        packed: {
          kind: GPU_LIGHT_POINT,
          position: [m[3] ?? 0, m[7] ?? 0, m[11] ?? 0],
          range: light.range,
          direction: [0, -1, 0],
          color: [
            light.color[0] * light.intensity,
            light.color[1] * light.intensity,
            light.color[2] * light.intensity,
          ],
          cosInner: 1,
          cosOuter: 1,
        },
      });
    });

  world
    .query(query([read(SpotLight), read(GlobalTransform), read(InheritedVisibility)]))
    .forEach((light, gt, vis, entity) => {
      if (!drawn(vis, hidden, entity)) return;
      if (light.intensity <= 0 || light.range <= 0) return;
      const m = gt.matrix;
      // Spot light emits along local -Z.
      const emitDir = normalize3(-(m[2] ?? 0), -(m[6] ?? 0), -(m[10] ?? 1), [0, -1, 0]);
      const inner = Math.min(light.innerAngle, light.outerAngle);
      const outer = Math.max(light.outerAngle, inner + 1e-4);
      dynamicEntries.push({
        entity,
        packed: {
          kind: GPU_LIGHT_SPOT,
          position: [m[3] ?? 0, m[7] ?? 0, m[11] ?? 0],
          range: light.range,
          direction: emitDir,
          color: [
            light.color[0] * light.intensity,
            light.color[1] * light.intensity,
            light.color[2] * light.intensity,
          ],
          cosInner: Math.cos(inner),
          cosOuter: Math.cos(outer),
        },
      });
    });

  dynamicEntries.sort((a, b) => a.entity - b.entity);
  const packedLights = dynamicEntries.slice(0, MAX_DYNAMIC_LIGHTS).map((e) => e.packed);
  let lightBuffer = packedLights.length > 0 ? packLightBuffer(packedLights) : EMPTY_LIGHTS_BUFFER;
  if (previous && lightBuffer !== previous.lights && buffersEqual(lightBuffer, previous.lights)) {
    lightBuffer = previous.lights;
  }

  return {
    lighting: { sunDirection, sunColor, sky: skyAmbient, ground: groundAmbient },
    overridesLighting: primary !== undefined || sky !== undefined,
    lights: lightBuffer,
    lightCount: packedLights.length,
    castShadows,
    ...(shadowDistance !== undefined && { shadowDistance }),
    ...(sky !== undefined && { sky }),
    ...(postProcess !== undefined && { postProcess }),
  };
}

export const extractLighting: PlacedSystem = defineSystem({
  id: "icicle.lighting.extract",
  on: Extract,
  pinned: true,
  params: { world: worldParam() },
  run({ world }) {
    const previous = world.resource(ExtractedLighting);
    world.insertResource(ExtractedLighting, extractLightingFromWorld(world, previous));
  },
});

/**
 * Registers multi-light Components (`DirectionalLight`, `PointLight`, `SpotLight`),
 * `SkyEnvironment`, `PostProcess`, and the `extractLighting` System.
 */
export const LightingPlugin: Plugin = definePlugin({
  name: "icicle.lighting",
  requires: [TransformPlugin, VisibilityPlugin, RenderPlugin],
  register: [DirectionalLight, PointLight, SpotLight, SkyEnvironment, PostProcess, extractLighting],
  async start({ world }) {
    world.insertResource(ExtractedLighting, extractLightingFromWorld(world));
  },
});
