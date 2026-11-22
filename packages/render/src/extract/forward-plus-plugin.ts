import { definePlugin, type Plugin } from "@icicle-engine/core";
import { materialPasses } from "../forward-plus/forward-plus.ts";
import {
  pbrShadingModel,
  positionOnlyShadingModel,
  unlitShadingModel,
} from "../forward-plus/shading-models.ts";
import { MaterialPassKind } from "../materials/material-pass.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
/** Registers the forward+ Shading Models and Material Passes, so Materials of `icicle.pbr` and `icicle.unlit` load. */
export const ForwardPlusPlugin: Plugin = definePlugin({
  name: "icicle.forwardPlus",
  build(app) {
    for (const model of [pbrShadingModel, unlitShadingModel, positionOnlyShadingModel]) {
      app.add(ShadingModelKind, model);
    }
    for (const pass of materialPasses) app.add(MaterialPassKind, pass);
  },
});
