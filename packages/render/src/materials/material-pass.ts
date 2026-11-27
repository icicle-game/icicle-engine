import { defineKind, type Kind, type Optional } from "@icicle-engine/core";
import type { Material, RenderState } from "./material.ts";
import type { ShadingModel } from "./shading-model.ts";

/** A Pass that draws Materials by Draw Bucket, such as prepass, shadow, opaque or outline. */
export interface MaterialPass {
  /** `<namespace>.<name>`, e.g. `icicle.opaque`. */
  readonly id: string;
  /** Optional shading functions a Shading Model must define for its Materials to take part. */
  readonly requires?: readonly string[];
  /** Draws only positions, so Materials that neither deform nor alpha-test share one program. */
  readonly positionOnly?: boolean;
}

/** Structured description of the Draw Bucket a Material falls into in a Material Pass. */
export interface DrawBucketSpec {
  /** Canonical key, e.g. `icicle.opaque/acme.hair+anisotropic/mask,doubleSided`. */
  readonly key: string;
  readonly passId: string;
  /** Shading Model id, or `icicle.positionOnly` in a position-only pass. */
  readonly modelId: string;
  /** True when the bucket uses the shared position-only program instead of the Material's model. */
  readonly positionOnly: boolean;
  /** Enabled Shading Model switches in the model's declared order; empty when `positionOnly`. */
  readonly switches: readonly string[];
  readonly alphaMode: RenderState["alphaMode"];
  readonly doubleSided: boolean;
}

export const MaterialPassKind: Kind<MaterialPass, "add"> = defineKind<MaterialPass, "add">(
  "icicle.materialPass",
  { verbs: ["add"] },
);

/**
 * The structured Draw Bucket a Material falls into in a Material Pass; nothing when it does not
 * take part.
 */
export function drawBucketSpec(
  pass: MaterialPass,
  model: ShadingModel,
  material: Material,
): Optional<DrawBucketSpec> {
  if (pass.requires?.some((name) => !model.functions.includes(name))) return undefined;
  if (model.participates?.(pass.id, material.params) === false) return undefined;
  const { alphaMode, doubleSided } = material.renderState;
  const renderState = doubleSided ? `${alphaMode},doubleSided` : alphaMode;
  const positionOnly =
    Boolean(pass.positionOnly) && alphaMode === "opaque" && !model.functions.includes("deform");
  const modelId = positionOnly ? "icicle.positionOnly" : model.id;
  const switches = positionOnly ? [] : model.switches.filter((name) => material.switches[name]);
  const program = [modelId, ...switches].join("+");
  return {
    key: `${pass.id}/${program}/${renderState}`,
    passId: pass.id,
    modelId,
    positionOnly,
    switches,
    alphaMode,
    doubleSided,
  };
}

/**
 * The key of the Draw Bucket a Material falls into in a Material Pass, e.g.
 * `icicle.opaque/acme.hair+anisotropic/mask,doubleSided`; nothing when it does not take part.
 */
export function drawBucket(
  pass: MaterialPass,
  model: ShadingModel,
  material: Material,
): Optional<string> {
  return drawBucketSpec(pass, model, material)?.key;
}
