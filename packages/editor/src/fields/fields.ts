import { type Nullable, type Optional, shortestF32 } from "@icicle-engine/core";
import {
  colorText,
  composite,
  elevationStyle,
  evaluateNumberExpression,
  icon,
  layoutUiText,
  type NumberExpressionError,
  oklch,
  oklchText,
  parseColor,
  toOklch,
  type UiColor,
  type UiDragEvent,
  type UiDragPayload,
  type UiDrop,
  type UiGradient,
  type UiImageSource,
  type UiKeyEvent,
  type UiNode,
  type UiPointerEvent,
  type UiStyle,
  type UiSurface,
  type UiText,
} from "@icicle-engine/ui";
import type { ShownAsset } from "../assets/catalogue.ts";
import type { KindLook } from "../assets/looks.ts";
import type { BuildContext } from "../build-context.ts";
import { textStyle } from "../controls/controls.ts";
import { assetsOf } from "../dnd/payloads.ts";
import { verbatim } from "../i18n/pseudo.ts";
import { popover } from "../menus/overlays.ts";
import {
  editText,
  formatNumber,
  modifierFactor,
  type NumberSpec,
  scrubSpeed,
  scrubValue,
  stepValue,
  typedValue,
} from "./number.ts";

/** A value that differs across the selected Entities. */
export const MIXED: unique symbol = Symbol("mixed");
export type Mixed = typeof MIXED;

/**
 * Where an edit is in its gesture: `set` is a whole edit (one Undo Group); `step` a key step
 * (steps on one field within `delay.keyBurst` join one group); `drag` a move of a scrub or slider
 * drag, which `end` finishes and `cancel` takes back to where it began.
 */
export type FieldPhase = "set" | "step" | "drag" | "end" | "cancel";

/**
 * An edit a field makes: `apply` maps a value to the new one. Within a gesture it maps the value
 * the gesture began with, so with mixed values each Entity moves from its own.
 */
export interface FieldEdit<T> {
  readonly phase: FieldPhase;
  readonly apply: (start: T) => T;
}

export interface FieldSpec<T> {
  /** Unique among the fields a build shows; it keys the field's editing state. */
  readonly key: string;
  readonly label: string;
  readonly value: T | Mixed;
  /** A value other than this shows brighter, with a reset button. */
  readonly default?: Optional<T>;
  /** Why the field cannot change now; it shows greyed out with this in its Tooltip. */
  readonly disabled?: Optional<string>;
  readonly onEdit: (edit: FieldEdit<T>) => void;
}

export interface NumberFieldSpec extends FieldSpec<number> {
  readonly number?: Optional<NumberSpec>;
}

export interface VectorFieldSpec extends Omit<FieldSpec<readonly number[]>, "value"> {
  readonly value: readonly (number | Mixed)[];
  readonly number?: Optional<NumberSpec>;
  /** A ratio lock at the end of the label column: changing one component scales the others. */
  readonly lock?: Optional<{ readonly on: boolean; readonly onToggle: () => void }>;
}

export interface TextFieldSpec extends FieldSpec<string> {
  readonly placeholder?: Optional<string>;
}

export interface DropdownFieldSpec extends FieldSpec<string> {
  readonly options: readonly { readonly value: string; readonly label: string }[];
}

export interface ColorFieldSpec extends FieldSpec<UiColor> {
  /** How the field writes the color: `#RRGGBB` by default, or `oklch(L C H)`. */
  readonly format?: Optional<"hex" | "oklch">;
}

/** A reference to an Asset, `null` for none; a press opens the picker, and it takes a dragged Asset. */
export interface AssetFieldSpec extends FieldSpec<Nullable<string>> {
  /** The Asset Kind it refers to, and how that is shown. */
  readonly assetKind: string;
  readonly look: KindLook;
  /** What the reference names; none when there is none. */
  readonly asset: Optional<ShownAsset>;
  /** The Asset's Thumbnail, once drawn, shown before its text. */
  readonly thumbnail?: Optional<UiImageSource>;
  /** Asks for an Asset; `from` is the id of the button pressed, which its Quick Pick opens below. */
  readonly onPick: (from: string) => void;
  /** Takes pasted text while the field has the focus; none where a Shortcut does. */
  readonly onPaste?: Optional<(text: string) => void>;
}

export interface SliderFieldSpec extends FieldSpec<number> {
  readonly min: number;
  readonly max: number;
  readonly number?: Optional<NumberSpec>;
}

/** Builds Inspector field rows: a label column, the control and a reset slot. */
export interface Fields {
  text(ctx: BuildContext, spec: TextFieldSpec): UiNode;
  number(ctx: BuildContext, spec: NumberFieldSpec): UiNode;
  vector(ctx: BuildContext, spec: VectorFieldSpec): UiNode;
  checkbox(ctx: BuildContext, spec: FieldSpec<boolean>): UiNode;
  toggle(ctx: BuildContext, spec: FieldSpec<boolean>): UiNode;
  color(ctx: BuildContext, spec: ColorFieldSpec): UiNode;
  dropdown(ctx: BuildContext, spec: DropdownFieldSpec): UiNode;
  slider(ctx: BuildContext, spec: SliderFieldSpec): UiNode;
  asset(ctx: BuildContext, spec: AssetFieldSpec): UiNode;
}

const DASH = "—";
const AXES = ["X", "Y", "Z", "W"] as const;
const LABEL_WIDTH = 100;
const RESET_SLOT = 16;
/** The width of a reference field's color of its type. */
const STRIPE = 3;
/** The least of a folder a reference field tells. */
const FOLDER = 36;
/** The narrowest a vector component gets before the row puts its label above. */
const MIN_COMPONENT = 56;

interface Editing {
  text: string;
  readonly initial: string;
  readonly typed: boolean;
  error?: Optional<NumberExpressionError>;
}

interface Scrub {
  readonly start: number;
  readonly width: number;
  active: boolean;
  delta: number;
  speed: number;
}

const same = <T>(a: T | Mixed, b: Optional<T>): boolean =>
  b !== undefined && a !== MIXED && JSON.stringify(a) === JSON.stringify(b);

