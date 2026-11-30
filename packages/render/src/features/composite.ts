import {
  type GpuSession,
  type GraphTexture,
  rawShader,
  type ViewFeature,
} from "@icicle-engine/gpu";
import { cameraView } from "../extract/camera.ts";
import { fullscreenPass, fullscreenVertex } from "./fullscreen.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** A View's linear, premultiplied HDR color, the size of its viewport. */
    "icicle.sceneColor": GraphTexture;
  }
}

const shader = rawShader(
  "icicle.tonemap",
  /* wgsl */ `
override encode_srgb: bool;
override pbr_neutral: bool;

@group(0) @binding(0) var scene: texture_2d<f32>;

fn srgb(c: vec3f) -> vec3f {
  return select(1.055 * pow(c, vec3f(1.0 / 2.4)) - 0.055, 12.92 * c, c <= vec3f(0.0031308));
}

/** Khronos PBR Neutral: keeps hue and leaves colors below 0.76 nearly as they are. */
fn neutral(color: vec3f) -> vec3f {
  let x = min(color.r, min(color.g, color.b));
  var c = color - select(0.04, x - 6.25 * x * x, x < 0.08);
  let peak = max(c.r, max(c.g, c.b));
  let start = 0.76;
  if (peak < start) { return c; }
  let d = 1.0 - start;
  let top = 1.0 - d * d / (peak + d - start);
  c *= top / peak;
  return mix(c, vec3f(top), 1.0 - 1.0 / (0.15 * (peak - top) + 1.0));
}

// The operator, then clamp and encode. Encoding the premultiplied color keeps additive light,
// whose alpha is 0, visible.
@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let s = textureLoad(scene, vec2u(in.uv * vec2f(textureDimensions(scene))), 0);
  let c = clamp(select(s, vec4f(neutral(s.rgb), s.a), pbr_neutral), vec4f(0.0), vec4f(1.0));
  return vec4f(select(c.rgb, srgb(c.rgb), encode_srgb), c.a);
}
${fullscreenVertex}`,
);
const over: GPUBlendComponent = { srcFactor: "one", dstFactor: "one-minus-src-alpha" };

/**
 * `icicle.tonemap`: tonemaps a View's `icicle.sceneColor` and composites it, premultiplied, over the
 * View's target inside its viewport. The Render Path's `tonemap` option picks the operator: `none`
 * (clamp) by default, or `pbrNeutral` (Khronos PBR Neutral). An sRGB target encodes by itself.
 */
export function compositeFeature(session: GpuSession): ViewFeature {
  return {
    id: "icicle.tonemap",
    setup(graph, context) {
      const view = cameraView(context);
      const scene =
        graph.tryPublished("icicle.upscaledColor") ?? graph.published("icicle.sceneColor");
      const { format } = view.target;
      const neutral = context.options.tonemap === "pbrNeutral";
      fullscreenPass(graph, session, {
        name: "composite",
        key: `icicle.tonemap/${format}/${neutral}`,
        shader: () => shader,
        fragment: {
          targets: [{ format, blend: { color: over, alpha: over } }],
          constants: {
            encode_srgb: format.endsWith("-srgb") ? 0 : 1,
            pbr_neutral: Number(neutral),
          },
        },
        color: [context.target],
        viewport: view.viewport,
        bindings: { 0: [scene, "sampled"] },
      });
    },
  };
}
