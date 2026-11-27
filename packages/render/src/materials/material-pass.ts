import { defineKind, type Kind, type Optional } from "@icicle-engine/core";
import type { Material } from "./material.ts";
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

export const MaterialPassKind: Kind<MaterialPass, "add"> = defineKind<MaterialPass, "add">(
  "icicle.materialPass",
  { verbs: ["add"] },
);

/**
 * The key of the Draw Bucket a Material falls into in a Material Pass, e.g.
 * `icicle.opaque/acme.hair+anisotropic/mask,doubleSided`; nothing when it does not take part.
 */
export function drawBucket(
  pass: MaterialPass,
  model: ShadingModel,
  material: Material,
): Optional<string> {
  if (pass.requires?.some((name) => !model.functions.includes(name))) return undefined;
  if (model.participates?.(pass.id, material.params) === false) return undefined;
  const { alphaMode, doubleSided } = material.renderState;
  const renderState = doubleSided ? `${alphaMode},doubleSided` : alphaMode;
  if (pass.positionOnly && alphaMode === "opaque" && !model.functions.includes("deform")) {
    return `${pass.id}/icicle.positionOnly/${renderState}`;
  }
  const program = [model.id, ...model.switches.filter((name) => material.switches[name])];
  return `${pass.id}/${program.join("+")}/${renderState}`;
}
