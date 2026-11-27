import type { Nullable, Optional } from "@icicle-engine/core/protocol-client";
import { type JSX, Portal } from "@solidjs/web";
import { createEffect, createMemo, createSignal, onSettled, Show } from "solid-js";
import {
  type ColorStorage,
  formatHex,
  hsvToRgb,
  parseHex,
  rgbToHsv,
  shownColor,
  storedColor,
} from "../color.ts";
import { m } from "../i18n/i18n.ts";
import { Pipette } from "../theme/icons.ts";
import { clamp } from "./number-field.tsx";
import { VectorField } from "./vector-field.tsx";
import "./color-field.css";
import "./field.css";
import "./range.css";

/** The browser's screen color picker, where it has one. */
declare const EyeDropper: { new (): { open(): Promise<{ sRGBHex: string }> } } | undefined;

/** A CSS color of straight sRGB RGBA from 0 to 1. */
const css = ([r = 0, g = 0, b = 0, a = 1]: readonly number[]) =>
  `rgb(${r * 255} ${g * 255} ${b * 255} / ${a})`;

/**
 * A color: a swatch, which opens its picker, and its sRGB hex. The picker shows it as straight
 * sRGB in a saturation–value square and hue and alpha sliders, and its channels as stored. Writes
 * of one drag of the square or a slider pass the same gesture: what a gesture groups is the
 * caller's. Its channels keep the values they are stored with until the square or a slider moves.
 */
export function ColorField(props: {
  value: readonly number[];
  /** The field's path, which is Project data. */
  label: string;
  storage: ColorStorage;
  commit: (value: number[], gesture?: object) => void;
  /** Of Entities with different colors: the swatch is striped and the hex empty; the picker starts from `value`. */
  mixed?: Optional<boolean>;
}): JSX.Element {
  const named = (label: string) => (props.mixed ? m().inspector.mixedLabel({ label }) : label);
  let root!: HTMLSpanElement;
  let swatch!: HTMLButtonElement;
  const [open, setOpen] = createSignal(false);
  const shown = createMemo(() => shownColor(props.value, props.storage));
  const hex = () => formatHex(shown(), props.storage.alpha);
  const commitShown = (rgba: readonly number[], gesture?: object) =>
    props.commit(storedColor(rgba, props.storage), gesture);
  const commitHex = (text: string) => {
    const rgba = parseHex(text);
    if (rgba) commitShown(rgba);
    return rgba !== undefined;
  };
  return (
    <span class="icicle-color-field" ref={root}>
      <button
        ref={swatch}
        type="button"
        class="icicle-color-swatch"
        aria-label={named(m().inspector.colorLabel({ field: props.label }))}
        aria-haspopup="dialog"
        aria-expanded={open() ? "true" : "false"}
        data-mixed={props.mixed ? "" : undefined}
        style={{ "--color": css(shown()) }}
        onClick={() => setOpen(!open())}
      />
      <HexInput label={named(props.label)} hex={props.mixed ? "" : hex()} commit={commitHex} />
      <Show when={open()}>
        <Portal mount={root.ownerDocument.body}>
          <ColorPicker
            label={props.label}
            anchor={root}
            swatch={swatch}
            value={props.value}
            shown={shown()}
            hex={hex()}
            storage={props.storage}
            commit={props.commit}
            commitShown={commitShown}
            commitHex={commitHex}
            onClose={(back) => {
              setOpen(false);
              if (back) swatch.focus();
            }}
          />
        </Portal>
      </Show>
    </span>
  );
}

