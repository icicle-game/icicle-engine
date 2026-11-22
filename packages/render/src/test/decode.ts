import type { GpuSession } from "@icicle-engine/gpu";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";

/**
 * Runs `main` (a compute entry point `main`) with `inputs` bound read-only at bindings 0..n-1 of
 * group 0 and `out: array<f32>` at binding n, over `workgroups` workgroups; returns `out`.
 */
export async function decode(
  session: GpuSession,
  libraries: readonly ShaderLibrary[],
  main: string,
  inputs: readonly GPUBuffer[],
  workgroups: number,
  outputs: number,
): Promise<number[]> {
  const { device } = session;
  const registry = new ShaderLibraries();
  for (const library of libraries) registry.register(library);
  registry.register({ name: "decode_test", edition: "2026_pre", modules: { "./main.wesl": main } });
  // The pipeline cache is keyed by name, and each call may bring a different shader.
  const cached = session.pipelines.compute(`decode_test/${main}`, {
    shader: () => registry.link({ root: "decode_test::main", tier: session.tier }),
    descriptor: { layout: "auto" },
  });
  await session.pipelines.ready();
  const pipeline = cached.pipeline;
  if (!pipeline) throw new Error(cached.diagnostics.map((d) => d.message).join("\n"));

  const size = 4 * outputs;
  const out = device.createBuffer({
    size,
    usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC,
  });
  const readback = device.createBuffer({
    size,
    usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST,
  });
  const encoder = device.createCommandEncoder();
  const pass = encoder.beginComputePass();
  pass.setPipeline(pipeline);
  pass.setBindGroup(
    0,
    device.createBindGroup({
      layout: pipeline.getBindGroupLayout(0),
      entries: [...inputs, out].map((buffer, binding) => ({ binding, resource: { buffer } })),
    }),
  );
  pass.dispatchWorkgroups(workgroups);
  pass.end();
  encoder.copyBufferToBuffer(out, 0, readback, 0, size);
  device.queue.submit([encoder.finish()]);
  await readback.mapAsync(GPUMapMode.READ);
  return Array.from(new Float32Array(readback.getMappedRange()));
}