/** The Inspector's field widgets; their editing state lives here, keyed by field. */
export function createFields(options: {
  readonly rebuild: () => void;
  /** The laid-out tree, for where a press lands on a track. */
  readonly surface: () => Optional<UiSurface>;
  /** Hears the name of a field whose text could not be read when the focus left it, so it was dropped. */
  readonly reverted?: Optional<(name: string) => void>;
  /** The width of the label column, 100 by default. */
  readonly labelWidth?: Optional<number>;
}): Fields {
  const { rebuild, labelWidth = LABEL_WIDTH } = options;
  const edits = new Map<string, Editing>();
  const scrubs = new Map<string, Scrub>();
  const noClick = new Set<string>();
  const refocus = new Set<string>();
  const open = new Map<string, string>();
  const drafts = new Map<string, string>();
  /** Tracks being dragged, and where a popover number box's gesture began. */
  const held = new Set<string>();
  const began = new Map<string, number>();
  /** The color each open picker opened with, which Esc puts back. */
  const openedWith = new Map<string, UiColor>();
  const boxOf = (id: string) => options.surface()?.tree.findLayout(id);

  const say = (ctx: BuildContext, token: "body" | "bodyStrong" | "caption", content: string) =>
    verbatim({ content, style: textStyle(ctx.t.type[token]) }) satisfies UiText;
  /** Whether `text` fits in `width` on one line, by the Text Engine the tree last laid out with. */
  const fits = (ctx: BuildContext, text: UiText, width: number) => {
    const engine = options.surface()?.tree.textEngine;
    // shortcut: without a Text Engine, the tree's own estimate of 0.6 em a character.
    const natural = engine
      ? layoutUiText(engine, text, undefined, ctx.locale).width
      : (typeof text.content === "string" ? text.content.length : 0) * 0.6 * text.style.size;
    return natural <= width;
  };
  const ring = ({ t }: BuildContext) => ({
    outline: { width: t.stroke.focus, offset: 1, color: t.color.focus.ring },
  });
  const inputStyle = ({ t }: BuildContext, invalid = false): UiStyle => ({
    height: t.size.control,
    flexGrow: 1,
    flexBasis: 0,
    minWidth: 0,
    flexDirection: "row",
    alignItems: "center",
    gap: 4,
    padding: [0, 8],
    radius: t.radius.sm,
    background: t.color.surface.input,
    border: {
      width: t.stroke.hairline,
      color: invalid ? t.color.status.danger : t.color.border.default,
    },
  });
  const hoverBorder = ({ t }: BuildContext, invalid = false) => ({
    border: {
      width: t.stroke.hairline,
      color: invalid ? t.color.status.danger : t.color.border.strong,
    },
  });

  /** Press, 3 px of travel, then a pointer-locked scrub; a press that does not travel clicks. */
  const scrubbing = (
    ctx: BuildContext,
    id: string,
    o: {
      readonly start: number;
      readonly spec: NumberSpec;
      readonly emit: (phase: FieldPhase, delta: number, speed: number) => void;
      readonly click: () => void;
    },
  ): Partial<UiNode> => ({
    onPointerDown(e: UiPointerEvent) {
      noClick.delete(id);
      if (e.button !== 0) return;
      const width = boxOf(e.nodeId)?.width ?? 0;
      scrubs.set(id, { start: o.start, width, active: false, delta: 0, speed: 0 });
    },
    onDrag(e: UiDragEvent) {
      const s = scrubs.get(id);
      if (!s) return;
      const base = scrubSpeed(o.spec, s.width, s.start);
      s.speed = base * modifierFactor(e.modifiers);
      if (!s.active) {
        const travel = Math.hypot(e.x - e.startX, e.y - e.startY);
        if (travel < ctx.t.motion.drag.scrubThreshold) return;
        s.active = true;
        e.capture({ pointerLock: true });
        s.delta = (e.x - e.startX) * s.speed;
      } else s.delta += e.dx * s.speed;
      o.emit("drag", s.delta, s.speed);
      rebuild();
    },
    onPointerUp() {
      const s = scrubs.get(id);
      scrubs.delete(id);
      if (!s?.active) return;
      noClick.add(id);
      o.emit("end", s.delta, s.speed);
      rebuild();
    },
    onPointerCancel() {
      const s = scrubs.get(id);
      scrubs.delete(id);
      if (s?.active) o.emit("cancel", 0, 1);
      rebuild();
    },
    onClick() {
      if (!noClick.delete(id)) o.click();
    },
  });

  const startEdit = (id: string, value: number | Mixed, spec: NumberSpec, typed?: string) => {
    const initial = value === MIXED ? "" : editText(value, spec);
    edits.set(id, { text: typed ?? initial, initial, typed: typed !== undefined });
    rebuild();
  };

  const errorText = (ctx: BuildContext, e: NumberExpressionError): string => {
    const at = e.at + 1;
    switch (e.error) {
      case "unexpected":
        return ctx.msg.fields.unexpected({ token: e.token, at });
      case "unknown-name":
        return ctx.msg.fields.unknownName({ token: e.token, at });
      case "unknown-unit":
        return ctx.msg.fields.unknownUnit({ token: e.token, at });
      case "unexpected-end":
        return ctx.msg.fields.unexpectedEnd({ at });
      default:
        return ctx.msg.fields.notFinite;
    }
  };

  /** One number box: shown, scrubbed and stepped, or edited as an expression. */
  const numberBox = (
    ctx: BuildContext,
    o: {
      readonly id: string;
      readonly name: string;
      readonly value: number | Mixed;
      readonly spec: NumberSpec;
      readonly modified: boolean;
      readonly disabled?: Optional<string>;
      readonly axis?: Optional<{ readonly letter: string; readonly color: UiColor }>;
      readonly width?: Optional<number>;
      readonly onEdit: (edit: FieldEdit<number>) => void;
    },
  ): UiNode => {
    const { t } = ctx;
    const { id, spec, value } = o;
    const current = value === MIXED ? 0 : value;
    const evaluate = (text: string, at: number) =>
      evaluateNumberExpression(text, { current: at, unit: spec.unit });
    /** Commits `text`, or answers why it cannot. */
    const commit = (text: string): Optional<NumberExpressionError> => {
      const r = evaluate(text, current);
      if ("error" in r) return r;
      o.onEdit({
        phase: "set",
        apply: (s) => {
          const v = evaluate(text, s);
          return "error" in v ? s : typedValue(spec, v.value);
        },
      });
      return undefined;
    };
    const size =
      o.width === undefined
        ? {}
        : { width: o.width, flexGrow: 0, flexShrink: 0, flexBasis: o.width };
    const axis: UiNode[] = o.axis
      ? [
          {
            key: "axis",
            pointerEvents: "none",
            text: say(ctx, "bodyStrong", o.axis.letter),
            style: { flexShrink: 0, color: o.axis.color },
          },
        ]
      : [];
    const editing = edits.get(id);
    if (editing && !o.disabled) {
      const invalid = editing.error !== undefined;
      return {
        key: "edit",
        role: "textbox",
        name: o.name,
        autoFocus: true,
        textInput: {
          value: editing.text,
          style: textStyle(ctx.t.type.body),
          selectOnFocus: !editing.typed,
          selectionColor: t.color.selection.focused,
          onChange(text) {
            editing.text = text;
            editing.error = undefined;
            rebuild();
          },
          onSubmit(text) {
            if (text !== editing.initial) {
              editing.error = commit(text);
              if (editing.error) {
                rebuild();
                return;
              }
            }
            edits.delete(id);
            refocus.add(id);
            rebuild();
          },
        },
        onBlur() {
          if (edits.get(id) !== editing) return;
          edits.delete(id);
          // A value that cannot be read is dropped, as Esc drops it, with a receipt.
          if (editing.text !== editing.initial && commit(editing.text)) options.reverted?.(o.name);
          rebuild();
        },
        onKeyDown(e: UiKeyEvent) {
          if (e.key !== "ArrowUp" && e.key !== "ArrowDown") return;
          e.stop();
          const r = evaluate(editing.text, current);
          if ("error" in r) return;
          editing.text = editText(
            stepValue(spec, r.value, e.key === "ArrowUp" ? 1 : -1, e.modifiers),
            spec,
          );
          rebuild();
        },
        style: {
          ...inputStyle(ctx, invalid),
          ...size,
          ...(o.axis && { padding: [0, 8, 0, 18] }),
          color: t.color.text.primary,
        },
        variants: { hover: hoverBorder(ctx, invalid), focusVisible: ring(ctx) },
        children: o.axis
          ? [
              {
                ...(axis[0] as UiNode),
                style: { ...axis[0]?.style, position: "absolute", left: 6, top: 4 },
              },
            ]
          : [],
      };
    }

    const soft =
      spec.softMin !== undefined && spec.softMax !== undefined && value !== MIXED
        ? Math.min(1, Math.max(0, (value - spec.softMin) / (spec.softMax - spec.softMin || 1)))
        : undefined;
    const tone = o.disabled
      ? t.color.text.disabled
      : value === MIXED
        ? t.color.text.tertiary
        : o.modified
          ? t.color.text.primary
          : t.color.text.secondary;
    const again = refocus.has(id);
    return {
      key: "box",
      role: "slider",
      name: o.name,
      states: { disabled: o.disabled !== undefined },
      ...(o.disabled !== undefined && { tooltip: { title: o.name, reason: o.disabled } }),
      ...(again && { autoFocus: true }),
      style: {
        ...inputStyle(ctx),
        ...size,
        ...(o.axis && { padding: [0, 5], gap: 3 }),
        ...(!o.disabled && { cursor: "ew-resize" }),
      },
      variants: { hover: hoverBorder(ctx), focusVisible: ring(ctx) },
      ...(!o.disabled &&
        scrubbing(ctx, id, {
          start: current,
          spec,
          emit: (phase, delta, speed) =>
            o.onEdit({
              phase,
              apply: phase === "cancel" ? (s) => s : (s) => scrubValue(spec, s, delta, speed),
            }),
          click: () => startEdit(id, value, spec),
        })),
      onFocus() {
        if (refocus.delete(id)) rebuild();
      },
      onKeyDown(e: UiKeyEvent) {
        if (o.disabled) return;
        if (e.key === "ArrowUp" || e.key === "ArrowDown") {
          e.stop();
          const dir = e.key === "ArrowUp" ? 1 : -1;
          o.onEdit({ phase: "step", apply: (s) => stepValue(spec, s, dir, e.modifiers) });
        } else if (e.chord === "Enter" || e.chord === "F2") {
          e.stop();
          startEdit(id, value, spec);
        } else if (/^[\d.+\-*/]$/.test(e.key) && (e.modifiers & ~1) === 0) {
          e.stop();
          startEdit(id, value, spec, e.key);
        }
      },
      children: [
        ...(soft === undefined
          ? []
          : [
              {
                key: "fill",
                pointerEvents: "none" as const,
                style: {
                  position: "absolute" as const,
                  left: 0,
                  top: 0,
                  bottom: 0,
                  width: `${Math.round(soft * 100)}%` as const,
                  background: t.color.state.press,
                  radius: soft >= 1 ? t.radius.sm : ([t.radius.sm, 0, 0, t.radius.sm] as const),
                },
              },
            ]),
        ...axis,
        {
          key: "value",
          text: say(ctx, "body", value === MIXED ? DASH : formatNumber(value, spec)),
          style: { flexGrow: 1, minWidth: 0, color: tone },
        },
        ...(spec.unit === undefined || value === MIXED
          ? []
          : [
              {
                key: "unit",
                text: say(ctx, "caption", spec.unit),
                style: { flexShrink: 0, color: t.color.text.tertiary },
              },
            ]),
      ],
    };
  };

  /**
   * A field row: label column, control, reset slot, and an error line under them. A row too
   * narrow for the control's `minControl` puts the label on a line above it.
   */
  const row = (
    ctx: BuildContext,
    o: {
      readonly key: string;
      readonly label: string;
      readonly disabled?: Optional<string>;
      readonly control: readonly UiNode[];
      readonly minControl?: Optional<number>;
      readonly label$?: Optional<Partial<UiNode>>;
      readonly labelTail?: Optional<UiNode>;
      readonly reset?: Optional<{ readonly run: () => void; readonly value: string }>;
      readonly error?: Optional<string>;
    },
  ): UiNode => {
    const { t, msg } = ctx;
    const label = say(ctx, "body", o.label);
    return {
      key: o.key,
      style: { flexDirection: "column" },
      children: [
        {
          key: "row",
          style: {
            flexDirection: "row",
            flexWrap: "wrap",
            alignItems: "center",
            padding: [0, t.size.pad.panel],
          },
          children: [
            {
              key: "label-column",
              style: {
                width: labelWidth,
                flexShrink: 0,
                height: t.size.fieldRow,
                flexDirection: "row",
                alignItems: "center",
                gap: 4,
                padding: [0, 8, 0, 0],
              },
              children: [
                {
                  key: "label",
                  ...(!fits(ctx, label, labelWidth - 8 - (o.labelTail ? 20 : 0)) && {
                    tooltip: { title: o.label },
                  }),
                  style: {
                    flexGrow: 1,
                    minWidth: 0,
                    height: "100%",
                    alignItems: "center",
                    flexDirection: "row",
                    color: o.disabled ? t.color.text.disabled : t.color.text.secondary,
                    ...(o.label$ && !o.disabled && { cursor: "ew-resize" }),
                  },
                  ...(!o.disabled && o.label$),
                  children: [
                    {
                      key: "text",
                      text: label,
                      style: { minWidth: 0, flexShrink: 1 },
                    },
                  ],
                },
                ...(o.labelTail ? [o.labelTail] : []),
              ],
            },
            {
              key: "control-slot",
              style: {
                flexGrow: 1,
                flexBasis: 0,
                minWidth: (o.minControl ?? 0) + RESET_SLOT + 4,
                height: t.size.fieldRow,
                flexDirection: "row",
                alignItems: "center",
              },
              children: [
                {
                  key: "control",
                  style: {
                    flexGrow: 1,
                    minWidth: 0,
                    flexDirection: "row",
                    alignItems: "center",
                    gap: 4,
                  },
                  children: o.control,
                },
                {
                  key: "reset-slot",
                  style: {
                    width: RESET_SLOT,
                    height: 20,
                    margin: [0, 0, 0, 4],
                    flexShrink: 0,
                    alignItems: "center",
                    justifyContent: "center",
                  },
                  children:
                    o.reset && !o.disabled
                      ? [
                          {
                            ...icon("reset", t.size.iconSm),
                            key: "reset",
                            role: "button",
                            name: msg.fields.resetToDefault,
                            hitSlop: 2,
                            tooltip: {
                              title: msg.fields.resetToDefault,
                              description: msg.fields.defaultIs({ value: o.reset.value }),
                            },
                            style: {
                              width: 16,
                              height: 20,
                              radius: t.radius.sm,
                              color: t.color.text.tertiary,
                            },
                            variants: {
                              hover: { color: t.color.text.secondary },
                              focusVisible: ring(ctx),
                            },
                            onClick: o.reset.run,
                          },
                        ]
                      : [],
                },
              ],
            },
          ],
        },
        ...(o.error === undefined
          ? []
          : [
              {
                key: "error",
                text: { content: o.error, style: textStyle(ctx.t.type.caption) },
                style: {
                  padding: [
                    0,
                    t.size.pad.panel + RESET_SLOT + 4,
                    4,
                    t.size.pad.panel + labelWidth,
                  ] as const,
                  color: t.color.status.danger,
                },
              },
            ]),
      ],
    };
  };

  const errorOf = (ctx: BuildContext, ids: readonly string[]) => {
    for (const id of ids) {
      const e = edits.get(id)?.error;
      if (e) return errorText(ctx, e);
    }
    return undefined;
  };
  const numberText = (v: number, spec: NumberSpec) =>
    spec.unit === undefined ? formatNumber(v, spec) : `${formatNumber(v, spec)} ${spec.unit}`;

  /** A track with a thumb that a press or drag moves to the pointer; arrows step 1%, Shift 10%. */
  const track = (
    ctx: BuildContext,
    o: {
      readonly id: string;
      readonly name: string;
      /** Where the value sits, 0 to 1; none for a mixed value. */
      readonly at: Optional<number>;
      readonly disabled?: Optional<string>;
      readonly fill?: Optional<UiGradient>;
      readonly onMove: (at: number, phase: FieldPhase) => void;
    },
  ): UiNode => {
    const { t } = ctx;
    const where = (e: UiPointerEvent) => {
      const box = boxOf(e.nodeId);
      return box ? Math.min(1, Math.max(0, (e.x - box.x) / Math.max(1, box.width))) : at;
    };
    const at = Math.min(1, Math.max(0, o.at ?? 0));
    const thick = o.fill ? 8 : 4;
    return {
      key: "track",
      role: "slider",
      name: o.name,
      states: { disabled: o.disabled !== undefined },
      style: { flexGrow: 1, minWidth: 0, height: 16 },
      variants: { focusVisible: ring(ctx) },
      onPointerDown(e) {
        if (e.button !== 0) return;
        held.add(o.id);
        o.onMove(where(e), "drag");
      },
      onDrag(e) {
        if (held.has(o.id)) o.onMove(where(e), "drag");
      },
      onPointerUp(e) {
        if (held.delete(o.id)) o.onMove(where(e), "end");
      },
      onPointerCancel() {
        if (held.delete(o.id)) o.onMove(at, "cancel");
      },
      onKeyDown(e) {
        if (e.key !== "ArrowLeft" && e.key !== "ArrowRight") return;
        e.stop();
        const step = (e.modifiers & 1 ? 0.1 : 0.01) * (e.key === "ArrowLeft" ? -1 : 1);
        o.onMove(Math.min(1, Math.max(0, at + step)), "step");
      },
      children: [
        {
          key: "rail",
          pointerEvents: "none",
          style: {
            position: "absolute",
            left: 0,
            right: 0,
            top: (16 - thick) / 2,
            height: thick,
            radius: thick / 2,
            background: o.fill ?? t.color.surface.control,
          },
        },
        ...(o.fill || o.at === undefined
          ? []
          : [
              {
                key: "fill",
                pointerEvents: "none" as const,
                style: {
                  position: "absolute" as const,
                  left: 0,
                  top: 6,
                  height: 4,
                  width: `${at * 100}%` as const,
                  radius: 2,
                  background: o.disabled ? t.color.text.disabled : t.color.text.tertiary,
                },
              },
            ]),
        {
          key: "thumb",
          pointerEvents: "none",
          visible: o.at !== undefined,
          style: {
            position: "absolute",
            top: o.fill ? 0 : 2,
            left: `${at * 100}%`,
            margin: [0, 0, 0, -6],
            width: 12,
            height: o.fill ? 16 : 12,
            radius: o.fill ? 3 : 6,
            ...(o.fill
              ? { border: { width: 2, color: t.color.text.primary } }
              : { background: o.disabled ? t.color.text.disabled : t.color.text.primary }),
            shadows: [
              { x: 0, y: 0, blur: 0, spread: o.fill ? 1 : 2, color: t.color.surface.panel },
            ],
          },
        },
      ],
    };
  };

  /**
   * A dropdown's options as a menu under it, as wide as it, closed as menus are. Its options are
   * values, not Editor Commands, so it is a list of its own rather than a command menu.
   */
  const optionList = (
    ctx: BuildContext,
    key: string,
    anchor: string,
    children: readonly UiNode[],
  ): UiNode => {
    const { t } = ctx;
    return {
      key: "options",
      role: "menu",
      presence: "fade-slide",
      portal: {
        layer: "overlay",
        anchor: { to: anchor, placement: "bottom-start", offset: 4, matchAnchorWidth: true },
        onDismiss() {
          open.delete(key);
          rebuild();
        },
      },
      style: {
        flexDirection: "column",
        padding: [t.space[1], 0],
        radius: t.radius.md,
        background: t.color.surface.overlay,
        border: { width: t.stroke.hairline, color: t.color.border.default },
        ...elevationStyle(t, "mid"),
      },
      children,
    };
  };

  const fields: Fields = {
    text(ctx, spec) {
      const { t } = ctx;
      const value = spec.value === MIXED ? "" : spec.value;
      const commit = (text: string) => {
        drafts.delete(spec.key);
        if (text === value && spec.value !== MIXED) return;
        spec.onEdit({ phase: "set", apply: () => text });
        rebuild();
      };
      return row(ctx, {
        key: spec.key,
        label: spec.label,
        disabled: spec.disabled,
        ...(spec.default !== undefined &&
          !same(spec.value, spec.default) && {
            reset: { run: () => commit(spec.default as string), value: spec.default },
          }),
        control: [
          {
            key: "input",
            role: "textbox",
            name: spec.label,
            states: { disabled: spec.disabled !== undefined },
            ...(spec.disabled !== undefined && {
              tooltip: { title: spec.label, reason: spec.disabled },
            }),
            textInput: {
              value,
              style: textStyle(ctx.t.type.body),
              selectionColor: t.color.selection.focused,
              placeholder: spec.value === MIXED ? DASH : spec.placeholder,
              onChange: (text) => drafts.set(spec.key, text),
              onSubmit: commit,
            },
            onBlur() {
              const draft = drafts.get(spec.key);
              if (draft !== undefined) commit(draft);
            },
            style: {
              ...inputStyle(ctx),
              color: spec.disabled
                ? t.color.text.disabled
                : same(spec.value, spec.default)
                  ? t.color.text.secondary
                  : t.color.text.primary,
            },
            variants: { hover: hoverBorder(ctx), focusVisible: ring(ctx) },
          },
        ],
      });
    },

    number(ctx, spec) {
      const n = spec.number ?? {};
      const modified = spec.default !== undefined && !same(spec.value, spec.default);
      return row(ctx, {
        key: spec.key,
        label: spec.label,
        disabled: spec.disabled,
        label$: scrubbing(ctx, `${spec.key}/label`, {
          start: spec.value === MIXED ? 0 : spec.value,
          spec: n,
          emit: (phase, delta, speed) =>
            spec.onEdit({
              phase,
              apply: phase === "cancel" ? (s) => s : (s) => scrubValue(n, s, delta, speed),
            }),
          click: () => startEdit(spec.key, spec.value, n),
        }),
        ...(modified &&
          spec.default !== undefined && {
            reset: {
              run: () => spec.onEdit({ phase: "set", apply: () => spec.default as number }),
              value: numberText(spec.default, n),
            },
          }),
        error: errorOf(ctx, [spec.key]),
        control: [
          numberBox(ctx, {
            id: spec.key,
            name: spec.label,
            value: spec.value,
            spec: n,
            modified,
            disabled: spec.disabled,
            onEdit: spec.onEdit,
          }),
        ],
      });
    },

    vector(ctx, spec) {
      const { t, msg } = ctx;
      const n = spec.number ?? {};
      const def = spec.default;
      const ids = spec.value.map((_, i) => `${spec.key}/${i}`);
      const colors = [t.color.axis.x, t.color.axis.y, t.color.axis.z, t.color.text.tertiary];
      const locked = spec.lock?.on === true;
      /** Component `i` set to `v`; with the ratio locked the others scale with it. */
      const withComponent = (s: readonly number[], i: number, v: number): readonly number[] => {
        const from = s[i] as number;
        if (!locked || from === 0) return s.map((c, j) => (j === i ? v : c));
        return s.map((c, j) => (j === i ? v : shortestF32((c * v) / from)));
      };
      const first = spec.value.find((v) => v !== MIXED) ?? 0;
      const modified = spec.value.map((v, i) => def !== undefined && v !== MIXED && v !== def[i]);
      const lock = spec.lock;
      return row(ctx, {
        key: spec.key,
        label: spec.label,
        disabled: spec.disabled,
        label$: scrubbing(ctx, `${spec.key}/label`, {
          start: first,
          spec: n,
          emit: (phase, delta, speed) =>
            spec.onEdit({
              phase,
              apply:
                phase === "cancel" ? (s) => s : (s) => s.map((c) => scrubValue(n, c, delta, speed)),
            }),
          click: () => startEdit(ids[0] as string, spec.value[0] ?? 0, n),
        }),
        ...(lock && {
          labelTail: {
            ...icon(locked ? "link" : "unlink", t.size.iconSm),
            key: "lock",
            role: "button",
            name: msg.fields.lockProportions,
            states: { checked: locked, disabled: spec.disabled !== undefined },
            tooltip: { title: msg.fields.lockProportions },
            hitSlop: 2,
            style: {
              width: 16,
              height: 20,
              flexShrink: 0,
              radius: t.radius.sm,
              color: locked ? t.color.accent.base : t.color.text.tertiary,
              ...(locked && { background: t.color.state.press }),
            },
            variants: {
              hover: { color: locked ? t.color.accent.base : t.color.text.secondary },
              focusVisible: ring(ctx),
            },
            onClick: lock.onToggle,
          },
        }),
        ...(def !== undefined &&
          (modified.some(Boolean) || spec.value.includes(MIXED)) && {
            reset: {
              run: () => spec.onEdit({ phase: "set", apply: () => def }),
              value: def.map((v) => formatNumber(v, n)).join(", "),
            },
          }),
        error: errorOf(ctx, ids),
        minControl: spec.value.length * (MIN_COMPONENT + 4) - 4,
        control: spec.value.map((v, i) => ({
          key: `c${i}`,
          style: { flexGrow: 1, flexBasis: 0, minWidth: MIN_COMPONENT, flexDirection: "row" },
          children: [
            numberBox(ctx, {
              id: ids[i] as string,
              name: `${spec.label} ${AXES[i]}`,
              value: v,
              spec: n,
              modified: modified[i] === true,
              disabled: spec.disabled,
              axis: { letter: AXES[i] as string, color: colors[i] as UiColor },
              onEdit: (edit) =>
                spec.onEdit({
                  phase: edit.phase,
                  apply: (s) => withComponent(s, i, edit.apply(s[i] as number)),
                }),
            }),
          ],
        })),
      });
    },

    checkbox(ctx, spec) {
      const { t } = ctx;
      const on = spec.value;
      const tone = spec.disabled ? t.color.text.disabled : t.color.text.primary;
      return row(ctx, {
        key: spec.key,
        label: spec.label,
        disabled: spec.disabled,
        control: [
          {
            key: "check",
            role: "checkbox",
            name: spec.label,
            states: { checked: on === MIXED ? "mixed" : on, disabled: spec.disabled !== undefined },
            ...(spec.disabled !== undefined && {
              tooltip: { title: spec.label, reason: spec.disabled },
            }),
            hitSlop: 3,
            style: {
              width: t.size.checkbox,
              height: t.size.checkbox,
              radius: t.radius.xs,
              alignItems: "center",
              justifyContent: "center",
              background: t.color.surface.input,
              border: { width: t.stroke.hairline, color: t.color.border.strong },
              color: tone,
            },
            variants: {
              hover: { background: composite(t.color.state.hover, t.color.surface.input) },
              focusVisible: ring(ctx),
            },
            onClick: () => spec.onEdit({ phase: "set", apply: () => on !== true }),
            children:
              on === true
                ? [{ ...icon("check", t.size.iconXs), key: "mark" }]
                : on === MIXED
                  ? [{ key: "mark", style: { width: 8, height: 2, radius: 1, background: tone } }]
                  : [],
          },
        ],
      });
    },

    toggle(ctx, spec) {
      const { t } = ctx;
      const on = spec.value;
      const knob = spec.disabled
        ? t.color.text.disabled
        : on === true
          ? t.color.accent.base
          : on === MIXED
            ? t.color.text.tertiary
            : t.color.text.secondary;
      return row(ctx, {
        key: spec.key,
        label: spec.label,
        disabled: spec.disabled,
        control: [
          {
            key: "switch",
            role: "switch",
            name: spec.label,
            states: { checked: on === MIXED ? "mixed" : on, disabled: spec.disabled !== undefined },
            ...(spec.disabled !== undefined && {
              tooltip: { title: spec.label, reason: spec.disabled },
            }),
            hitSlop: 2,
            style: {
              width: 28,
              height: 16,
              radius: t.radius.full,
              flexDirection: "row",
              alignItems: "center",
              justifyContent: on === true ? "end" : on === MIXED ? "center" : "start",
              padding: [0, 2],
              background: on === true ? t.color.state.press : t.color.surface.control,
            },
            variants: {
              hover: {
                background: composite(
                  t.color.state.hover,
                  on === true ? t.color.state.press : t.color.surface.control,
                ),
              },
              focusVisible: ring(ctx),
            },
            onClick: () => spec.onEdit({ phase: "set", apply: () => on !== true }),
            children: [
              { key: "knob", style: { width: 12, height: 12, radius: 6, background: knob } },
            ],
          },
        ],
      });
    },

    dropdown(ctx, spec) {
      const { t } = ctx;
      const anchor = open.get(spec.key);
      const shown = spec.options.find((o) => o.value === spec.value)?.label;
      return row(ctx, {
        key: spec.key,
        label: spec.label,
        disabled: spec.disabled,
        ...(spec.default !== undefined &&
          !same(spec.value, spec.default) && {
            reset: {
              run: () => spec.onEdit({ phase: "set", apply: () => spec.default as string }),
              value: spec.options.find((o) => o.value === spec.default)?.label ?? spec.default,
            },
          }),
        control: [
          {
            key: "dropdown",
            role: "button",
            name: spec.label,
            states: { expanded: anchor !== undefined, disabled: spec.disabled !== undefined },
            ...(spec.disabled !== undefined && {
              tooltip: { title: spec.label, reason: spec.disabled },
            }),
            style: {
              height: t.size.control,
              flexGrow: 1,
              minWidth: 0,
              flexDirection: "row",
              alignItems: "center",
              gap: 4,
              padding: [0, 4, 0, 8],
              radius: t.radius.sm,
              background: t.component.button.fill,
              color: spec.disabled ? t.color.text.disabled : t.color.text.primary,
            },
            variants: { hover: { background: t.component.button.hover }, focusVisible: ring(ctx) },
            onClick(e) {
              if (anchor === undefined) open.set(spec.key, e.nodeId);
              else open.delete(spec.key);
              rebuild();
            },
            children: [
              {
                key: "value",
                text: say(ctx, "body", spec.value === MIXED ? DASH : (shown ?? spec.value)),
                style: {
                  flexGrow: 1,
                  minWidth: 0,
                  ...(spec.value === MIXED && { color: t.color.text.tertiary }),
                },
              },
              {
                ...icon("chevron-down", t.size.iconSm),
                key: "chevron",
                style: { flexShrink: 0, color: t.color.text.tertiary },
              },
              ...(anchor === undefined
                ? []
                : [
                    optionList(
                      ctx,
                      spec.key,
                      anchor,
                      spec.options.map((option) => {
                        const current = option.value === spec.value;
                        return {
                          key: option.value,
                          role: "menuitem" as const,
                          name: option.label,
                          autoFocus: current,
                          style: {
                            height: t.size.row,
                            flexDirection: "row" as const,
                            alignItems: "center" as const,
                            gap: 4,
                            padding: [0, t.space[2], 0, t.space[1]] as const,
                            color: t.color.text.primary,
                            // The current value shows highlighted as the list opens.
                            ...(current && { background: t.color.state.press }),
                          },
                          variants: {
                            hover: { background: t.color.state.hover },
                            focusVisible: { background: t.color.state.press },
                          },
                          onClick() {
                            open.delete(spec.key);
                            spec.onEdit({ phase: "set", apply: () => option.value });
                            rebuild();
                          },
                          children: [
                            {
                              key: "mark",
                              style: {
                                width: 16,
                                height: 16,
                                flexShrink: 0,
                                color: t.color.text.secondary,
                              },
                              ...(current && {
                                children: [{ ...icon("check", t.size.iconSm), key: "check" }],
                              }),
                            },
                            { key: "label", text: say(ctx, "body", option.label) },
                          ],
                        };
                      }),
                    ),
                  ]),
            ],
          },
        ],
      });
    },

    color(ctx, spec) {
      const { t, msg } = ctx;
      const anchor = open.get(spec.key);
      const value = spec.value === MIXED ? undefined : spec.value;
      const hex = !value
        ? ""
        : spec.format === "oklch"
          ? oklchText(value)
          : colorText(value)
              .slice(0, value[3] < 1 ? 9 : 7)
              .toUpperCase();
      const [l, c, h] = value ? toOklch(value) : [0, 0, 0];
      const alpha = value?.[3] ?? 1;
      const set = (phase: FieldPhase, color: UiColor) => {
        spec.onEdit({ phase, apply: phase === "cancel" ? (s) => s : () => color });
        rebuild();
      };
      const swatch = (size: number): UiNode => ({
        key: "swatch",
        pointerEvents: "none",
        style: {
          width: size,
          height: size,
          flexShrink: 0,
          radius: size > 16 ? t.radius.sm : t.radius.xs,
          background: value ?? t.color.surface.control,
          border: { width: t.stroke.hairline, color: t.color.border.default },
        },
      });
      const channel = (
        key: string,
        name: string,
        at: number,
        max: number,
        stops: readonly UiColor[],
        to: (v: number) => UiColor,
        n: NumberSpec,
      ): UiNode => ({
        key,
        style: { height: t.size.fieldRow, flexDirection: "row", alignItems: "center", gap: 8 },
        children: [
          {
            key: "name",
            text: say(ctx, "body", name),
            style: { width: 12, flexShrink: 0, color: t.color.text.secondary },
          },
          track(ctx, {
            id: `${spec.key}/${key}/track`,
            name,
            at: at / max,
            fill: {
              kind: "linear",
              angle: 90,
              space: "oklab",
              stops: stops.map((color, i) => ({ offset: i / (stops.length - 1), color })),
            },
            onMove: (v, phase) => set(phase, to(v * max)),
          }),
          numberBox(ctx, {
            id: `${spec.key}/${key}`,
            name,
            value: value ? Number(at.toFixed(n.decimals ?? (key === "h" ? 0 : 2))) : MIXED,
            spec: n,
            modified: true,
            width: 56,
            onEdit(edit) {
              const id = `${spec.key}/${key}`;
              const from = began.get(id) ?? at;
              if (edit.phase === "drag") began.set(id, from);
              else began.delete(id);
              set(edit.phase === "step" ? "set" : edit.phase, to(edit.apply(from)));
            },
          }),
        ],
      });
      const hues = Array.from({ length: 13 }, (_, i) => oklch(l, c, i * 30));
      return row(ctx, {
        key: spec.key,
        label: spec.label,
        disabled: spec.disabled,
        ...(spec.default !== undefined &&
          !same(spec.value, spec.default) && {
            reset: {
              run: () => spec.onEdit({ phase: "set", apply: () => spec.default as UiColor }),
              value: colorText(spec.default).slice(0, 7),
            },
          }),
        control: [
          {
            key: "color",
            role: "button",
            name: spec.label,
            states: { expanded: anchor !== undefined, disabled: spec.disabled !== undefined },
            ...(spec.disabled !== undefined && {
              tooltip: { title: spec.label, reason: spec.disabled },
            }),
            style: { ...inputStyle(ctx), padding: [0, 8, 0, 4], gap: 8 },
            variants: { hover: hoverBorder(ctx), focusVisible: ring(ctx) },
            onClick(e) {
              if (anchor === undefined) {
                open.set(spec.key, e.nodeId);
                if (value) openedWith.set(spec.key, value);
              } else open.delete(spec.key);
              rebuild();
            },
            children: [
              swatch(16),
              {
                key: "hex",
                text: say(ctx, "body", value ? hex : DASH),
                style: {
                  flexGrow: 1,
                  minWidth: 0,
                  color: spec.disabled
                    ? t.color.text.disabled
                    : value
                      ? same(spec.value, spec.default) || spec.default === undefined
                        ? t.color.text.secondary
                        : t.color.text.primary
                      : t.color.text.tertiary,
                },
              },
              ...(anchor === undefined
                ? []
                : [
                    popover(ctx, {
                      key: "picker",
                      anchor,
                      onClose(revert) {
                        const was = openedWith.get(spec.key);
                        open.delete(spec.key);
                        openedWith.delete(spec.key);
                        if (revert && was) spec.onEdit({ phase: "set", apply: () => was });
                        rebuild();
                      },
                      children: [
                        {
                          key: "head",
                          style: {
                            // The picker's width; the channel rows stretch to it.
                            width: 264,
                            margin: [0, 0, 4, 0],
                            height: t.size.fieldRow,
                            flexDirection: "row",
                            alignItems: "center",
                            gap: 8,
                          },
                          children: [
                            swatch(24),
                            {
                              key: "hex",
                              role: "textbox",
                              name: spec.label,
                              textInput: {
                                value: hex,
                                style: textStyle(ctx.t.type.body),
                                selectionColor: t.color.selection.focused,
                                onSubmit(text) {
                                  const parsed = parseColor(text);
                                  if (parsed) set("set", parsed);
                                },
                              },
                              style: { ...inputStyle(ctx), color: t.color.text.primary },
                              variants: { hover: hoverBorder(ctx), focusVisible: ring(ctx) },
                            },
                            ...(spec.format === "oklch" && value
                              ? [
                                  {
                                    key: "hex-too",
                                    role: "textbox" as const,
                                    name: msg.fields.hex,
                                    textInput: {
                                      value: colorText(value)
                                        .slice(0, value[3] < 1 ? 9 : 7)
                                        .toUpperCase(),
                                      style: textStyle(ctx.t.type.body),
                                      selectionColor: t.color.selection.focused,
                                      onSubmit(text: string) {
                                        const parsed = parseColor(text);
                                        if (parsed) set("set", parsed);
                                      },
                                    },
                                    style: {
                                      ...inputStyle(ctx),
                                      width: 72,
                                      flexGrow: 0,
                                      flexShrink: 0,
                                      color: t.color.text.primary,
                                    },
                                    variants: { hover: hoverBorder(ctx), focusVisible: ring(ctx) },
                                  },
                                ]
                              : []),
                          ],
                        },
                        channel(
                          "l",
                          msg.fields.lightness,
                          l,
                          1,
                          [oklch(0, c, h), oklch(1, c, h)],
                          (v) => oklch(v, c, h, alpha),
                          { min: 0, max: 1 },
                        ),
                        channel(
                          "c",
                          msg.fields.chroma,
                          c,
                          0.37,
                          [oklch(l, 0, h), oklch(l, 0.37, h)],
                          (v) => oklch(l, v, h, alpha),
                          { min: 0, decimals: 3 },
                        ),
                        channel(
                          "h",
                          msg.fields.hue,
                          h,
                          360,
                          hues,
                          (v) => oklch(l, c, ((v % 360) + 360) % 360, alpha),
                          { min: 0, max: 360, integer: true },
                        ),
                      ],
                    }),
                  ]),
            ],
          },
        ],
      });
    },

    asset(ctx, spec) {
      const { t, msg } = ctx;
      const { look, onPaste } = spec;
      const asset = spec.value === MIXED ? undefined : spec.asset;
      const missing = asset?.missing === true;
      const type = (asset?.look ?? look).label(msg);
      const shown = asset?.name ?? (spec.value === MIXED ? DASH : msg.inspector.none);
      const color = spec.disabled
        ? t.color.text.disabled
        : missing
          ? t.color.status.danger
          : asset === undefined
            ? t.color.text.tertiary
            : same(spec.value, spec.default)
              ? t.color.text.secondary
              : t.color.text.primary;
      const folder = asset?.folder?.(msg);
      /** A reference to the first dragged Asset of the field's kind. */
      const dragged = (payload: UiDragPayload) => {
        const assets = assetsOf(payload);
        const path = assets?.paths.find((_, i) => assets.kinds[i] === spec.assetKind);
        return path === undefined ? undefined : `${spec.assetKind}:${path}`;
      };
      const drop: UiDrop = {
        accept: (payload) => (dragged(payload) === undefined ? undefined : "link"),
        onDrop(payload) {
          const ref = dragged(payload);
          if (ref !== undefined) spec.onEdit({ phase: "set", apply: () => ref });
        },
      };
      return row(ctx, {
        key: spec.key,
        label: spec.label,
        disabled: spec.disabled,
        ...(spec.default !== undefined &&
          !same(spec.value, spec.default) && {
            reset: {
              run: () => spec.onEdit({ phase: "set", apply: () => spec.default ?? null }),
              value: spec.default ?? DASH,
            },
          }),
        control: [
          {
            key: "asset",
            role: "button",
            name: msg.fields.reference({
              label: spec.label,
              asset: msg.assets.typed({
                name: missing ? msg.inspector.missingAsset({ id: shown }) : shown,
                type,
              }),
            }),
            states: { disabled: spec.disabled !== undefined },
            tooltip: {
              title: missing ? msg.inspector.missing : (asset?.name ?? msg.inspector.pickAsset),
              description: type,
              ...(asset && {
                data:
                  asset.path === undefined && typeof spec.value === "string"
                    ? [spec.value]
                    : [asset.path, asset.id].filter((line) => line !== undefined),
              }),
              ...(spec.disabled !== undefined && { reason: spec.disabled }),
            },
            style: {
              ...inputStyle(ctx),
              position: "relative",
              padding: [0, 4, 0, 8 + STRIPE],
              overflow: "clip",
            },
            variants: {
              hover: hoverBorder(ctx),
              focusVisible: ring(ctx),
              dropTarget: {
                background: t.color.accent.muted,
                border: { width: t.stroke.hairline, color: t.color.accent.base },
              },
            },
            onClick: (e) => !spec.disabled && spec.onPick(e.nodeId),
            ...(!spec.disabled && { drop }),
            ...(!spec.disabled &&
              onPaste && {
                onKeyDown(e: UiKeyEvent) {
                  if (e.chord !== "Ctrl+V") return;
                  e.stop();
                  void options
                    .surface()
                    ?.paste()
                    .then((text) => onPaste(text));
                },
              }),
            children: [
              {
                key: "stripe",
                style: {
                  position: "absolute",
                  left: 0,
                  top: 0,
                  bottom: 0,
                  width: STRIPE,
                  background: t.color.assetType[look.hue],
                },
              },
              ...(spec.thumbnail && asset
                ? [
                    {
                      key: "thumbnail",
                      image: { source: spec.thumbnail, fit: "contain" as const },
                      style: { width: 16, height: 16, flexShrink: 0, radius: 2 },
                    },
                  ]
                : []),
              {
                ...icon((asset?.look ?? look).icon, t.size.iconSm),
                key: "icon",
                style: {
                  flexShrink: 0,
                  color: missing ? t.color.status.danger : t.color.text.tertiary,
                },
              },
              {
                key: "names",
                // One line tall: "Missing" wraps out of sight where it does not fit whole, the folder where less than a few letters of it fit.
                style: {
                  flexGrow: 1,
                  flexShrink: 1,
                  flexBasis: 0,
                  minWidth: 0,
                  height: t.type.body.lineHeight,
                  flexDirection: "row",
                  flexWrap: "wrap",
                  alignItems: "center",
                  gap: 6,
                  overflow: "clip",
                },
                children: [
                  {
                    key: "text",
                    text: {
                      ...say(ctx, missing ? "caption" : "body", shown),
                      overflow: "ellipsis-middle",
                      maxLines: 1,
                    },
                    style: { maxWidth: "100%", flexShrink: 1, minWidth: 0, color },
                  },
                  ...(missing
                    ? [
                        {
                          key: "missing",
                          text: {
                            content: msg.inspector.missing,
                            style: textStyle(t.type.caption),
                          },
                          style: { flexShrink: 0, color },
                        },
                      ]
                    : []),
                  ...(folder === undefined
                    ? []
                    : [
                        {
                          key: "folder",
                          text: {
                            ...say(ctx, "caption", folder),
                            overflow: "ellipsis" as const,
                            maxLines: 1,
                          },
                          style: {
                            flexGrow: 1,
                            flexBasis: FOLDER,
                            minWidth: 0,
                            height: t.type.body.lineHeight,
                            color: t.color.text.tertiary,
                          },
                        },
                      ]),
                ],
              },
              {
                ...icon("pick-entity", t.size.iconSm),
                key: "pick",
                style: { flexShrink: 0, color: t.color.text.tertiary },
              },
            ],
          },
        ],
      });
    },

    slider(ctx, spec) {
      const n: NumberSpec = {
        min: spec.min,
        max: spec.max,
        softMin: spec.min,
        softMax: spec.max,
        ...spec.number,
      };
      const value = spec.value === MIXED ? undefined : spec.value;
      const modified = spec.default !== undefined && !same(spec.value, spec.default);
      const span = spec.max - spec.min || 1;
      return row(ctx, {
        key: spec.key,
        label: spec.label,
        disabled: spec.disabled,
        ...(modified &&
          spec.default !== undefined && {
            reset: {
              run: () => spec.onEdit({ phase: "set", apply: () => spec.default as number }),
              value: numberText(spec.default, n),
            },
          }),
        error: errorOf(ctx, [spec.key]),
        control: [
          track(ctx, {
            id: `${spec.key}/track`,
            name: spec.label,
            at: value === undefined ? undefined : (value - spec.min) / span,
            disabled: spec.disabled,
            onMove: (at, phase) =>
              spec.onEdit({
                phase,
                apply:
                  phase === "cancel"
                    ? (s) => s
                    : () => scrubValue(n, spec.min, at * span, span / 200),
              }),
          }),
          numberBox(ctx, {
            id: spec.key,
            name: spec.label,
            value: spec.value,
            spec: { ...n, softMin: undefined, softMax: undefined },
            modified,
            disabled: spec.disabled,
            width: 56,
            onEdit: spec.onEdit,
          }),
        ],
      });
    },
  };
  return fields;
}
