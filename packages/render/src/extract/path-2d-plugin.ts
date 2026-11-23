import {
  definePlugin,
  type ObjectResource,
  objectResource,
  type Plugin,
  ResourceKind,
  SystemKind,
} from "@icicle-engine/core";
import type { RenderFeature } from "@icicle-engine/gpu";
import {
  createPath2d,
  type Path2d as Path2dInstance,
  path2d,
  transparent2dMaterialPass,
} from "../features/path-2d.ts";
import { MaterialPassKind } from "../materials/material-pass.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
import { AssetResidency, AssetResidencyPlugin } from "./asset-residency.ts";
import { Renderer, RenderFeatureKind, RenderPathKind, RenderPlugin } from "./render-plugin.ts";
import { SpritePlugin, SpritePool } from "./sprites.ts";
import { StudioThumbnailersPlugin } from "./thumbnail-studio.ts";
import { RenderViews } from "./views.ts";

export type Path2d = Path2dInstance;

const noSlot = 0xffffffff;

/** The `icicle.2d` an App renders with, made by Path2dPlugin once the GPU Session exists. */
export const Path2d: ObjectResource<Path2d> = objectResource<Path2d>("icicle.Path2d", 1, {
  state: false,
});

/**
 * The 2D Render Path `icicle.2d`: its Material Pass and Render Features, all Registry Entries. At
 * start it makes the Path2d Resource from every registered Shading Model and feeds its Material
 * Table to the asset residency, through which Sprites' texture and Material Assets resolve.
 */
export const Path2dPlugin: Plugin = definePlugin({
  name: "icicle.2d",
  requires: [RenderPlugin, SpritePlugin, AssetResidencyPlugin, StudioThumbnailersPlugin],
  build(app) {
    app
      .add(MaterialPassKind, transparent2dMaterialPass)
      .add(ResourceKind, Path2d)
      .add(RenderPathKind, path2d);
    for (const id of ["icicle.spritePool", "icicle.sprite.cull", "icicle.transparent2d"]) {
      app.add(RenderFeatureKind, {
        id,
        create: ({ world }) =>
          world.resource(Path2d)?.features.find((f) => f.id === id) as RenderFeature,
      });
    }
    app
      .order(RenderFeatureKind, "icicle.tonemap", { after: ["icicle.transparent2d"] })
      .order(SystemKind, "icicle.sprite.extract", { after: ["icicle.assetResidency"] });
  },
  async start({ world, registry }) {
    await world.resource(Renderer)?.onSession(({ session, pages, textures }) => {
      const pool = world.resource(SpritePool) as SpritePool;
      const residency = world.resource(AssetResidency) as AssetResidency;
      const path = createPath2d({
        session,
        pool,
        views: world.resource(RenderViews) as RenderViews,
        pages,
        textures,
        models: registry.entries(ShadingModelKind).map((e) => e.value),
      });
      const slotOf = residency.addMaterialTable(path.materials);
      pool.textureHandle = (texture) => residency.textureHandle(texture);
      // Material 0 is the table's own default; one not resident has no slot, so its segment does not draw.
      pool.materialSlot = (material) => (material === 0 ? 0 : (slotOf(material) ?? noSlot));
      world.insertResource(Path2d, path);
    });
  },
});
