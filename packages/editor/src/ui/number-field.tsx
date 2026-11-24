import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, createSignal, Show } from "solid-js";
import { dragNumber } from "../drag-number.ts";
import { arithmetic } from "./arithmetic.ts";
import "./field.css";

// Editable numbers read and show `.` as the decimal point whatever the locale, as typed values do.
const display = new Intl.NumberFormat("en-US", { maximumFractionDigits: 3, useGrouping: false });

/**
 * A number to drag or type: drag it, or its axis letter, sideways; a click starts editing, where
 * Enter or leaving commits what is typed, arithmetic included, and Esc takes it back. What is
 * no number is marked invalid, and dropped on leaving.
 */
export function NumberField(props: {
  value: number;
  /** The accessible name. */
  label: string;
  commit: (value: number, gesture?: object) => void;
  id?: string | undefined;
  integer?: boolean | undefined;
  /** How much a pixel of dragging adds; 1 for an integer, 0.1 otherwise. */
  step?: number | undefined;
  /** The axis letter to show and drag by, in a vector. */
  axis?: "x" | "y" | "z" | "w" | undefined;
  /** Why typed text is no value of the field, as its tooltip. */
  invalidText?: string | undefined;
  disabled?: boolean | undefined;
}): JSX.Element {
  let input!: HTMLInputElement;
  const [editing, setEditing] = createSignal(false);
  const [invalid, setInvalid] = createSignal(false);
  // Written to the input only when it changes, never over what is typed when an attribute does.
  const text = createMemo(() => (editing() ? String(props.value) : display.format(props.value)));
  createEffect(text, (text) => {
    input.value = text;
  });
  const drag = (down: PointerEvent) => {
    if (props.disabled) return;
    dragNumber(props.value, props.step ?? (props.integer ? 1 : 0.1), props.commit, {
      integer: props.integer ?? false,
      click: () => input.focus(),
    })(down);
  };
  // On a change, which Enter makes as well as leaving the field.
  const change = () => {
    if (input.value === String(props.value)) return;
    const value = arithmetic(input.value);
    const valid = value !== undefined && (!props.integer || Number.isInteger(value));
    setInvalid(!valid);
    if (valid && value !== props.value) props.commit(value);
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
        aria-label={props.label}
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
          input.value = String(props.value);
          input.select();
          setEditing(true);
        }}
        onInput={() => setInvalid(false)}
        onChange={change}
        onKeyDown={(event) => {
          if (event.key === "Enter") input.select();
          if (event.key === "Escape") {
            input.value = String(props.value);
            setInvalid(false);
            input.select();
          }
        }}
        // What is no value of the field is dropped.
        onBlur={() => {
          input.value = display.format(props.value);
          setInvalid(false);
          setEditing(false);
        }}
      />
    </span>
  );
}
