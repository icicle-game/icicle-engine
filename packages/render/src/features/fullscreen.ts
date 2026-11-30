import type { Optional } from "@icicle-engine/core";
import type {
  Access,
  GpuSession,
  GraphBuilder,
  GraphTexture,
  ShaderSource,
} from "@icicle-engine/gpu";

/** The vertex stage of a `fullscreenPass`'s shader; `uv` is (0, 0) at the viewport's top left. */
export const fullscreenVertex: string = /* wgsl */ `
struct Fullscreen { @builtin(position) position: vec4f, @location(0) uv: vec2f }

@vertex fn vs(@builtin(vertex_index) v: u32) -> Fullscreen {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return Fullscreen(vec4f(p, 0.0, 1.0), vec2f(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5));
}
`;

export interface FullscreenPass {
  readonly name: string;
  /** The pipeline's key in the session's Pipeline Cache. */
  readonly key: string;
  /** A fragment stage together with `fullscreenVertex`. */
  shader(): ShaderSource;
  readonly fragment: Omit<GPUFragmentState, "module">;
  readonly color: readonly GraphTexture[];
  /** In pixels of `color`; all of it when omitted. */
  readonly viewport?: Optional<readonly [number, number, number, number]>;
  /** In pixels of `color`; all of it when omitted. */
  readonly scissor?: Optional<readonly [number, number, number, number]>;
  /** What the shader's group 0 binds: a resource the pass reads, or a sampler. */
  readonly bindings: Readonly<Record<number, Access | GPUSampler>>;
}

/** Adds a raster pass that runs a fragment shader over a viewport; it draws nothing while its pipeline compiles. */
export function fullscreenPass(
  graph: GraphBuilder,
  session: GpuSession,
  { name, key, shader, fragment, color, viewport, scissor, bindings }: FullscreenPass,
): void {
  const cached = session.pipelines.render(key, {
    shader,
    descriptor: { label: key, layout: "auto", vertex: {}, fragment },
  });
  const reads = Object.values(bindings).filter((b) => Array.isArray(b)) as Access[];
  graph.rasterPass(name, { color, reads }, (pass, r) => {
    const { pipeline } = cached;
    if (!pipeline) return;
    if (viewport) pass.setViewport(...viewport, 0, 1);
    if (scissor) pass.setScissorRect(...scissor);
    pass.setPipeline(pipeline);
    const resourceOf = (bound: Access | GPUSampler): GPUBindingResource => {
      if (!Array.isArray(bound)) return bound as GPUSampler;
      const [handle] = bound as Access;
      return handle.type === "texture"
        ? r.texture(handle).createView()
        : { buffer: r.buffer(handle) };
    };
    const layout = pipeline.getBindGroupLayout(0);
    const entries = Object.entries(bindings).map(([binding, bound]) => ({
      binding: Number(binding),
      resource: resourceOf(bound),
    }));
    pass.setBindGroup(0, r.device.createBindGroup({ layout, entries }));
    pass.draw(3);
  });
}
