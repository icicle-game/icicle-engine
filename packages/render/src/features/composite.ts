import type { Optional } from "@icicle-engine/core";
import {
  type GpuSession,
  type GraphTexture,
  rawShader,
  type ViewFeature,
} from "@icicle-engine/gpu";
import { cameraView } from "../extract/camera.ts";
import type { FrameInputs, PostProcessSettings } from "../extract/scene-lighting.ts";
import { invert } from "../forward-plus/view-math.ts";
import { fullscreenPass, fullscreenVertex } from "./fullscreen.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** A View's linear, premultiplied HDR color, the size of its viewport. */
    "icicle.sceneColor": GraphTexture;
  }
}

const basicShader = rawShader(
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

const bloomPrefilterShader = rawShader(
  "icicle.bloom.prefilter",
  /* wgsl */ `
struct BloomParams {
  threshold: f32,
  knee: f32,
  _pad0: f32,
  _pad1: f32,
}
@group(0) @binding(0) var<uniform> params: BloomParams;
@group(0) @binding(1) var src_tex: texture_2d<f32>;
@group(0) @binding(2) var lin_sampler: sampler;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let texel = 1.0 / vec2f(textureDimensions(src_tex));
  // 4-tap box prefilter to avoid firefly aliasing.
  let c = (
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-0.5, -0.5) * texel, 0.0).rgb +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( 0.5, -0.5) * texel, 0.0).rgb +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-0.5,  0.5) * texel, 0.0).rgb +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( 0.5,  0.5) * texel, 0.0).rgb
  ) * 0.25;
  let br = max(c.r, max(c.g, c.b));
  let knee = max(params.threshold * params.knee, 1e-4);
  let soft = clamp(br - params.threshold + knee, 0.0, 2.0 * knee);
  let contrib = max(br - params.threshold, (soft * soft) / (4.0 * knee)) / max(br, 1e-5);
  return vec4f(max(c * contrib, vec3f(0.0)), 1.0);
}
${fullscreenVertex}`,
);

const bloomDownsampleShader = rawShader(
  "icicle.bloom.downsample",
  /* wgsl */ `
@group(0) @binding(0) var src_tex: texture_2d<f32>;
@group(0) @binding(1) var lin_sampler: sampler;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let t = 1.0 / vec2f(textureDimensions(src_tex));
  let c =
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-1.0, -1.0) * t, 0.0).rgb * 0.25 +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( 1.0, -1.0) * t, 0.0).rgb * 0.25 +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-1.0,  1.0) * t, 0.0).rgb * 0.25 +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( 1.0,  1.0) * t, 0.0).rgb * 0.25;
  return vec4f(c, 1.0);
}
${fullscreenVertex}`,
);

const bloomUpsampleShader = rawShader(
  "icicle.bloom.upsample",
  /* wgsl */ `
@group(0) @binding(0) var src_tex: texture_2d<f32>;
@group(0) @binding(1) var lin_sampler: sampler;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let t = 1.0 / vec2f(textureDimensions(src_tex));
  // 9-tap tent filter.
  var sum = textureSampleLevel(src_tex, lin_sampler, in.uv, 0.0).rgb * 4.0;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-t.x, 0.0), 0.0).rgb * 2.0;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( t.x, 0.0), 0.0).rgb * 2.0;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(0.0, -t.y), 0.0).rgb * 2.0;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(0.0,  t.y), 0.0).rgb * 2.0;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-t.x, -t.y), 0.0).rgb;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( t.x, -t.y), 0.0).rgb;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-t.x,  t.y), 0.0).rgb;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( t.x,  t.y), 0.0).rgb;
  return vec4f(sum / 16.0, 1.0);
}
${fullscreenVertex}`,
);

const postCompositeShader = rawShader(
  "icicle.tonemap.post",
  /* wgsl */ `
override encode_srgb: bool;
override has_bloom: bool;
override has_depth: bool;

struct PostUniforms {
  inv_proj: mat4x4f,
  /** x: exposureScale (exp2(ev)), y: bloomIntensity, z: tonemapMode (0=none,1=pbrNeutral,2=aces,3=agx,4=reinhard), w: fogMode (0=none,1=linear,2=exp2) */
  tone_fog: vec4f,
  /** rgb: fogColor, w: fogStart */
  fog_color_start: vec4f,
  /** x: fogEnd, y: fogDensity, z: vignetteIntensity, w: vignetteSmoothness */
  fog_vig: vec4f,
}

@group(0) @binding(0) var<uniform> post: PostUniforms;
@group(0) @binding(1) var scene: texture_2d<f32>;
@group(0) @binding(2) var bloom_tex: texture_2d<f32>;
@group(0) @binding(3) var lin_sampler: sampler;
@group(0) @binding(4) var scene_depth: texture_depth_2d;

fn srgb(c: vec3f) -> vec3f {
  return select(1.055 * pow(c, vec3f(1.0 / 2.4)) - 0.055, 12.92 * c, c <= vec3f(0.0031308));
}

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

/** Narkowicz ACES Filmic approximation. */
fn aces_filmic(x: vec3f) -> vec3f {
  let a = 2.51;
  let b = 0.03;
  let c = 2.43;
  let d = 0.59;
  let e = 0.14;
  return clamp((x * (a * x + b)) / (x * (c * x + d) + e), vec3f(0.0), vec3f(1.0));
}

/** AgX-inspired filmlike contrast curve with highlight desaturation. */
fn agx_tonemap(val: vec3f) -> vec3f {
  let inset = mat3x3f(
    vec3f(0.84247906, 0.04232824, 0.04237565),
    vec3f(0.07843360, 0.87846864, 0.07843360),
    vec3f(0.07922375, 0.07916613, 0.87914297),
  );
  let outset = mat3x3f(
    vec3f(1.19687900, -0.05289685, -0.05297163),
    vec3f(-0.09802088, 1.15190313, -0.09804345),
    vec3f(-0.09902974, -0.09896118, 1.15107367),
  );
  var c = max(inset * max(val, vec3f(0.0)), vec3f(1e-6));
  c = clamp((log2(c) + 12.47393) / (4.026069 + 12.47393), vec3f(0.0), vec3f(1.0));
  let x2 = c * c;
  let x4 = x2 * x2;
  c = 15.5 * x4 * x2 - 40.14 * x4 * c + 31.96 * x4 - 6.868 * x2 * c + 0.4298 * x2 + 0.1191 * c - 0.00232;
  return clamp(outset * c, vec3f(0.0), vec3f(1.0));
}

fn reinhard_tonemap(x: vec3f) -> vec3f {
  let c = max(x, vec3f(0.0));
  return c / (1.0 + c);
}

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let dims = textureDimensions(scene);
  let px = min(vec2u(in.uv * vec2f(dims)), dims - vec2u(1u));
  let s = textureLoad(scene, px, 0);
  var rgb = s.rgb;

  // Distance fog on geometry pixels (depth > 0 in Reversed-Z).
  let fog_mode = u32(post.tone_fog.w + 0.5);
  if (has_depth && fog_mode > 0u) {
    let d_dims = textureDimensions(scene_depth);
    let d_px = min(vec2u(in.uv * vec2f(d_dims)), d_dims - vec2u(1u));
    let depth = textureLoad(scene_depth, d_px, 0);
    if (depth > 0.0) {
      let ndc = vec2f(in.uv.x * 2.0 - 1.0, 1.0 - in.uv.y * 2.0);
      let vp = post.inv_proj * vec4f(ndc, depth, 1.0);
      let dist = length(vp.xyz / vp.w);
      var factor = 0.0;
      if (fog_mode == 1u) {
        factor = saturate((dist - post.fog_color_start.w) / max(post.fog_vig.x - post.fog_color_start.w, 1e-4));
      } else {
        let fd = dist * post.fog_vig.y;
        factor = 1.0 - exp(-(fd * fd));
      }
      rgb = mix(rgb, post.fog_color_start.rgb, factor);
    }
  }

  // Additive bloom.
  if (has_bloom && post.tone_fog.y > 0.0) {
    rgb += textureSampleLevel(bloom_tex, lin_sampler, in.uv, 0.0).rgb * post.tone_fog.y;
  }

  // Exposure EV.
  rgb *= post.tone_fog.x;

  // Tonemapping.
  let tm = u32(post.tone_fog.z + 0.5);
  if (tm == 1u) {
    rgb = neutral(rgb);
  } else if (tm == 2u) {
    rgb = aces_filmic(rgb);
  } else if (tm == 3u) {
    rgb = agx_tonemap(rgb);
  } else if (tm == 4u) {
    rgb = reinhard_tonemap(rgb);
  }

  // Radial vignette.
  let vig_intensity = post.fog_vig.z;
  if (vig_intensity > 0.0) {
    let centered = (in.uv - vec2f(0.5)) * 2.0;
    let dist = length(centered);
    let smooth_v = max(post.fog_vig.w, 0.01);
    let vig = 1.0 - smoothstep(1.0 - smooth_v, 1.45, dist) * vig_intensity;
    rgb *= vig;
  }

  let c = clamp(vec4f(rgb, s.a), vec4f(0.0), vec4f(1.0));
  return vec4f(select(c.rgb, srgb(c.rgb), encode_srgb), c.a);
}
${fullscreenVertex}`,
);

const over: GPUBlendComponent = { srcFactor: "one", dstFactor: "one-minus-src-alpha" };
const additive: GPUBlendComponent = { srcFactor: "one", dstFactor: "one" };

const samplerBySession = new WeakMap<GpuSession, GPUSampler>();
function linearSampler(session: GpuSession): GPUSampler {
  let s = samplerBySession.get(session);
  if (!s) {
    s = session.device.createSampler({
      label: "icicle.post.linear",
      magFilter: "linear",
      minFilter: "linear",
      addressModeU: "clamp-to-edge",
      addressModeV: "clamp-to-edge",
    });
    samplerBySession.set(session, s);
  }
  return s;
}

const dummyDepthBySession = new WeakMap<GpuSession, GPUTexture>();
function dummyDepthTexture(session: GpuSession): GPUTexture {
  let t = dummyDepthBySession.get(session);
  if (!t) {
    t = session.createTexture({
      label: "icicle.post.dummyDepth",
      size: [1, 1],
      format: "depth32float",
      usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.RENDER_ATTACHMENT,
    });
    dummyDepthBySession.set(session, t);
  }
  return t;
}

function tonemapIndex(op: PostProcessSettings["tonemap"]): number {
  switch (op) {
    case "pbrNeutral":
      return 1;
    case "aces":
      return 2;
    case "agx":
      return 3;
    case "reinhard":
      return 4;
    default:
      return 0;
  }
}

/**
 * `icicle.tonemap`: tonemaps a View's `icicle.sceneColor` and composites it, premultiplied, over the
 * View's target inside its viewport. When no `PostProcess` entity is active, runs the single-pass
 * tonemap fast-path (`none` or `pbrNeutral`); when `PostProcess` is active, runs Bloom, Distance
 * Fog, Exposure, ACES/AgX/Reinhard/pbrNeutral/none Tonemapping, and Vignette.
 */
export function compositeFeature(session: GpuSession, frame?: Optional<FrameInputs>): ViewFeature {
  return {
    id: "icicle.tonemap",
    setup(graph, context) {
      const view = cameraView(context);
      const scene =
        graph.tryPublished("icicle.upscaledColor") ?? graph.published("icicle.sceneColor");
      const { format } = view.target;
      const post = frame?.postProcess;

      // Fast-path: identical to the baseline 1-pass tonemap when no PostProcess entity exists.
      if (!post) {
        const neutral = context.options.tonemap === "pbrNeutral";
        fullscreenPass(graph, session, {
          name: "composite",
          key: `icicle.tonemap/${format}/${neutral}`,
          shader: () => basicShader,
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
        return;
      }

      const sampler = linearSampler(session);
      const vw = view.renderSize ? view.renderSize[0] : view.viewport[2];
      const vh = view.renderSize ? view.renderSize[1] : view.viewport[3];
      const wantBloom = post.bloomEnabled && post.bloomIntensity > 0 && vw >= 4 && vh >= 4;
      let bloomOutput: GraphTexture = scene;

      if (wantBloom) {
        // 4-level downsample + 3-level additive tent upsample pyramid.
        const mips: GraphTexture[] = [];
        let w = Math.max(1, Math.floor(vw / 2));
        let h = Math.max(1, Math.floor(vh / 2));
        const levels = 4;
        for (let i = 0; i < levels; i++) {
          mips.push(
            graph.createTexture(`icicle.bloom.mip${i}`, {
              format: "rgba16float",
              size: [w, h],
            }),
          );
          w = Math.max(1, Math.floor(w / 2));
          h = Math.max(1, Math.floor(h / 2));
        }

        const prefilterParams = graph.uploadBuffer(
          "icicle.bloom.params",
          new Float32Array([post.bloomThreshold, post.bloomKnee, 0, 0]),
        );
        const mip0 = mips[0] as GraphTexture;
        fullscreenPass(graph, session, {
          name: "bloom_prefilter",
          key: "icicle.bloom.prefilter",
          shader: () => bloomPrefilterShader,
          fragment: { targets: [{ format: "rgba16float" }] },
          color: [mip0],
          bindings: {
            0: [prefilterParams, "uniform"],
            1: [scene, "sampled"],
            2: sampler,
          },
        });

        for (let i = 1; i < levels; i++) {
          const dst = mips[i] as GraphTexture;
          const src = mips[i - 1] as GraphTexture;
          fullscreenPass(graph, session, {
            name: `bloom_down_${i}`,
            key: "icicle.bloom.downsample",
            shader: () => bloomDownsampleShader,
            fragment: { targets: [{ format: "rgba16float" }] },
            color: [dst],
            bindings: {
              0: [src, "sampled"],
              1: sampler,
            },
          });
        }

        for (let i = levels - 1; i >= 1; i--) {
          const dst = mips[i - 1] as GraphTexture;
          const src = mips[i] as GraphTexture;
          fullscreenPass(graph, session, {
            name: `bloom_up_${i - 1}`,
            key: "icicle.bloom.upsample",
            shader: () => bloomUpsampleShader,
            fragment: {
              targets: [
                {
                  format: "rgba16float",
                  blend: { color: additive, alpha: additive },
                },
              ],
            },
            color: [dst],
            bindings: {
              0: [src, "sampled"],
              1: sampler,
            },
          });
        }

        bloomOutput = mip0;
      }

      const publishedDepth = graph.tryPublished("icicle.sceneDepth");
      const hasDepth = publishedDepth !== undefined;
      const depthTex =
        publishedDepth ?? graph.importTexture("icicle.post.dummyDepth", dummyDepthTexture(session));

      const invProj =
        view.projection.length === 16
          ? invert(view.projection)
          : [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
      const fogModeNum = post.fogMode === "linear" ? 1 : post.fogMode === "exp2" ? 2 : 0;
      const postData = new Float32Array(28);
      postData.set(invProj, 0);
      postData.set(
        [
          2 ** post.exposure,
          wantBloom ? post.bloomIntensity : 0,
          tonemapIndex(post.tonemap),
          fogModeNum,
        ],
        16,
      );
      postData.set([post.fogColor[0], post.fogColor[1], post.fogColor[2], post.fogStart], 20);
      postData.set(
        [post.fogEnd, post.fogDensity, post.vignetteIntensity, post.vignetteSmoothness],
        24,
      );
      const postUniforms = graph.uploadBuffer("icicle.post.uniforms", postData);

      fullscreenPass(graph, session, {
        name: "composite",
        key: `icicle.tonemap.post/${format}/${wantBloom}/${hasDepth}`,
        shader: () => postCompositeShader,
        fragment: {
          targets: [{ format, blend: { color: over, alpha: over } }],
          constants: {
            encode_srgb: format.endsWith("-srgb") ? 0 : 1,
            has_bloom: Number(wantBloom),
            has_depth: Number(hasDepth),
          },
        },
        color: [context.target],
        viewport: view.viewport,
        bindings: {
          0: [postUniforms, "uniform"],
          1: [scene, "sampled"],
          2: [bloomOutput, "sampled"],
          3: sampler,
          4: [depthTex, "sampled"],
        },
      });
    },
  };
}
