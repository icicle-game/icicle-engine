import type { JSX } from "@solidjs/web";
import { NumberField } from "./number-field.tsx";
import "./slider.css";

/** A value in a range: a native range input, and a number field beside it to type exact values. */
export function Slider(props: {
  /** The range input's accessible name. */
  label: string;
  /** The number field's accessible name. */
  numberLabel: string;
  min: number;
  max: number;
  value: number;
  onInput: (value: number) => void;
  step?: number | "any" | undefined;
  disabled?: boolean | undefined;
}): JSX.Element {
  const fill = () => {
    const span = props.max - props.min;
    return `${span > 0 ? ((props.value - props.min) / span) * 100 : 0}%`;
  };
  return (
    <span class="icicle-slider" style={{ "--fill": fill() }}>
      <input
        type="range"
        aria-label={props.label}
        min={props.min}
        max={props.max}
        step={props.step ?? "any"}
        value={props.value}
        disabled={props.disabled}
        onInput={(event) => props.onInput(event.currentTarget.valueAsNumber)}
      />
      <NumberField
        label={props.numberLabel}
        value={props.value}
        disabled={props.disabled}
        commit={(v) => props.onInput(Math.min(props.max, Math.max(props.min, v)))}
      />
    </span>
  );
}
