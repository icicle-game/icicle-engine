import type { JSX } from "@solidjs/web";
import { For } from "solid-js";
import { NumberField } from "./number-field.tsx";
import "./field.css";

const axes = ["x", "y", "z", "w"] as const;
const componentLabel = (label: string, i: number) => `${label}[${i}]`;

/**
 * A vector of 2 to 4 numbers, one field each lettered X, Y, Z, W; each component is named
 * `label[i]`. A change to one commits the whole vector. Its numbers, as all, are not translated.
 */
export function VectorField(props: {
  label: string;
  value: readonly number[];
  commit: (value: number[], gesture?: object) => void;
  integer?: boolean | undefined;
  invalidText?: string | undefined;
  disabled?: boolean | undefined;
  /** Whether each field shows its axis letter; a color's channels show none. */
  lettered?: boolean | undefined;
}): JSX.Element {
  return (
    <fieldset class="icicle-vector" aria-label={props.label} translate="no">
      <For each={props.value} keyed={false}>
        {(component, i) => (
          <NumberField
            label={componentLabel(props.label, i)}
            axis={props.lettered === false ? undefined : axes[i]}
            value={component()}
            integer={props.integer}
            invalidText={props.invalidText}
            disabled={props.disabled}
            commit={(v, gesture) =>
              props.commit(
                props.value.map((old, j) => (j === i ? v : old)),
                gesture,
              )
            }
          />
        )}
      </For>
    </fieldset>
  );
}
