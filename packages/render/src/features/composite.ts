import type { GpuSession, GraphTexture, ShaderSource, ViewFeature } from "@icicle-engine/gpu";
import type { CameraView } from "../extract/camera.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** A View's linear, premultiplied HDR color, the size of its viewport. */
    "icicle.sceneColor": GraphTexture;
  }
}

const code = /* wgsl */ `
override encode_srgb: bool;

struct Out { @builtin(position) position: vec4f, @location(0) uv: vec2f }

@vertex fn vs(@builtin(vertex_index) v: u32) -> Out {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return Out(vec4f(p, 0.0, 1.0), vec2f(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5));
}

@group(0) @binding(0) var scene: texture_2d<f32>;

fn srgb(c: vec3f) -> vec3f {
  return select(1.055 * pow(c, vec3f(1.0 / 2.4)) - 0.055, 12.92 * c, c <= vec3f(0.0031308));
}

// The none operator: clamp, then encode. Encoding the premultiplied color keeps additive light,
// whose alpha is 0, visible.
@fragment fn fs(in: Out) -> @location(0) vec4f {
  let c = clamp(textureLoad(scene, vec2u(in.uv * vec2f(textureDimensions(scene))), 0), vec4f(0.0), vec4f(1.0));
  return vec4f(select(c.rgb, srgb(c.rgb), encode_srgb), c.a);
}
`;
const shader: ShaderSource = {
  code,
  locate: (offset) => {
    const before = code.slice(0, offset);
    return {
      module: "icicle.tonemap",
      line: before.split("\n").length,
      column: offset - before.lastIndexOf("\n"),
    };
  },
};
const over: GPUBlendComponent = { srcFactor: "one", dstFactor: "one-minus-src-alpha" };

/**
 * `icicle.tonemap`: tonemaps a View's `icicle.sceneColor` with the none operator and composites it,
 * premultiplied, over the View's target inside its viewport. An sRGB target encodes by itself.
 */
export function compositeFeature(
  session: GpuSession,
  source: { readonly views: readonly CameraView[] },
): ViewFeature {
  return {
    id: "icicle.tonemap",
    setup(graph, context) {
      const view = source.views.find((v) => v.id === context.id);
      if (!view) throw new Error(`View "${context.id}" is not in the extracted View list`);
      const scene = graph.published("icicle.sceneColor");
      const { format } = view.target;
      const cached = session.pipelines.render(`icicle.tonemap/${format}`, {
        shader: () => shader,
        descriptor: {
          layout: "auto",
          vertex: {},
          fragment: {
            targets: [{ format, blend: { color: over, alpha: over } }],
            constants: { encode_srgb: format.endsWith("-srgb") ? 0 : 1 },
          },
        },
      });
      graph.rasterPass(
        "composite",
        { color: [context.target], reads: [[scene, "sampled"]] },
        (pass, resources) => {
          const { pipeline } = cached;
          if (!pipeline) return;
          pass.setViewport(...view.viewport, 0, 1);
          pass.setPipeline(pipeline);
          pass.setBindGroup(
            0,
            resources.device.createBindGroup({
              layout: pipeline.getBindGroupLayout(0),
              entries: [{ binding: 0, resource: resources.texture(scene).createView() }],
            }),
          );
          pass.draw(3);
        },
      );
    },
  };
}
