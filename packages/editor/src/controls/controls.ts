import type { Optional } from "@icicle-engine/core";
import {
  composite,
  type DesignTokens,
  elevationStyle,
  type IconName,
  type IconSize,
  icon,
  type UiColor,
  type UiNode,
  type UiStates,
  type UiStyle,
  type UiText,
  type UiTooltip,
  type UiVariants,
} from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";

const WEIGHTS = { normal: 400, semibold: 500, bold: 600 } as const;
/** The smallest side of what a press hits. */
const HIT = 20;

/** The text style of a type token. */
export const textStyle = ({
  fontFamily,
  fontSize,
  lineHeight,
  fontWeight,
}: DesignTokens["type"]["body"]): UiText["style"] => ({
  family: fontFamily === "mono" ? "mono" : "ui",
  size: fontSize,
  lineHeight,
  weight: WEIGHTS[fontWeight],
});

/** A row's hover over its `background`. */
export const rowHover = (t: DesignTokens, background: Optional<UiColor>): UiVariants => ({
  hover: {
    background: background ? composite(t.color.state.hover, background) : t.color.state.hover,
  },
});

/** How an action control looks at rest, hovered and pressed: on as a toggle, or disabled. */
export function actionLook(
  t: DesignTokens,
  spec: {
    readonly tooltip: UiTooltip;
    readonly on?: Optional<boolean>;
    readonly color: UiColor;
  },
): {
  readonly disabled: boolean;
  readonly states: UiStates;
  readonly style: UiStyle;
  readonly variants: UiVariants;
} {
  const { hover, press } = t.color.state;
  const on = spec.on === true;
  const disabled = spec.tooltip.reason !== undefined;
  const over = (state: UiColor) => (on ? composite(state, press) : state);
  const lit = on ? t.color.accent.base : t.color.text.primary;
  return {
    disabled,
    states: {
      ...(spec.on !== undefined && { checked: on }),
      ...(disabled && { disabled: true }),
    },
    style: {
      color: disabled ? t.color.text.disabled : on ? t.color.accent.base : spec.color,
      ...(on && { background: press }),
    },
    variants: disabled
      ? {}
      : {
          hover: { background: over(hover), color: lit },
          press: { background: over(press), color: lit },
        },
  };
}

export interface IconButton
  extends Pick<UiNode, "onClick" | "onPointerDown" | "onPointerMove" | "onPointerUp"> {
  readonly key: string;
  readonly icon: IconName;
  /** Names the button; a reason disables it. */
  readonly tooltip: UiTooltip;
  /** Whether the toggle it is is on. */
  readonly on?: Optional<boolean>;
  /** Its color at rest, the secondary text's by default. */
  readonly color?: Optional<UiColor>;
  /** Its side, `size.control` by default. */
  readonly size?: Optional<number>;
  readonly glyph?: Optional<IconSize>;
}

/** A square button with only an icon. */
export function iconButton(t: DesignTokens, spec: IconButton): UiNode {
  const { key, icon: name, tooltip, on, size = t.size.control, glyph, ...rest } = spec;
  const { color = t.color.text.secondary, ...handlers } = rest;
  const look = actionLook(t, { tooltip, on, color });
  return {
    key,
    role: "button",
    name: tooltip.title,
    states: look.states,
    tooltip,
    ...(size < HIT && { hitSlop: (HIT - size) / 2 }),
    style: {
      width: size,
      height: size,
      flexShrink: 0,
      alignItems: "center",
      justifyContent: "center",
      radius: t.radius.sm,
      ...look.style,
    },
    variants: look.variants,
    children: [{ ...icon(name, glyph ?? t.size.icon), key: "icon" }],
    ...handlers,
  };
}

/** A floating group of buttons over a picture. */
export function chromeGroup(
  t: DesignTokens,
  key: string,
  name: string,
  children: readonly UiNode[],
): UiNode {
  return {
    key,
    role: "toolbar",
    name,
    interactive: true,
    style: {
      flexDirection: "row",
      alignItems: "center",
      flexShrink: 0,
      height: t.size.toolbar,
      padding: 4,
      radius: t.radius.md,
      background: t.color.viewport.chrome,
      backdropBlur: t.blur.viewportChrome,
      border: { width: t.stroke.hairline, color: t.color.border.default },
      ...elevationStyle(t, "low"),
    },
    children,
  };
}

/** A button of a floating group: an icon, a label or both, and a chevron when it opens a choice. */
export interface ChromeButton {
  readonly key: string;
  /** Its accessible name, the Tooltip's title by default. */
  readonly name?: Optional<string>;
  readonly icon?: Optional<IconName>;
  readonly label?: Optional<string>;
  /** The label is data, such as a file name, shown as it is. */
  readonly verbatim?: Optional<boolean>;
  readonly chevron?: Optional<boolean>;
  readonly on?: Optional<boolean>;
  readonly color?: Optional<UiColor>;
  /** Padding over the default, such as a toggle drawn as one segment with the button after it. */
  readonly padding?: Optional<readonly [number, number, number, number]>;
  /** A reason disables the button. */
  readonly tooltip: UiTooltip;
  readonly onClick: () => void;
}

