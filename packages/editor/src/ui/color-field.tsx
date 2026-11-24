import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, createSignal, Show } from "solid-js";
import { VectorField } from "./vector-field.tsx";
import "./field.css";
import "./color-field.css";

const byte = (c: number) =>
  Math.round(Math.min(1, Math.max(0, c)) * 255)
    .toString(16)
    .padStart(2, "0");

/**
 * An RGB or RGBA color of components from 0 to 1: a swatch, unaltered by any theme, and its hex
 * text; the swatch opens a number field per channel.
 */
export function ColorField(props: {
  /** The hex text's accessible name; the channels are `label[i]`. */
  label: string;
  /** The swatch button's accessible name. */
  swatchLabel: string;
  value: readonly number[];
  commit: (value: number[], gesture?: object) => void;
  invalidText?: string | undefined;
}): JSX.Element {
  let input!: HTMLInputElement;
  const [open, setOpen] = createSignal(false);
  const [invalid, setInvalid] = createSignal(false);
  const hex = createMemo(() => `#${props.value.map(byte).join("")}`);
  createEffect(hex, (hex) => {
    input.value = hex;
  });
  // On a change, which Enter makes as well as leaving the field.
  const change = () => {
    if (input.value === hex()) return;
    const digits = /^#?((?:[0-9a-f]{2}){3,4})$/i.exec(input.value.trim())?.[1];
    if (!digits) return setInvalid(true);
    setInvalid(false);
    const parsed = digits.match(/../g)?.map((pair) => Number.parseInt(pair, 16) / 255) ?? [];
    const value = props.value.map((old, i) => parsed[i] ?? old);
    props.commit(value.map((c) => Number(c.toFixed(3))));
  };
  return (
    <span class="icicle-color">
      <span class="icicle-color-row">
        <button
          type="button"
          class="icicle-swatch"
          style={{ "--swatch": hex() }}
          aria-label={props.swatchLabel}
          title={props.swatchLabel}
          aria-expanded={open() ? "true" : "false"}
          onClick={() => setOpen(!open())}
        />
        <input
          ref={input}
          class="icicle-input"
          type="text"
          spellcheck={false}
          autocomplete="off"
          translate="no"
          aria-label={props.label}
          aria-invalid={invalid() ? "true" : undefined}
          title={invalid() ? props.invalidText : undefined}
          onInput={() => setInvalid(false)}
          onChange={change}
          onKeyDown={(event) => {
            if (event.key === "Escape") {
              input.value = hex();
              setInvalid(false);
            }
          }}
          // What is no color is dropped.
          onBlur={() => {
            input.value = hex();
            setInvalid(false);
          }}
        />
      </span>
      <Show when={open()}>
        <VectorField
          label={props.label}
          value={props.value}
          commit={props.commit}
          lettered={false}
        />
      </Show>
    </span>
  );
}
