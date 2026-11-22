import type { GpuSession } from "@icicle-engine/gpu";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { samplerKinds } from "./texture-table.ts";

/** A Texture Page Group: a `texture_2d_array` of square pages sharing one format. */
export interface TexturePageGroup {
  readonly format: "rgba8unorm-srgb" | "rgba8unorm";
  /** Edge length of every page, in pixels. */
  readonly size: number;
  readonly layers: number;
}

export interface TexturePagesOptions {
  /** The asset Texture Page Groups, by Texture Table group index. */
  readonly groups: readonly TexturePageGroup[];
  /** The group image Views render into; its Texture Table group index follows the asset groups. */
  readonly renderTargets: TexturePageGroup;
  /** The `@group` the sampling library binds the Texture Table, samplers and pages at. */
  readonly bindGroup: number;
}

const firstPageBinding = 1 + samplerKinds.length;

/**
 * The Texture Page Groups on the GPU and the shader library that samples them through the Texture
 * Table. Image Views render into a group of their own, so a pass can render into one of its pages
 * while sampling every asset page.
 */
export class TexturePages {
  /** The page groups' textures by Texture Table group index; the render-target group is last. */
  readonly groups: readonly GPUTexture[];
  /** Texture Table group index of the render-target group. */
  readonly renderTargetGroup: number;
  /**
   * `icicle_texture::sample(handle, uv, ddx, ddy) -> vec4f` samples a Texture Handle's region with
   * explicit gradients; handle 0 samples as white.
   */
  readonly library: ShaderLibrary;
  readonly #session: GpuSession;
  readonly #samplers: GPUSampler[];
  // Stands in for the render-target group in a pass that renders into it.
  readonly #emptyPage: GPUTexture;

  constructor(session: GpuSession, { groups, renderTargets, bindGroup }: TexturePagesOptions) {
    this.#session = session;
    const page = (label: string, group: TexturePageGroup, usage: number): GPUTexture =>
      session.createTexture({
        label: `icicle.texturePages.${label}`,
        format: group.format,
        size: [group.size, group.size, group.layers],
        usage: GPUTextureUsage.TEXTURE_BINDING | usage,
      });
    this.groups = [
      ...groups.map((group, index) => page(`${index}`, group, GPUTextureUsage.COPY_DST)),
      page("renderTargets", renderTargets, GPUTextureUsage.RENDER_ATTACHMENT),
    ];
    this.#emptyPage = page("empty", { ...renderTargets, size: 1, layers: 1 }, 0);
    this.renderTargetGroup = groups.length;
    this.#samplers = samplerKinds.map((kind) => {
      const [filter, address] = kind.split("-") as ["linear" | "nearest", string];
      const addressMode = address === "repeat" ? "repeat" : "clamp-to-edge";
      return session.device.createSampler({
        label: `icicle.${kind}`,
        magFilter: filter,
        minFilter: filter,
        mipmapFilter: filter,
        addressModeU: addressMode,
        addressModeV: addressMode,
      });
    });
    this.library = sampleLibrary(this.groups.length, bindGroup);
  }

  /**
   * Binds the Texture Table buffer, the samplers and every page group for `library`. A pass that
   * renders into a render-target page passes `sampleRenderTargets: false`, because a pass cannot
   * sample a texture it renders into; render-target handles then sample as transparent black.
   */
  bindGroup(
    layout: GPUBindGroupLayout,
    table: GPUBuffer,
    { sampleRenderTargets = true }: { readonly sampleRenderTargets?: boolean } = {},
  ): GPUBindGroup {
    const groups = sampleRenderTargets
      ? this.groups
      : [...this.groups.slice(0, this.renderTargetGroup), this.#emptyPage];
    return this.#session.device.createBindGroup({
      label: "icicle.texturePages",
      layout,
      entries: [
        { binding: 0, resource: { buffer: table } },
        ...this.#samplers.map((resource, i) => ({ binding: 1 + i, resource })),
        ...groups.map((group, i) => ({
          binding: firstPageBinding + i,
          resource: group.createView({ dimension: "2d-array" }),
        })),
      ],
    });
  }
}

function sampleLibrary(groupCount: number, bindGroup: number): ShaderLibrary {
  const at = (binding: number) => `@group(${bindGroup}) @binding(${binding})`;
  const samplers = samplerKinds.map((kind) => kind.replace("-", "_"));
  const pages = Array.from({ length: groupCount }, (_, i) => `page_group_${i}`);
  // The last case is `default`, so every switch returns.
  const cases = (bodies: readonly string[]) =>
    bodies
      .map((body, i) => `    ${i === bodies.length - 1 ? "default" : `case ${i}u`}: { ${body} }`)
      .join("\n");
  return {
    name: "icicle_texture",
    edition: "2026_pre",
    modules: {
      "./lib.wesl": /* wgsl */ `
${at(0)} var<storage, read> texture_table: array<vec4u>;
${samplers.map((s, i) => `${at(1 + i)} var ${s}: sampler;`).join("\n")}
${pages.map((page, i) => `${at(firstPageBinding + i)} var ${page}: texture_2d_array<f32>;`).join("\n")}

fn sample_page(page: texture_2d_array<f32>, kind: u32, uv: vec2f, layer: u32, ddx: vec2f, ddy: vec2f) -> vec4f {
  switch kind {
${cases(samplers.map((s) => `return textureSampleGrad(page, ${s}, uv, layer, ddx, ddy);`))}
  }
}

// Gradients are explicit because the switch over page groups is not uniform control flow.
fn sample(handle: u32, uv: vec2f, ddx: vec2f, ddy: vec2f) -> vec4f {
  if (handle == 0u) { return vec4f(1.0); }
  let entry = texture_table[2u * handle];
  let rect = bitcast<vec4f>(texture_table[2u * handle + 1u]);
  let at = rect.xy + uv * rect.zw;
  let dx = ddx * rect.zw;
  let dy = ddy * rect.zw;
  switch entry.x {
${cases(pages.map((page) => `return sample_page(${page}, entry.z, at, entry.y, dx, dy);`))}
  }
}
`,
    },
  };
}
