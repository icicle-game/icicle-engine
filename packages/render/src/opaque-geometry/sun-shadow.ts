import type { GpuSession, GraphBuffer, GraphTexture, PassResources } from "@icicle-engine/gpu";
import { EMPTY_LIGHTS_BUFFER } from "../extract/scene-lighting.ts";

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
  group(r: PassResources, map: GraphTexture, lights?: GraphBuffer): GPUBindGroup;
}

const dummyLightsBySession = new WeakMap<GpuSession, GPUBuffer>();

function dummyLightsBuffer(session: GpuSession): GPUBuffer {
  let buf = dummyLightsBySession.get(session);
  if (!buf) {
    buf = session.createBuffer({
      label: "icicle.lights.dummy",
      size: EMPTY_LIGHTS_BUFFER.byteLength,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
    });
    session.device.queue.writeBuffer(buf, 0, EMPTY_LIGHTS_BUFFER);
    dummyLightsBySession.set(session, buf);
  }
  return buf;
}

/**
 * The bind group (`@group(2)`) a lit shader samples the sun's shadow map and dynamic scene lights
 * through, in the stages `visibility` names.
 */
export function createSunShadow(
  session: GpuSession,
  label: string,
  visibility: GPUShaderStageFlags,
): SunShadow {
  const { device } = session;
  const sampler = shadowSampler(session);
  const fallbackLights = dummyLightsBuffer(session);
  const layout = device.createBindGroupLayout({
    label,
    entries: [
      { binding: 0, visibility, texture: { sampleType: "depth", viewDimension: "2d-array" } },
      { binding: 1, visibility, sampler: { type: "comparison" } },
      { binding: 2, visibility, buffer: { type: "read-only-storage" } },
    ],
  });
  return {
    layout,
    group: (r, map, lights) =>
      device.createBindGroup({
        layout,
        entries: [
          { binding: 0, resource: r.texture(map).createView({ dimension: "2d-array" }) },
          { binding: 1, resource: sampler },
          { binding: 2, resource: { buffer: lights ? r.buffer(lights) : fallbackLights } },
        ],
      }),
  };
}
