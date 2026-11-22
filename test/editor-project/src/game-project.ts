import { definePlugin, type Plugin } from "@icicle-engine/core";
import { camera2d, RenderFeatureKind, RenderPathKind, RenderPlugin } from "@icicle-engine/render";

const shader = /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}

@fragment fn fs() -> @location(0) vec4f {
  return vec4f(1.0, 0.0, 1.0, 1.0);
}
`;

/** A Project's Game that paints the left half of each View of its one Camera. */
const game: Plugin = definePlugin({
  name: "fixture",
  requires: [RenderPlugin],
  build(app) {
    app
      .add(RenderFeatureKind, {
        id: "fixture.half",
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
            pass.setScissorRect(0, 0, Math.ceil(view.width / 2), view.height);
            pass.draw(3);
          });
        },
      })
      .add(RenderPathKind, { id: "fixture.path", features: ["fixture.half"] });
  },
  // shortcut: spawned here, not kept in a Scene: a Scene cannot hold a Camera's `path` (a string field) yet.
  start({ world }) {
    world.spawn(...camera2d({ path: "fixture.path" }));
  },
});
export default game;
