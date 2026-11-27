import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, createSignal, Show } from "solid-js";
import { dragNumber } from "../drag-number.ts";
import { m } from "../i18n/i18n.ts";
import { arithmetic } from "./arithmetic.ts";
import "./field.css";

// Editable numbers read and show `.` as the decimal point whatever the locale, as typed values do.
const display = new Intl.NumberFormat("en-US", { maximumFractionDigits: 3, useGrouping: false });

/** `value` brought inside the hard range from `min` to `max`, either of which may be absent. */
export const clamp = (value: number, min: number = -Infinity, max: number = Infinity): number =>
  Math.min(max, Math.max(min, value));

/**
 * A number to drag or type: drag it, or its axis letter, sideways; a click starts editing, where
 * Enter or leaving commits what is typed, arithmetic included, and Esc takes it back. What is
 * no number is marked invalid, and dropped on leaving. Values past `min` or `max` are clamped.
 * A `mixed` field, of Entities with different values, shows none and drags from `value`.
 */
export function NumberField(props: {
  value: number;
  /** The accessible name. */
  label: string;
  commit: (value: number, gesture?: object) => void;
  id?: Optional<string>;
  integer?: Optional<boolean>;
  /** How much a pixel of dragging adds; 1 for an integer, 0.1 otherwise. */
  step?: Optional<number>;
  /** The axis letter to show and drag by, in a vector. */
  axis?: Optional<"x" | "y" | "z" | "w">;
  /** Why typed text is no value of the field, as its tooltip. */
  invalidText?: Optional<string>;
  disabled?: Optional<boolean>;
  min?: Optional<number>;
  max?: Optional<number>;
  mixed?: Optional<boolean>;
}): JSX.Element {
  let input!: HTMLInputElement;
  const [editing, setEditing] = createSignal(false);
  const [invalid, setInvalid] = createSignal(false);
  /** The text editing starts from. */
  const editText = () => (props.mixed ? "" : String(props.value));
  // Written to the input only when it changes, never over what is typed when an attribute does.
  const text = createMemo(() =>
    editing() || props.mixed ? editText() : display.format(props.value),
  );
  createEffect(text, (text) => {
    input.value = text;
  });
  const commit = (value: number, gesture?: object) =>
    props.commit(clamp(value, props.min, props.max), gesture);
  const drag = (down: PointerEvent) => {
    if (props.disabled) return;
    dragNumber(props.value, props.step ?? (props.integer ? 1 : 0.1), commit, {
      integer: props.integer ?? false,
      click: () => input.focus(),
    })(down);
  };
  // On a change, which Enter makes as well as leaving the field.
  const change = () => {
    if (input.value === editText()) return;
    const typed = arithmetic(input.value);
    const valid = typed !== undefined && (!props.integer || Number.isInteger(typed));
    setInvalid(!valid);
    if (!valid) return;
    const value = clamp(typed, props.min, props.max);
    if (value !== props.value || props.mixed) props.commit(value);
    // Clamped to the value it already has: no new value comes to show it.
    else input.value = String(value);
  };
  return (
    <span class="icicle-number" data-axis={props.axis}>
      <Show when={props.axis}>
        {(axis) => (
          <span class="icicle-number-axis" aria-hidden="true" translate="no" onPointerDown={drag}>
            {axis().toUpperCase()}
          </span>
        )}
      </Show>
      <input
        ref={input}
        id={props.id}
        class="icicle-input"
        type="text"
        inputmode="decimal"
        spellcheck={false}
        autocomplete="off"
        translate="no"
        aria-label={props.mixed ? m().inspector.mixedLabel({ label: props.label }) : props.label}
        placeholder={props.mixed ? "—" : undefined}
        aria-invalid={invalid() ? "true" : undefined}
        title={invalid() ? props.invalidText : undefined}
        disabled={props.disabled}
        // A drag, or a click that starts editing: the field takes focus only once the pointer is up.
        onMouseDown={(event) => {
          if (event.currentTarget.ownerDocument.activeElement !== event.currentTarget) {
            event.preventDefault();
          }
        }}
        onPointerDown={(event) => {
          if (event.currentTarget.ownerDocument.activeElement !== event.currentTarget) drag(event);
        }}
        onFocus={() => {
          input.value = editText();
          input.select();
          setEditing(true);
        }}
        onInput={() => setInvalid(false)}
        onChange={change}
        onKeyDown={(event) => {
          if (event.key === "Enter") input.select();
          if (event.key === "Escape") {
            input.value = editText();
            setInvalid(false);
            input.select();
          }
        }}
        // What is no value of the field is dropped.
        onBlur={() => {
          input.value = props.mixed ? "" : display.format(props.value);
          setInvalid(false);
          setEditing(false);
        }}
      />
    </span>
  );
}
