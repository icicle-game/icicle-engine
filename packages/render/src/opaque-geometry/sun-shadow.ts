import type { GpuSession, GraphTexture, PassResources } from "@icicle-engine/gpu";

/** Compares against the sun's Reversed-Z shadow map. */
export const shadowSampler = (session: GpuSession): GPUSampler =>
  session.device.createSampler({
    label: "icicle.shadowSampler",
    compare: "greater-equal",
    magFilter: "linear",
    minFilter: "linear",
  });

export interface SunShadow {
  readonly layout: GPUBindGroupLayout;
  group(r: PassResources, map: GraphTexture): GPUBindGroup;
}

/** The bind group a lit shader samples the sun's shadow map through, in the stages `visibility` names. */
export function createSunShadow(
  session: GpuSession,
  label: string,
  visibility: GPUShaderStageFlags,
): SunShadow {
  const { device } = session;
  const sampler = shadowSampler(session);
  const layout = device.createBindGroupLayout({
    label,
    entries: [
      { binding: 0, visibility, texture: { sampleType: "depth", viewDimension: "2d-array" } },
      { binding: 1, visibility, sampler: { type: "comparison" } },
    ],
  });
  return {
    layout,
    group: (r, map) =>
      device.createBindGroup({
        layout,
        entries: [
          { binding: 0, resource: r.texture(map).createView({ dimension: "2d-array" }) },
          { binding: 1, resource: sampler },
        ],
      }),
  };
}
