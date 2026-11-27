import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { For } from "solid-js";
import { NumberField } from "./number-field.tsx";
import "./field.css";

const axes = ["x", "y", "z", "w"] as const;
const componentLabel = (label: string, i: number) => `${label}[${i}]`;

/**
 * A vector of 2 to 4 numbers, one field each lettered X, Y, Z, W; each component is named
 * `label[i]`, and commits by its index. Its numbers, as all, are not translated.
 */
export function VectorField(props: {
  label: string;
  value: readonly number[];
  commit: (index: number, value: number, gesture?: object) => void;
  /** The components whose Entities have different values. */
  mixed?: Optional<readonly boolean[]>;
  integer?: Optional<boolean>;
  invalidText?: Optional<string>;
  disabled?: Optional<boolean>;
  /** The least each component takes; one typed below it is clamped. */
  min?: Optional<number>;
}): JSX.Element {
  return (
    <fieldset class="icicle-vector" aria-label={props.label} translate="no">
      <For each={props.value} keyed={false}>
        {(component, i) => (
          <NumberField
            label={componentLabel(props.label, i)}
            axis={axes[i]}
            value={component()}
            integer={props.integer}
            invalidText={props.invalidText}
            disabled={props.disabled}
            min={props.min}
            mixed={props.mixed?.[i]}
            commit={(v, gesture) => props.commit(i, v, gesture)}
          />
        )}
      </For>
    </fieldset>
  );
}
