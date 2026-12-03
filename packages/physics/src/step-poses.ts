import { type ComponentOf, defineComponent, type Tuple, vec3f, vec4f } from "@icicle-engine/core";

/** A moving body's poses after the latest two Physics Steps; a zero rotation means none yet. */
export interface StepPoses {
  previousTranslation: Tuple<number, 3>;
  previousRotation: Tuple<number, 4>;
  translation: Tuple<number, 3>;
  rotation: Tuple<number, 4>;
}

export const StepPoses: ComponentOf<StepPoses> = defineComponent(
  "icicle.StepPoses",
  { previousTranslation: vec3f, previousRotation: vec4f, translation: vec3f, rotation: vec4f },
  { derived: true },
);