/** A 24 px high button of a floating group. */
export function chromeButton(t: DesignTokens, spec: ChromeButton): UiNode {
  const { tooltip, on, label } = spec;
  const text = label !== undefined;
  const color = spec.color ?? (text ? t.color.text.primary : t.color.text.secondary);
  const look = actionLook(t, { tooltip, on, color });
  return {
    key: spec.key,
    role: "button",
    name: spec.name ?? tooltip.title,
    states: look.states,
    tooltip,
    style: {
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "center",
      flexShrink: 0,
      gap: 4,
      height: 24,
      minWidth: 28,
      padding: spec.padding ?? (text ? [0, 6, 0, 8] : [0, 6]),
      radius: t.radius.sm,
      ...look.style,
    },
    variants: look.variants,
    children: [
      ...(spec.icon
        ? [
            {
              ...icon(spec.icon, t.size.icon),
              key: "icon",
              ...(text &&
                on !== true &&
                !look.disabled && { style: { color: t.color.text.secondary } }),
            },
          ]
        : []),
      ...(text
        ? [
            {
              key: "label",
              text: {
                content: label,
                style: textStyle(t.type.body),
                ...(spec.verbatim && { verbatim: true }),
              },
            },
          ]
        : []),
      ...(spec.chevron
        ? [
            {
              ...icon("chevron-down", 14),
              key: "chevron",
              style: { color: t.color.text.tertiary },
            },
          ]
        : []),
    ],
    onClick: spec.onClick,
  };
}

/** A link of an empty state that runs the Editor Command `id`, titled as the command by default. */
export function commandLink(
  ctx: BuildContext,
  id: string,
  run: (id: string) => void,
  title?: string,
): UiNode {
  const { t } = ctx;
  const tooltip = ctx.commandTooltip(id);
  const disabled = tooltip.reason !== undefined;
  const content = title ?? tooltip.title;
  return {
    key: id,
    role: "button",
    name: content,
    states: { disabled },
    tooltip,
    style: {
      padding: [0, 2],
      radius: t.radius.sm,
      color: disabled ? t.color.text.disabled : t.color.accent.text,
      cursor: "pointer",
    },
    variants: disabled ? {} : { hover: { color: t.color.text.primary } },
    text: { content, style: textStyle(t.type.body) },
    onClick: () => run(id),
  };
}

/** What stands for nothing to show: a quiet line in the middle, its detail and its actions. */
export function emptyState(
  { t }: BuildContext,
  key: string,
  message: string,
  more: {
    readonly detail?: Optional<Pick<UiText, "content" | "verbatim">>;
    readonly actions?: Optional<readonly UiNode[]>;
  } = {},
): UiNode {
  return {
    key,
    style: {
      flexGrow: 1,
      alignItems: "center",
      justifyContent: "center",
      padding: t.size.pad.panel,
      color: t.color.text.tertiary,
    },
    children: [
      {
        key: "line",
        // What does not fit beside the message goes under it.
        style: {
          minWidth: 0,
          flexShrink: 1,
          flexWrap: "wrap",
          alignItems: "center",
          justifyContent: "center",
          gap: [4, 8],
        },
        children: [
          { key: "message", text: { content: message, style: textStyle(t.type.body) } },
          ...(more.detail
            ? [{ key: "detail", text: { ...more.detail, style: textStyle(t.type.body) } }]
            : []),
          ...(more.actions ?? []),
        ],
      },
    ],
  };
}

export interface FilterBox {
  /** The text box's node key. */
  readonly key: string;
  /** The text box's name and, while it is empty, its text. */
  readonly name: string;
  readonly value: string;
  readonly style?: Optional<UiStyle>;
  readonly autoFocus?: Optional<boolean>;
  readonly onFocus?: Optional<() => void>;
  readonly onChange: (value: string) => void;
  readonly onEscape?: Optional<() => void>;
}

/** The search box that narrows a list. */
export function filterBox({ t }: BuildContext, spec: FilterBox): UiNode {
  return {
    key: "filter-box",
    style: {
      flexGrow: 1,
      flexShrink: 1,
      minWidth: 60,
      height: t.size.control,
      flexDirection: "row",
      alignItems: "center",
      gap: 4,
      padding: [0, 8, 0, 6],
      radius: t.radius.sm,
      background: t.color.surface.input,
      border: { width: t.stroke.hairline, color: t.color.border.default },
      ...spec.style,
    },
    variants: { hover: { border: { width: t.stroke.hairline, color: t.color.border.strong } } },
    children: [
      {
        ...icon("search", t.size.iconSm),
        key: "icon",
        style: { flexShrink: 0, color: t.color.text.tertiary },
      },
      {
        key: spec.key,
        role: "textbox",
        name: spec.name,
        ...(spec.autoFocus && { autoFocus: true }),
        textInput: {
          value: spec.value,
          placeholder: spec.name,
          style: textStyle(t.type.body),
          selectionColor: t.color.selection.focused,
          onChange: spec.onChange,
          onEscape: spec.onEscape,
        },
        onFocus: spec.onFocus,
        style: { flexGrow: 1, minWidth: 0, color: t.color.text.primary },
      },
    ],
  };
}
