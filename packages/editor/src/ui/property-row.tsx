import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import "./property-row.css";

/**
 * A field with its name before it. The name is the field's `<label>` given the field's `id`, and
 * where `drag` is given, the place a number is dragged from.
 */
export function PropertyRow(props: {
  label: string;
  /** The field's id. */
  for?: Optional<string>;
  drag?: Optional<(down: PointerEvent) => void>;
  /** `"no"` where the name is Project data, a field's own name, not the Editor's text. */
  translate?: Optional<"no">;
  children: JSX.Element;
}): JSX.Element {
  return (
    <div class="icicle-property">
      <label
        for={props.for}
        title={props.label}
        translate={props.translate}
        data-drag={props.drag ? "" : undefined}
        onPointerDown={(event) => props.drag?.(event)}
      >
        {props.label}
      </label>
      <div class="icicle-property-field">{props.children}</div>
    </div>
  );
}
