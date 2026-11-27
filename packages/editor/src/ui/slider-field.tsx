import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createEffect } from "solid-js";
import { m } from "../i18n/i18n.ts";
import { clamp, NumberField } from "./number-field.tsx";
import "./range.css";

/**
 * A number slid from `slider.min` to `slider.max`, beside its own field, which takes values past
 * either end, where the slider then stops; `min` and `max` are the hard range both clamp to.
 * Writes of one slide pass the same gesture: what a gesture groups is the caller's.
 */
export function SliderField(props: {
  value: number;
  /** The number field's accessible name; the slider's is `sliderLabel`. */
  label: string;
  sliderLabel: string;
  slider: { readonly min: number; readonly max: number; readonly step?: Optional<number> };
  commit: (value: number, gesture?: object) => void;
  id?: Optional<string>;
  integer?: Optional<boolean>;
  min?: Optional<number>;
  max?: Optional<number>;
  disabled?: Optional<boolean>;
  /** Of Entities with different values: the slider stays at `value`, both named as mixed. */
  mixed?: Optional<boolean>;
  /** What the slider's value reads as, such as a percentage. */
  valueText?: Optional<(value: number) => string>;
}): JSX.Element {
  let range!: HTMLInputElement;
  let gesture: Optional<object>;
  // Set only when the value changes, so a slide under way is not put back by a stale read.
  createEffect(
    () => props.value,
    (value) => {
      range.valueAsNumber = value;
    },
  );
  const fill = () =>
    `${clamp((props.value - props.slider.min) / (props.slider.max - props.slider.min), 0, 1) * 100}%`;
  return (
    <span class="icicle-slider-field">
      <input
        ref={range}
        class="icicle-range"
        type="range"
        aria-label={
          props.mixed ? m().inspector.mixedLabel({ label: props.sliderLabel }) : props.sliderLabel
        }
        aria-valuetext={props.valueText?.(props.value)}
        min={props.slider.min}
        max={props.slider.max}
        step={props.integer ? 1 : (props.slider.step ?? "any")}
        disabled={props.disabled}
        style={{ "--fill": fill() }}
        onInput={(event) => {
          gesture ??= {};
          props.commit(clamp(event.currentTarget.valueAsNumber, props.min, props.max), gesture);
        }}
        // A slide ends with its change: the next one is a gesture of its own.
        onChange={() => {
          gesture = undefined;
        }}
      />
      <NumberField
        id={props.id}
        label={props.label}
        value={props.value}
        integer={props.integer}
        min={props.min}
        max={props.max}
        step={(props.slider.max - props.slider.min) / 100}
        disabled={props.disabled}
        mixed={props.mixed}
        commit={props.commit}
      />
    </span>
  );
}
