import { expect, test } from "vitest";
import { createGpuSession } from "./gpu-session.ts";
import { createRenderGraph, type RenderFeature } from "./render-graph.ts";

const shader = /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let uv = vec2f(f32((v << 1u) & 2u), f32(v & 2u));
  return vec4f(uv * 2.0 - 1.0, 0.0, 1.0);
}

@fragment fn fill() -> @location(0) vec4f {
  return vec4f(0.0, 1.0, 0.0, 1.0);
}

@group(0) @binding(0) var source: texture_2d<f32>;

@fragment fn invert(@builtin(position) p: vec4f) -> @location(0) vec4f {
  return 1.0 - textureLoad(source, vec2u(p.xy), 0);
}
`;

const size = 4;
const bytesPerRow = 256;

test("a two-pass graph renders through a transient into the View target and reads it back", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const module = device.createShaderModule({ code: shader });
  const pipeline = (entryPoint: string, depth: boolean) =>
    device.createRenderPipeline({
      layout: "auto",
      vertex: { module },
      fragment: { module, entryPoint, targets: [{ format: "rgba8unorm" }] },
      ...(depth
        ? {
            depthStencil: {
              format: "depth24plus",
              depthWriteEnabled: true,
              depthCompare: "always",
            },
          }
        : {}),
    });
  const fillPipeline = pipeline("fill", true);
  const invertPipeline = pipeline("invert", false);

  const scene: RenderFeature = {
    id: "test.scene",
    setup(graph, view) {
      const color = graph.createTexture("color", { format: "rgba8unorm" });
      const depth = graph.createTexture("depth", { format: "depth24plus" });
      const unused = graph.createTexture("unused", { format: "rgba8unorm" });
      graph.rasterPass("unused", { color: [unused] }, () => {
        throw new Error("a culled pass ran");
      });
      graph.rasterPass("fill", { color: [color], depth }, (pass) => {
        pass.setPipeline(fillPipeline);
        pass.draw(3);
      });
      graph.rasterPass(
        "invert",
        { color: [view.target], reads: [[color, "sampled"]] },
        (pass, resources) => {
          pass.setPipeline(invertPipeline);
          pass.setBindGroup(
            0,
            device.createBindGroup({
              layout: invertPipeline.getBindGroupLayout(0),
              entries: [{ binding: 0, resource: resources.texture(color).createView() }],
            }),
          );
          pass.draw(3);
        },
      );
    },
  };
  const readbackBuffer = device.createBuffer({
    size: bytesPerRow * size,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const readback: RenderFeature = {
    id: "test.readback",
    after: ["test.scene"],
    setup(graph, view) {
      const pixels = graph.importBuffer("readback", readbackBuffer);
      graph.copyPass(
        "readback",
        { reads: [[view.target, "copy-src"]], writes: [[pixels, "copy-dst"]] },
        (encoder, resources) =>
          encoder.copyTextureToBuffer(
            { texture: resources.texture(view.target) },
            { buffer: resources.buffer(pixels), bytesPerRow },
            [size, size],
          ),
      );
      graph.output(pixels);
    },
  };

  const graph = createRenderGraph(session, { features: [readback, scene] });
  const target = device.createTexture({
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const views = [
    { id: "main", path: { id: "test.path", features: ["test.scene", "test.readback"] }, target },
  ];

  device.pushErrorScope("validation");
  graph.render(views);
  graph.render(views);
  expect(await device.popErrorScope()).toBeNull();

  await readbackBuffer.mapAsync(GPUMapMode.READ);
  const row = new Uint8Array(readbackBuffer.getMappedRange(0, size * 4));
  expect([...row]).toEqual(Array.from({ length: size }, () => [255, 0, 255, 0]).flat());
  readbackBuffer.unmap();

  // The second frame reused the pooled color and depth textures.
  expect(session.stats().textures).toBe(2);
  const depth = graph.snapshot().resources.find((r) => r.name === "main/depth");
  expect(depth?.usage).toEqual(["RENDER_ATTACHMENT", "TRANSIENT_ATTACHMENT"]);
  device.destroy();
});
