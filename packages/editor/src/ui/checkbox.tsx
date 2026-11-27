import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createEffect } from "solid-js";
import { Check, Minus } from "../theme/icons.ts";
import "./checkbox.css";

/** A boolean: a native checkbox drawn in the theme; `mixed` where selected values differ. */
export function Checkbox(props: {
  checked: boolean;
  onChange: (checked: boolean) => void;
  /** The accessible name, where no `<label>` names it. */
  label?: Optional<string>;
  id?: Optional<string>;
  mixed?: Optional<boolean>;
  disabled?: Optional<boolean>;
  /** `"no"` where the name is Project data. */
  translate?: Optional<"no">;
}): JSX.Element {
  let input!: HTMLInputElement;
  // A property alone, with no attribute to set it by.
  createEffect(
    () => props.mixed ?? false,
    (mixed) => {
      input.indeterminate = mixed;
    },
  );
  return (
    <span class="icicle-checkbox">
      <input
        ref={input}
        type="checkbox"
        id={props.id}
        aria-label={props.label}
        translate={props.translate}
        checked={props.checked}
        disabled={props.disabled}
        onChange={(event) => props.onChange(event.currentTarget.checked)}
      />
      {props.mixed ? <Minus /> : <Check />}
    </span>
  );
}
