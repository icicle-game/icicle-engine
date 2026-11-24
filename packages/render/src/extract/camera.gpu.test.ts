import { createApp } from "@icicle-engine/core";
import { createGpuSession, createRenderGraph, type RenderFeature } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { CameraPlugin, type CameraView, camera2d, extractViews } from "./camera.ts";

const shader = /* wgsl */ `
struct Out { @builtin(position) position: vec4f, @location(0) uv: vec2f }

@vertex fn vs(@builtin(vertex_index) v: u32) -> Out {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return Out(vec4f(p, 0.0, 1.0), vec2f(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5));
}

@fragment fn fill() -> @location(0) vec4f {
  return vec4f(0.0, 0.5, 0.0, 0.5);
}

@group(0) @binding(0) var scene: texture_2d<f32>;

@fragment fn composite(in: Out) -> @location(0) vec4f {
  return textureLoad(scene, vec2u(in.uv * vec2f(textureDimensions(scene))), 0);
}
`;

test("two Views composite over one target in order: a clearing View, then an overlay", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const module = device.createShaderModule({ code: shader });
  const premultipliedOver: GPUBlendComponent = {
    srcFactor: "one",
    dstFactor: "one-minus-src-alpha",
  };
  const pipeline = (entryPoint: string, blend?: GPUBlendState) =>
    device.createRenderPipeline({
      layout: "auto",
      vertex: { module },
      fragment: {
        module,
        entryPoint,
        targets: [{ format: "rgba8unorm", ...(blend && { blend }) }],
      },
    });
  const fill = pipeline("fill");
  const composite = pipeline("composite", {
    color: premultipliedOver,
    alpha: premultipliedOver,
  });

  const app = createApp({ plugins: [CameraPlugin] });
  await app.start();
  // The overlay comes first in storage but runs second by order.
  app.world.spawn(
    ...camera2d({ order: 1, viewport: [0.5, 0, 0.5, 1], clear: "none", path: "test.path" }),
  );
  app.world.spawn(...camera2d({ clearColor: [1, 0, 0, 1], path: "test.path" }));
  app.step(0);

  const target = device.createTexture({
    size: [4, 2],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  let views: CameraView[] = [];
  // Each View draws into its own color, then composites it over the target in its viewport.
  const view: RenderFeature = {
    id: "test.view",
    setup(graph, context) {
      const v = views.find((x) => x.id === context.id) as CameraView;
      const [x, y, width, height] = v.viewport;
      const color = graph.createTexture("color", {
        format: "rgba8unorm",
        size: [width, height],
        clear: v.clearColor ?? [0, 0, 0, 0],
      });
      graph.rasterPass("scene", { color: [color] }, (pass) => {
        if (v.clearColor) return;
        pass.setPipeline(fill);
        pass.draw(3);
      });
      graph.rasterPass(
        "composite",
        { color: [context.target], reads: [[color, "sampled"]] },
        (pass, resources) => {
          pass.setViewport(x, y, width, height, 0, 1);
          pass.setPipeline(composite);
          pass.setBindGroup(
            0,
            device.createBindGroup({
              layout: composite.getBindGroupLayout(0),
              entries: [{ binding: 0, resource: resources.texture(color).createView() }],
            }),
          );
          pass.draw(3);
        },
      );
    },
  };
  const graph = createRenderGraph(session, { features: [view] });
  views = extractViews(app.world, {
    windows: new Map([["main", target]]),
    paths: [{ id: "test.path", features: ["test.view"] }],
  });

  device.pushErrorScope("validation");
  graph.render(views);
  const readback = device.createBuffer({
    size: 256 * 2,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const encoder = device.createCommandEncoder();
  encoder.copyTextureToBuffer({ texture: target }, { buffer: readback, bytesPerRow: 256 }, [4, 2]);
  device.queue.submit([encoder.finish()]);
  expect(await device.popErrorScope()).toBeNull();

  await readback.mapAsync(GPUMapMode.READ);
  const bytes = new Uint8Array(readback.getMappedRange());
  const pixels = [0, 1].flatMap((row) => [...bytes.subarray(row * 256, row * 256 + 16)]);
  readback.unmap();
  // Left half: the first View's red. Right half: half-transparent green over that red.
  const left = [255, 0, 0, 255];
  const right = [128, 128, 0, 255];
  const expected = [left, left, right, right, left, left, right, right].flat();
  pixels.forEach((value, i) => {
    expect(Math.abs(value - (expected[i] as number))).toBeLessThanOrEqual(1);
  });
  device.destroy();
});
