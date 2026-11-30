import type { Optional } from "@icicle-engine/core";
import type {
  TextEngine,
  TextLayout,
  TextLayoutOptions,
  TextSpan,
  TextStyle,
} from "@icicle-engine/text";
import type { MeasureMode } from "./layout.ts";

/** A node's text: what it says, how it looks and how it wraps; the layout gives the width. */
export type UiText = {
  readonly content: string | readonly TextSpan[];
  readonly style: TextStyle;
  /** Shown as data rather than as text of the UI (a file or Entity name); it does not change drawing. */
  readonly verbatim?: Optional<boolean>;
} & Omit<TextLayoutOptions, "maxWidth">;

/** Lays out the node's text at the width; text without a `lang` takes the locale's. */
export function layoutUiText(
  engine: Pick<TextEngine, "layout">,
  text: UiText,
  maxWidth: Optional<number>,
  locale?: string,
): TextLayout {
  const { content, style, verbatim: _, ...options } = text;
  const lang = style.lang ?? locale;
  return engine.layout(content, lang === undefined ? style : { ...style, lang }, {
    ...options,
    ...(maxWidth === undefined ? {} : { maxWidth }),
  });
}

/** The layout's `measure` hook for a text node. */
export function uiTextMeasure(
  engine: Pick<TextEngine, "layout">,
  text: UiText,
  locale?: string,
): (availableWidth: Optional<number>, mode: MeasureMode) => readonly [number, number] {
  let intrinsic: Optional<TextLayout>;
  return (availableWidth, mode) => {
    intrinsic ??= layoutUiText(engine, text, undefined, locale);
    if (mode === "min-content") {
      const min = intrinsic.minContentWidth;
      return [min, layoutUiText(engine, text, min, locale).height];
    }
    if (mode === "max-content" || availableWidth === undefined) {
      return [intrinsic.maxContentWidth, intrinsic.height];
    }
    const laid = layoutUiText(engine, text, availableWidth, locale);
    return [mode === "exact" ? availableWidth : Math.min(laid.width, availableWidth), laid.height];
  };
}
