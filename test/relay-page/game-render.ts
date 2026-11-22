import { definePlugin, type Plugin } from "@icicle-engine/core";
import { camera2d, RenderFeatureKind, RenderPathKind, RenderPlugin } from "@icicle-engine/render";

const shader = /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}

@fragment fn fs() -> @location(0) vec4f {
  return vec4f(1.0, 0.5, 0.0, 1.0);
}
`;

/** Paints the left half of each View orange. */
const game: Plugin = definePlugin({
  name: "acme",
  requires: [RenderPlugin],
  build(app) {
    app
      .add(RenderFeatureKind, {
        id: "acme.half",
        setup(graph, view) {
          graph.rasterPass("half", { color: [view.target] }, (pass, { device }) => {
            const module = device.createShaderModule({ code: shader });
            pass.setPipeline(
              device.createRenderPipeline({
                layout: "auto",
                vertex: { module },
                fragment: { module, targets: [{ format: "rgba8unorm" }] },
              }),
            );
            pass.setScissorRect(0, 0, view.width / 2, view.height);
            pass.draw(3);
          });
        },
      })
      .add(RenderPathKind, { id: "acme.path", features: ["acme.half"] });
  },
  start({ world }) {
    world.spawn(...camera2d({ path: "acme.path" }));
  },
});
export default game;
