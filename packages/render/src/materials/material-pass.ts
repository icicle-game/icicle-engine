import { defineKind, type Kind } from "@icicle-engine/core";

/** A Pass that draws Materials by Draw Bucket, such as prepass, shadow, opaque or outline. */
export interface MaterialPass {
  /** `<namespace>.<name>`, e.g. `icicle.opaque`. */
  readonly id: string;
}

export const MaterialPassKind: Kind<MaterialPass> = defineKind<MaterialPass>(
  "icicle.materialPass",
  { verbs: ["add"] },
);
