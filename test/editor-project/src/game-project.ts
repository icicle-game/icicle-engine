import {
  AssetKindKind,
  asset,
  ComponentKind,
  component,
  definePlugin,
  enumOf,
  f32,
  fixedString,
  type ImportContext,
  ImporterKind,
  InspectionMethodKind,
  inspectionMethod,
  type Plugin,
  query,
  read,
  schema,
  system,
  Update,
  vec3f,
} from "@icicle-engine/core";
import { type GltfSettings, gltfImporter, ImportersPlugin } from "@icicle-engine/importers";
import { JoltPhysicsPlugin } from "@icicle-engine/physics-jolt";
import {
  ForwardPlusPlugin,
  MaterialAssetKind,
  Path2dPlugin,
  RenderFeatureKind,
  RenderPathKind,
  RenderPlugin,
  ToonPlugin,
} from "@icicle-engine/render";
import { version } from "./version.ts";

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

/** While an Entity has it, every Step of a Play App runs forever. */
const Hang = component("fixture.Hang", 1, {});
const hang = system("fixture.hang", { q: query([read(Hang)]) }, ({ q }) =>
  q.forEach(() => {
    for (;;) {
      // A Game stuck in a Step.
    }
  }),
);

const thumbnailModel = "models/thumbnail.glb";
const thumbnailMaterial = Promise.withResolvers<void>();

/**
 * A Project's Game with physics that owns `fixture.Spin`, `fixture.Model` and `fixture.Hang`, has
 * Sprites, drawn by the 2D Render Path `icicle.2d`, imports their images and its glTFs, toon ones too, paints the
 * left half of each View, and reports its code's version; its start Scene holds one Camera.
 */
const game: Plugin = definePlugin({
  name: "fixture",
  requires: [
    RenderPlugin,
    Path2dPlugin,
    ForwardPlusPlugin,
    ToonPlugin,
    ImportersPlugin,
    JoltPhysicsPlugin,
  ],
  build(app) {
    app
      .replace(ImporterKind, gltfImporter.id, {
        ...gltfImporter,
        async import(ctx: ImportContext<GltfSettings>) {
          const assets = await gltfImporter.import(ctx);
          // The asset browser draws the first Thumbnail it can. Put the Mesh first for this file.
          if (ctx.path !== thumbnailModel) return assets;
          const mesh = assets["mesh/Tri"];
          return mesh ? { "mesh/Tri": mesh, ...assets } : assets;
        },
      })
      .replace(AssetKindKind, MaterialAssetKind.id, {
        ...MaterialAssetKind,
        async decode(bytes, ctx) {
          if (ctx.path.startsWith(`${thumbnailModel}#`)) await thumbnailMaterial.promise;
          return MaterialAssetKind.decode(bytes, ctx);
        },
      })
      .add(
        InspectionMethodKind,
        inspectionMethod({
          id: "fixture.finish_thumbnail_material",
          summary: "Lets the new Mesh's Material finish loading.",
          effect: "control",
          params: schema.object({}),
          result: schema.object({}),
          handle() {
            thumbnailMaterial.resolve();
            return {};
          },
        }),
      )
      .add(ComponentKind, Spin)
      .add(ComponentKind, Model)
      .add(ComponentKind, Hang)
      .add(
        InspectionMethodKind,
        inspectionMethod({
          id: "fixture.version",
          summary: "Reports the Game code's version.",
          effect: "read",
          params: schema.object({}),
          result: schema.number(),
          handle: () => version,
        }),
      )
      .addSystems(Update, [hang])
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
      /**
       * The Render Path of the start Scene's Camera draws that picture alone: no Mesh, no ground
       * grid. A test that needs Entities drawn in the viewport gives its Camera `icicle.forwardPlus`.
       */
      .add(RenderPathKind, { id: "fixture.path", features: ["fixture.half"] });
  },
});
export default game;
