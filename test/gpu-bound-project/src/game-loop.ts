import {
  definePlugin,
  InspectionMethodKind,
  inspectionMethod,
  type Plugin,
  schema,
} from "@icicle-engine/core";
import { camera2d, RenderFeatureKind, RenderPathKind, RenderPlugin } from "@icicle-engine/render";

const shader = /* wgsl */ `
override iterations: u32 = 1u;

@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}

@fragment fn fs(@builtin(position) at: vec4f) -> @location(0) vec4f {
  var x = at.x * 0.001 + at.y;
  for (var i = 0u; i < iterations; i++) {
    x = fract(sin(x * 12.9898 + f32(i)) * 43758.5453);
  }
  return vec4f(x, 0.5, 0.0, 1.0);
}
`;

/** How many times each pixel loops; `acme.set_iterations` sets it. */
let iterations = 1;
const pipelines = new WeakMap<GPUDevice, Map<number, GPURenderPipeline>>();

function pipelineOf(device: GPUDevice): GPURenderPipeline {
  const made = pipelines.get(device) ?? new Map<number, GPURenderPipeline>();
  pipelines.set(device, made);
  let pipeline = made.get(iterations);
  if (!pipeline) {
    const module = device.createShaderModule({ code: shader });
    pipeline = device.createRenderPipeline({
      layout: "auto",
      vertex: { module },
      fragment: { module, targets: [{ format: "rgba8unorm" }], constants: { iterations } },
    });
    made.set(iterations, pipeline);
  }
  return pipeline;
}

/** Fills each View with a fragment loop whose length a test turns up until the GPU is the bottleneck. */
const game: Plugin = definePlugin({
  name: "acme",
  requires: [RenderPlugin],
  build(app) {
    app
      .add(RenderFeatureKind, {
        id: "acme.loop",
        setup(graph, view) {
          graph.rasterPass("loop", { color: [view.target] }, (pass, { device }) => {
            pass.setPipeline(pipelineOf(device));
            pass.draw(3);
          });
        },
      })
      .add(RenderPathKind, { id: "acme.path", features: ["acme.loop"] })
      .add(
        InspectionMethodKind,
        inspectionMethod({
          id: "acme.set_iterations",
          summary: "Sets how many times each pixel's fragment loops.",
          effect: "control",
          params: schema.object({ iterations: schema.integer() }),
          result: schema.object({}),
          handle(params) {
            iterations = params.iterations;
            return {};
          },
        }),
      );
  },
  start({ world }) {
    world.spawn(...camera2d({ path: "acme.path" }));
  },
});
export default game;
