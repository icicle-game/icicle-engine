import type { JSX } from "@solidjs/web";
import { CircleX } from "../theme/icons.ts";
import "./field-error.css";

/**
 * Why a field's value is wrong, on a line under it; the field names `id` in `aria-describedby` and
 * sets `aria-invalid`.
 */
export function FieldError(props: { id: string; children: JSX.Element }): JSX.Element {
  return (
    <p class="icicle-field-error" id={props.id}>
      <CircleX />
      {props.children}
    </p>
  );
}