/** A hex color typed in, committed on Enter or leaving it; what is no color is marked invalid. */
function HexInput(props: {
  label: string;
  hex: string;
  /** False when the text is no color. */
  commit: (text: string) => boolean;
}): JSX.Element {
  let input!: HTMLInputElement;
  const [invalid, setInvalid] = createSignal(false);
  createEffect(
    () => props.hex,
    (hex) => {
      input.value = hex;
      setInvalid(false);
    },
  );
  return (
    <input
      ref={input}
      class="icicle-input icicle-color-hex"
      // No hex: colors that differ.
      placeholder={props.hex === "" ? "—" : undefined}
      type="text"
      spellcheck={false}
      autocomplete="off"
      translate="no"
      aria-label={props.label}
      aria-invalid={invalid() ? "true" : undefined}
      onInput={() => setInvalid(false)}
      onChange={() => {
        if (input.value.toUpperCase() !== props.hex) setInvalid(!props.commit(input.value));
      }}
      onBlur={() => {
        if (invalid()) {
          input.value = props.hex;
          setInvalid(false);
        }
      }}
    />
  );
}

/** One gesture from the first `input` of a native slider to its `change`, when the slide ends. */
function slides() {
  let gesture: Optional<object>;
  return {
    next: (): object => {
      gesture ??= {};
      return gesture;
    },
    end: () => {
      gesture = undefined;
    },
  };
}

/**
 * The picker under `anchor`, or above it where there is no room below, in the window's top
 * layer so no panel clips it; the focus starts on its square. Esc closes it, giving the focus
 * back, and so does the focus leaving it for anything but its swatch.
 */
