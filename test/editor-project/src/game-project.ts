import {
  asset,
  ComponentKind,
  component,
  definePlugin,
  enumOf,
  f32,
  fixedString,
  type Plugin,
  vec3f,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import {
  Path2dPlugin,
  RenderFeatureKind,
  RenderPathKind,
  RenderPlugin,
} from "@icicle-engine/render";

const shader = /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}

@fragment fn fs() -> @location(0) vec4f {
  return vec4f(1.0, 0.0, 1.0, 1.0);
}
`;

/** A third-party Component: the Editor has no code of its own for it. */
const Spin = component("fixture.Spin", 1, {
  speed: f32,
  axis: vec3f,
  mode: enumOf("loop", "once"),
  label: fixedString(16),
});

/** Refers to a Mesh, as a model would; nothing draws it. */
const Model = component("fixture.Model", 1, { mesh: asset("icicle.mesh") });

/**
 * A Project's Game that owns `fixture.Spin` and `fixture.Model`, has Sprites, drawn by the 2D
 * Render Path `icicle.2d`, imports their images and its glTFs, and paints the left half of each
 * View; its start Scene holds one Camera.
 */
const game: Plugin = definePlugin({
  name: "fixture",
  requires: [RenderPlugin, Path2dPlugin, ImportersPlugin],
  build(app) {
    app
      .add(ComponentKind, Spin)
      .add(ComponentKind, Model)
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
});
export default game;
