import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import "./select.css";

/** One of a few values: a native select, drawn in the theme where Chromium lets it be styled. */
export function Select(props: {
  value: string;
  onChange: (value: string) => void;
  /** The accessible name, where no `<label>` names it. */
  label?: Optional<string>;
  id?: Optional<string>;
  disabled?: Optional<boolean>;
  /** `"no"` where the options are Project data. */
  translate?: Optional<"no">;
  /** The `<option>`s. */
  children: JSX.Element;
}): JSX.Element {
  return (
    <select
      class="icicle-select"
      id={props.id}
      aria-label={props.label}
      disabled={props.disabled}
      translate={props.translate}
      value={props.value}
      onChange={(event) => props.onChange(event.currentTarget.value)}
    >
      {props.children}
    </select>
  );
}