function ColorPicker(props: {
  label: string;
  anchor: HTMLElement;
  swatch: HTMLElement;
  value: readonly number[];
  shown: readonly number[];
  hex: string;
  storage: ColorStorage;
  commit: (value: number[], gesture?: object) => void;
  commitShown: (rgba: readonly number[], gesture?: object) => void;
  commitHex: (text: string) => boolean;
  onClose: (back: boolean) => void;
}): JSX.Element {
  let dialog!: HTMLDivElement;
  let square!: HTMLDivElement;
  let hueRange!: HTMLInputElement;
  let alphaRange!: HTMLInputElement;
  // A grey has no hue and black no saturation: they show the ones last picked.
  const [kept, setKept] = createSignal({ h: 0, s: 0 });
  const hsv = createMemo(() => {
    const [r = 0, g = 0, b = 0] = props.shown;
    const [h, s, v] = rgbToHsv(r, g, b);
    return [s > 0 && v > 0 ? h : kept().h, v > 0 ? s : kept().s, v] as const;
  });
  const alpha = () => props.shown[3] ?? 1;
  const pick = (h: number, s: number, v: number, a: number, gesture?: object) => {
    setKept({ h, s });
    props.commitShown([...hsvToRgb(h, s, v), a], gesture);
  };
  const slide = slides();
  createEffect(hsv, ([h]) => {
    hueRange.valueAsNumber = h;
  });
  createEffect(alpha, (a) => {
    if (alphaRange) alphaRange.valueAsNumber = a;
  });
  onSettled(() => {
    const box = props.anchor.getBoundingClientRect();
    const own = dialog.getBoundingClientRect();
    const { clientWidth, clientHeight } = dialog.ownerDocument.documentElement;
    const below = box.bottom + 4;
    const top = below + own.height > clientHeight ? box.top - 4 - own.height : below;
    dialog.style.top = `${Math.max(0, top)}px`;
    dialog.style.left = `${clamp(box.left, 0, clientWidth - own.width)}px`;
    square.focus();
  });
  /** Saturation and value at a pointer over the square. */
  const at = (event: PointerEvent) => {
    const box = square.getBoundingClientRect();
    return [
      clamp((event.clientX - box.left) / box.width, 0, 1),
      clamp(1 - (event.clientY - box.top) / box.height, 0, 1),
    ] as const;
  };
  const dragSquare = (down: PointerEvent) => {
    const gesture = {};
    const move = (event: PointerEvent) => {
      const [s, v] = at(event);
      pick(hsv()[0], s, v, alpha(), gesture);
    };
    const up = () => {
      removeEventListener("pointermove", move);
      removeEventListener("pointerup", up);
    };
    move(down);
    addEventListener("pointermove", move);
    addEventListener("pointerup", up);
  };
  const percent = (x: number) => Math.round(x * 100);
  return (
    <div
      ref={dialog}
      role="dialog"
      class="icicle-color-picker"
      aria-label={m().inspector.colorLabel({ field: props.label })}
      onKeyDown={(event) => {
        if (event.key !== "Escape") return;
        event.preventDefault();
        props.onClose(true);
      }}
      onFocusOut={(event) => {
        const to = event.relatedTarget as Nullable<Node>;
        if (!dialog.contains(to) && to !== props.swatch) props.onClose(false);
      }}
    >
      {/* biome-ignore lint/a11y/useFocusableInteractive: it has tabindex 0, which Biome misses as Solid spells it */}
      <div
        ref={square}
        role="slider"
        tabindex={0}
        class="icicle-color-square"
        aria-label={m().inspector.saturationValue}
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={percent(hsv()[1])}
        aria-valuetext={m().inspector.saturationValueText({
          saturation: hsv()[1],
          value: hsv()[2],
        })}
        style={{
          "--hue": `${hsv()[0]}`,
          "--x": `${hsv()[1] * 100}%`,
          "--y": `${(1 - hsv()[2]) * 100}%`,
        }}
        onPointerDown={(event) => {
          event.preventDefault();
          square.focus();
          dragSquare(event);
        }}
        onKeyDown={(event) => {
          const step = (
            {
              ArrowLeft: [-1, 0],
              ArrowRight: [1, 0],
              ArrowDown: [0, -1],
              ArrowUp: [0, 1],
            } as Record<string, readonly [number, number]>
          )[event.key];
          if (!step) return;
          event.preventDefault();
          const [h, s, v] = hsv();
          pick(h, clamp(s + step[0] / 100, 0, 1), clamp(v + step[1] / 100, 0, 1), alpha());
        }}
      >
        <span class="icicle-color-thumb" />
      </div>
      <input
        ref={hueRange}
        class="icicle-range icicle-color-hue"
        type="range"
        aria-label={m().inspector.hue}
        min={0}
        max={360}
        step="any"
        onInput={(event) => {
          const [, s, v] = hsv();
          pick(event.currentTarget.valueAsNumber, s, v, alpha(), slide.next());
        }}
        onChange={slide.end}
      />
      <Show when={props.storage.alpha}>
        <input
          ref={alphaRange}
          class="icicle-range icicle-color-alpha"
          type="range"
          aria-label={m().inspector.alpha}
          min={0}
          max={1}
          step="any"
          style={{ "--color": css([...props.shown.slice(0, 3), 1]) }}
          onInput={(event) => {
            const [h, s, v] = hsv();
            pick(h, s, v, event.currentTarget.valueAsNumber, slide.next());
          }}
          onChange={slide.end}
        />
      </Show>
      {/* The channels as stored, captioned with how. */}
      <span class="icicle-color-space">
        <span>{props.storage.space === "linear" ? m().inspector.linear : m().inspector.srgb}</span>
        <Show when={props.storage.premultiplied}>
          <span>{m().inspector.premultiplied}</span>
        </Show>
      </span>
      <VectorField
        label={props.label}
        value={props.value}
        min={0}
        commit={(i, v, gesture) =>
          props.commit(
            props.value.map((old, j) => (j === i ? v : old)),
            gesture,
          )
        }
      />
      <div class="icicle-color-row">
        <HexInput label={m().inspector.hexSrgb} hex={props.hex} commit={props.commitHex} />
        <Show when={typeof EyeDropper !== "undefined"}>
          <button
            type="button"
            class="icicle-button"
            data-variant="ghost"
            data-icon
            aria-label={m().inspector.pickFromScreen}
            title={m().inspector.pickFromScreen}
            onClick={() => {
              const dropper = EyeDropper && new EyeDropper();
              dropper
                ?.open()
                .then(({ sRGBHex }) => {
                  const rgb = parseHex(sRGBHex);
                  if (rgb) props.commitShown([...rgb.slice(0, 3), alpha()]);
                })
                // Esc, or a click away, gives up the pick.
                .catch(() => {});
            }}
          >
            <Pipette />
          </button>
        </Show>
      </div>
    </div>
  );
}
