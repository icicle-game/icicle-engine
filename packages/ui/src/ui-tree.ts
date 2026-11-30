import type { JsonValue, Nullable, Optional } from "@icicle-engine/core";
import type { TextEngine, TextLayout, TextStyle } from "@icicle-engine/text";
import { UiAnimationStore } from "./animation.ts";
import { iconCodePoint, type UiIcon } from "./icons/icon.ts";
import type { UiInputState, UiInteractionController } from "./interaction.ts";
import {
  type ComputedLayout,
  computeLayout,
  type DimensionValue,
  intersectRects,
  type LayoutNode,
  type LayoutRect,
  type LayoutStyle,
  resolveEdges,
} from "./layout.ts";
import {
  fitRadii,
  intersectClip,
  outlineRect,
  type Radii,
  type Sides,
  snapLine,
  snapRect,
  snapShadow,
  snapStroke,
  type UiClip,
  type UiGradient,
  UiImageFlag,
  type UiInstanceList,
  type UiShadow,
} from "./paint.ts";
import type { GlyphAtlas } from "./text/glyph-atlas.ts";
import { paintTextLayout } from "./text/text-run.ts";
import { fitImage, type UiImage, type UiImageResolver } from "./ui-image.ts";
import {
  clampScroll,
  onScrollbar,
  SCROLLBAR,
  scrollAt,
  scrollRange,
  scrollThumb,
  type UiScrollState,
} from "./ui-scroll.ts";
import { layoutUiText, type UiText, uiTextMeasure } from "./ui-text.ts";

/** `sans` is the Text Engine's `ui` family. */
export type UiFontFamily = "sans" | "mono";
/** wght 400, 500 and 600. */
export type UiFontWeight = "normal" | "semibold" | "bold";

/** sRGB RGBA color with components in `[0, 1]`. */
export type UiColor = readonly [number, number, number, number];

export type UiRole =
  | "button"
  | "checkbox"
  | "radio"
  | "switch"
  | "slider"
  | "textbox"
  | "list"
  | "listitem"
  | "tree"
  | "treeitem"
  | "grid"
  | "gridcell"
  | "menu"
  | "menuitem"
  | "tablist"
  | "tab"
  | "toolbar"
  | "radiogroup"
  | "dialog"
  | "tooltip"
  | "separator"
  | "image"
  | "group";

/** UI Layers in paint order; every layer but `base` holds only Portals. */
export const UI_LAYERS = ["base", "overlay", "toast", "tooltip", "drag"] as const;
export type UiLayer = (typeof UI_LAYERS)[number];

/** Anti-aliased GPU vector polyline stroke drawn in node-local coordinates `(0..width, 0..height)`. */
export interface UiVectorStroke {
  readonly points: readonly (readonly [number, number])[];
  readonly width?: Optional<number>;
  readonly color?: Optional<UiColor>;
  readonly closed?: Optional<boolean>;
  /** Line ends; round by default. */
  readonly cap?: Optional<"round" | "butt">;
  /** `"quadratic"` reads `points` as start, control, end, control, end, ... of quadratic Beziers. */
  readonly curve?: Optional<"quadratic">;
}

/** Nine-slice border insets in pixels relative to the source texture. */
export interface UiNineSlice {
  readonly left: number;
  readonly top: number;
  readonly right: number;
  readonly bottom: number;
  readonly texWidth?: Optional<number>;
  readonly texHeight?: Optional<number>;
}

/** What a node paints; the only properties state variants may change, so they never relayout. */
export interface UiPaintStyle {
  /** A color or gradient fill. */
  readonly background?: Optional<UiColor | UiGradient>;
  /** An inside border, one width or per side: top, right, bottom, left. */
  readonly border?: Optional<{
    readonly width: number | readonly [number, number, number, number];
    readonly color: UiColor;
  }>;
  /** Corner radius, or per corner: top-left, top-right, bottom-right, bottom-left. */
  readonly radius?: Optional<number | readonly [number, number, number, number]>;
  /** A ring drawn `offset` outside the box, like a focus ring. */
  readonly outline?: Optional<{
    readonly width: number;
    readonly offset: number;
    readonly color: UiColor;
  }>;
  /** CSS `box-shadow` layers, drawn bottom-up in array order. */
  readonly shadows?: Optional<readonly UiShadow[]>;
  /** Blur radius in logical pixels of what is drawn behind the box (viewport chrome only). */
  readonly backdropBlur?: Optional<number>;
  readonly opacity?: Optional<number>;
  /** Text and icon color. */
  readonly color?: Optional<UiColor>;
  /** The thumb of an `overflow: "scroll"` box's overlay scrollbars. */
  readonly scrollbarColor?: Optional<UiColor>;
}

export interface UiStyle extends LayoutStyle, UiPaintStyle {
  readonly cursor?: Optional<string>;
}

/**
 * Paint style applied over `style` while the node is on the hover path, pressed, the accepting
 * target of a drag or has visible focus, in that order.
 */
export interface UiVariants {
  readonly hover?: Optional<UiPaintStyle>;
  readonly press?: Optional<UiPaintStyle>;
  readonly dropTarget?: Optional<UiPaintStyle>;
  readonly focusVisible?: Optional<UiPaintStyle>;
}

export interface UiStates {
  readonly selected?: Optional<boolean>;
  readonly checked?: Optional<boolean | "mixed">;
  readonly expanded?: Optional<boolean>;
  readonly disabled?: Optional<boolean>;
}

/** An editable text value; the text being typed lives in the tree's state store. */
export interface UiTextInput {
  readonly value: string;
  /** How the value and placeholder look; 14 px `ui` by default. */
  readonly style?: Optional<TextStyle>;
  readonly placeholder?: Optional<string>;
  /** Wraps at the box and takes Enter as a line break; Up and Down move between lines. */
  readonly multiline?: Optional<boolean>;
  /** The fill behind selected text. */
  readonly selectionColor?: Optional<UiColor>;
  /**
   * Whether taking the focus selects all the text: true even from a press, false never; by
   * default only when the focus came from the keyboard.
   */
  readonly selectOnFocus?: Optional<boolean>;
  readonly onChange?: Optional<(value: string) => void>;
  /** Enter in a single-line field. */
  readonly onSubmit?: Optional<(value: string) => void>;
  /** Esc, in place of putting back the text the field had when it took the focus and leaving it. */
  readonly onEscape?: Optional<() => void>;
}

export type UiDropEffect = "move" | "copy" | "link";

/** What a drag carries: JSON, since where it lands ends up as protocol calls. */
export interface UiDragPayload {
  readonly kind: string;
  readonly data: JsonValue;
  readonly label: string;
}

/** A drop target's answer to a payload over it, with what it draws for it. */
export interface UiDropAcceptance {
  readonly effect: UiDropEffect;
  /** What the target draws, such as where its insertion line goes; read back from the drag state. */
  readonly feedback?: Optional<JsonValue>;
  /** Hides the drag preview while over this target, which draws its own marker. */
  readonly hidePreview?: Optional<boolean>;
}

export interface UiDrag {
  readonly payload: () => UiDragPayload;
  /** What follows the pointer on the `drag` layer; a capsule with the label by default. */
  readonly preview?: Optional<() => UiNode>;
}

export interface UiDrop {
  /** Nothing refuses the payload; `at` is the pointer in window logical pixels. */
  readonly accept: (
    payload: UiDragPayload,
    at: readonly [number, number],
  ) => Optional<UiDropEffect | UiDropAcceptance>;
  readonly onDrop: (
    payload: UiDragPayload,
    at: readonly [number, number],
    effect: UiDropEffect,
  ) => void;
}

/** A dwell timer: `onIntent` runs once the pointer has stayed on the node for `delay` ms. */
export interface UiHoverIntent {
  readonly delay: number;
  readonly onIntent: () => void;
  /** Runs only while something is dragged, such as switching to a tab dragged over; never otherwise. */
  readonly duringDrag?: Optional<boolean>;
  /**
   * The id of the submenu this node opened: while the pointer heads from the node toward it, the
   * nodes it crosses on the way start no timers.
   */
  readonly safeTriangle?: Optional<string>;
}

/** Why a Portal is asked to close. */
export type UiDismissReason = "anchor" | "escape" | "outside" | "tab" | "blur";

export type UiPlacement =
  | "bottom-start"
  | "bottom"
  | "bottom-end"
  | "top-start"
  | "top"
  | "top-end"
  | "right-start"
  | "right"
  | "left-start"
  | "left";

/**
 * Lifts a node out of its parent's layout into its own root on a higher UI Layer, above the
 * Portals opened before it there, without its ancestors' clip.
 */
export interface UiPortal {
  readonly layer: Exclude<UiLayer, "base">;
  readonly anchor?: Optional<{
    /** A node id, or a point in window logical pixels. */
    readonly to: string | readonly [number, number];
    readonly placement: UiPlacement;
    /** Gap to the anchor; 4 by default. */
    readonly offset?: Optional<number>;
    /** Moves to the opposite side when it does not fit; true by default. */
    readonly flip?: Optional<boolean>;
    /** Least distance kept from the window edges; 8 by default. */
    readonly shift?: Optional<number>;
    readonly matchAnchorWidth?: Optional<boolean>;
  }>;
  /** Layers below an open modal Portal get no pointer events; Tab stays inside it. */
  readonly modal?: Optional<boolean>;
  /**
   * Asks the Portal to close: once when the anchor node is gone, and, on the `overlay` layer, for
   * Esc on the top one, a press outside every one, Tab out of a non-modal one or the window's blur.
   */
  readonly onDismiss?: Optional<(reason: UiDismissReason) => void>;
}

export interface UiPointerEvent {
  /** The node whose handler runs. */
  readonly nodeId: string;
  /** The node under the pointer, where the event started bubbling. */
  readonly targetId: string;
  /** The node the press pressed: the nearest interactive node on the path, if any. */
  readonly pressedId: Nullable<string>;
  readonly x: number;
  readonly y: number;
  readonly button: number;
  readonly modifiers: number;
  /** 2 for the second press within 400 ms and 4 px of the first, and so on. */
  readonly clickCount: number;
  /** A click or right click made from the keyboard, such as with Shift+F10 on the focused node. */
  readonly keyboard?: Optional<boolean>;
  /** Stops the event bubbling to the node's ancestors. */
  stop(): void;
  /**
   * Sends the pointer's moves and release to this node until every button is up; `pointerLock`
   * also hides the cursor and gives relative motion, where the Host can.
   */
  capture(options?: { readonly pointerLock?: Optional<boolean> }): void;
}

export interface UiKeyEvent {
  readonly nodeId: string;
  readonly key: string;
  readonly code: string;
  readonly modifiers: number;
  readonly repeat: boolean;
  /** Canonical, such as `Ctrl+Shift+Z`. */
  readonly chord: string;
  stop(): void;
}

export interface UiDragEvent extends UiPointerEvent {
  readonly dx: number;
  readonly dy: number;
  readonly startX: number;
  readonly startY: number;
}

export interface UiWheelEvent {
  readonly nodeId: string;
  readonly x: number;
  readonly y: number;
  readonly dx: number;
  readonly dy: number;
  readonly modifiers: number;
  stop(): void;
}

/** Hover explanation / documentation tooltip attached to any UI node. */
export interface UiTooltip {
  /** Short localized term or title shown in the tooltip header. */
  readonly title: string;
  /** Concise explanation or usage hint shown below the title. */
  readonly description?: Optional<string>;
  /** Optional keyboard shortcut badge (e.g. `"W"`, `"F5"`, `"Ctrl+Z"`). */
  readonly shortcut?: Optional<string>;
  /** Why a disabled control cannot be used; a disabled control without one shows no tooltip. */
  readonly reason?: Optional<string>;
  /** Optional engine API / component / documentation reference. */
  readonly doc?: Optional<string>;
  /** The side of the node it opens on, before flipping to fit; below by default. */
  readonly placement?: Optional<UiPlacement>;
}

/**
 * Fixed-height rows of a scroll container built only where they show: a list, or a grid when
 * `cellWidth` is set. Rows are placed absolutely at their index; `item` gives the row's node.
 */
export interface UiVirtual {
  readonly count: number;
  readonly rowHeight: number;
  readonly cellWidth?: Optional<number>;
  /** Grid only: space between cells both ways. */
  readonly gap?: Optional<number>;
  /** Rows built past each end of the visible ones; 6 for a list, 2 for a grid. */
  readonly overscan?: Optional<number>;
  readonly item: (index: number) => UiNode;
}

/** A vertically scrolling list of `count` rows `rowHeight` tall that builds only the visible ones. */
export function virtualList(options: {
  readonly key: string | number;
  readonly count: number;
  readonly rowHeight: number;
  readonly overscan?: Optional<number>;
  readonly row: (index: number) => UiNode;
  readonly style?: Optional<UiStyle>;
}): UiNode {
  const { key, count, rowHeight, overscan, row, style } = options;
  return {
    key,
    role: "list",
    style: { flexDirection: "column", ...style, overflow: "scroll", scrollAxis: "y" },
    virtual: { count, rowHeight, item: row, ...(overscan === undefined ? {} : { overscan }) },
  };
}

/** A vertically scrolling grid of fixed-size cells, as many columns as fit, built only where it shows. */
export function virtualGrid(options: {
  readonly key: string | number;
  readonly count: number;
  readonly cellWidth: number;
  readonly cellHeight: number;
  readonly gap?: Optional<number>;
  readonly overscan?: Optional<number>;
  readonly cell: (index: number) => UiNode;
  readonly style?: Optional<UiStyle>;
}): UiNode {
  const { key, count, cellWidth, cellHeight, gap = 0, overscan, cell, style } = options;
  return {
    key,
    role: "grid",
    style: { flexDirection: "column", ...style, overflow: "scroll", scrollAxis: "y" },
    virtual: {
      count,
      rowHeight: cellHeight,
      cellWidth,
      gap,
      item: cell,
      ...(overscan === undefined ? {} : { overscan }),
    },
  };
}

/** An immutable description of one UI node; the tree gives it its id when it is mounted. */
export interface UiNode {
  /** Unique among siblings; the index among them by default. */
  readonly key?: Optional<string | number>;
  readonly role?: Optional<UiRole>;
  /** Accessible name; the text by default. */
  readonly name?: Optional<string>;
  readonly style?: Optional<UiStyle>;
  readonly variants?: Optional<UiVariants>;
  readonly states?: Optional<UiStates>;
  readonly text?: Optional<UiText>;
  readonly textInput?: Optional<UiTextInput>;
  /** An image drawn over the node's background, inside its box. */
  readonly image?: Optional<UiImage>;
  /** An icon centered in the node's box; an icon node's intrinsic size is its size tier. */
  readonly icon?: Optional<UiIcon>;
  readonly vectorPaths?: Optional<readonly UiVectorStroke[]>;
  readonly portal?: Optional<UiPortal>;
  /**
   * `"auto"` damps every change of the paint colors and opacity, with `motion.press` into a press
   * and `motion.hover` otherwise; the default for interactive nodes, `"none"` for the rest.
   */
  readonly transition?: Optional<"auto" | "none">;
  /** Springs the painted box from where the last layout put it to the new place, with its subtree. */
  readonly layoutTransition?: Optional<boolean>;
  /**
   * How the node enters and, while `ctx.presence` keeps it mounted, leaves: `"fade-slide"` also
   * moves it 4 px toward its Portal's anchor side.
   */
  readonly presence?: Optional<"fade" | "fade-slide">;
  readonly tooltip?: Optional<UiTooltip>;
  readonly visible?: Optional<boolean>;
  readonly children?: Optional<readonly UiNode[]>;
  /** Rows built at mount for the scroll position, before `children`; see `virtualList`. */
  readonly virtual?: Optional<UiVirtual>;
  /** Whether a press on it presses it; a press goes to the nearest interactive node on the path. */
  readonly interactive?: Optional<boolean>;
  /** `"none"` makes the node and its subtree transparent to the pointer. */
  readonly pointerEvents?: Optional<"auto" | "none">;
  /** Logical pixels the hit area reaches past the box on every side, such as a splitter's. */
  readonly hitSlop?: Optional<number>;
  /** When true, non-primary (middle/right) pointer-down events pass through to nodes behind. */
  readonly primaryButtonOnly?: Optional<boolean>;
  readonly focusable?: Optional<boolean>;
  /** Makes the node a Panel's focus scope: Tab cycles inside it and F6 moves between Panels. */
  readonly panel?: Optional<string>;
  /** The node its Panel focuses when the Panel is entered without a remembered focus. */
  readonly defaultFocus?: Optional<boolean>;
  /** Takes the focus when it appears, such as the first item of a menu opened from the keyboard. */
  readonly autoFocus?: Optional<boolean>;
  readonly drag?: Optional<UiDrag>;
  readonly drop?: Optional<UiDrop>;
  readonly hoverIntent?: Optional<UiHoverIntent>;
  readonly onClick?: Optional<(event: UiPointerEvent) => void>;
  readonly onRightClick?: Optional<(event: UiPointerEvent) => void>;
  readonly onPointerDown?: Optional<(event: UiPointerEvent) => void>;
  readonly onPointerUp?: Optional<(event: UiPointerEvent) => void>;
  readonly onPointerMove?: Optional<(event: UiPointerEvent) => void>;
  /** Esc ended the gesture this node captured; it puts back what the gesture changed. */
  readonly onPointerCancel?: Optional<() => void>;
  /** Another button went down while this node holds the pointer capture, such as a right press during a left drag. */
  readonly onCapturePress?: Optional<(event: UiPointerEvent) => void>;
  /** The node joined the hover path; it does not bubble. */
  readonly onPointerEnter?: Optional<() => void>;
  readonly onPointerLeave?: Optional<() => void>;
  readonly onDrag?: Optional<(event: UiDragEvent) => void>;
  readonly onWheel?: Optional<(event: UiWheelEvent) => void>;
  readonly onKeyDown?: Optional<(event: UiKeyEvent) => void>;
  readonly onFocus?: Optional<() => void>;
  readonly onBlur?: Optional<() => void>;
}

export interface LaidOutUiNode {
  readonly node: UiNode;
  readonly id: string;
  readonly key: string;
  /** The layout parent; null for the base root and for each Portal root. */
  readonly parent: Nullable<LaidOutUiNode>;
  readonly layer: UiLayer;
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
  readonly contentX: number;
  readonly contentY: number;
  readonly contentWidth: number;
  readonly contentHeight: number;
  readonly scrollWidth: number;
  readonly scrollHeight: number;
  readonly clipRect: Nullable<LayoutRect>;
  readonly effectiveOpacity: number;
  /** Index in paint order. */
  readonly treeOrder: number;
}

export type TextMeasurer = (
  text: string,
  fontSize: number,
  family?: UiFontFamily,
  weight?: UiFontWeight,
  lineHeight?: number,
) => readonly [number, number];

/** Whether a UI node receives pointer events by default or explicitly. */
export function isUiInteractive(node: UiNode): boolean {
  if (node.visible === false || node.states?.disabled === true) return false;
  if (node.interactive !== undefined) return node.interactive;
  return (
    node.role === "button" ||
    node.textInput !== undefined ||
    node.onClick !== undefined ||
    node.onRightClick !== undefined ||
    node.onPointerDown !== undefined ||
    node.onDrag !== undefined ||
    node.drag !== undefined
  );
}

/** Roles that take the focus by default. */
const FOCUSABLE_ROLES: ReadonlySet<Optional<UiRole>> = new Set<UiRole>([
  "button",
  "checkbox",
  "radio",
  "switch",
  "slider",
  "textbox",
  "listitem",
  "treeitem",
  "gridcell",
  "menuitem",
  "tab",
]);

/** Whether a UI node can hold keyboard/IME focus. */
export function isUiFocusable(node: UiNode): boolean {
  if (node.visible === false || node.states?.disabled === true) return false;
  if (node.focusable !== undefined) return node.focusable;
  return node.textInput !== undefined || FOCUSABLE_ROLES.has(node.role);
}

/**
 * Whether the pointer stops at the node rather than passing to what is behind it: it handles
 * pointer input or paints something. An empty layout box lets the pointer through.
 */
export function catchesPointer(node: UiNode): boolean {
  const s = node.style;
  return (
    isUiInteractive(node) ||
    isUiFocusable(node) ||
    node.states?.disabled === true ||
    node.tooltip !== undefined ||
    node.onWheel !== undefined ||
    node.onPointerMove !== undefined ||
    node.onPointerEnter !== undefined ||
    node.drag !== undefined ||
    node.drop !== undefined ||
    node.hoverIntent !== undefined ||
    node.panel !== undefined ||
    node.text !== undefined ||
    node.image !== undefined ||
    node.icon !== undefined ||
    s?.overflow === "scroll" ||
    (s?.background !== undefined && ("kind" in s.background || s.background[3] > 0)) ||
    s?.border !== undefined
  );
}

/** Whether the node's tooltip shows: it has one, and when disabled it says why. */
export function showsTooltip(node: UiNode): boolean {
  const tip = node.tooltip;
  return tip !== undefined && (node.states?.disabled !== true || tip.reason !== undefined);
}

/** Whether `(x, y)` is in the node's box grown by `slop`, outside its rounded corners. */
function inRoundedBox(entry: LaidOutUiNode, px: number, py: number, slop: number): boolean {
  const x = entry.x - slop;
  const y = entry.y - slop;
  const w = entry.width + slop * 2;
  const h = entry.height + slop * 2;
  if (px < x || py < y || px >= x + w || py >= y + h) return false;
  const radius = entry.node.style?.radius;
  if (radius === undefined || radius === 0) return true;
  const [tl, tr, br, bl] = fitRadii(
    four(radius, (v) => (v > 0 ? v + slop : 0)),
    w,
    h,
  );
  const outside = (cx: number, cy: number, r: number) => (px - cx) ** 2 + (py - cy) ** 2 > r * r;
  if (px < x + tl && py < y + tl) return !outside(x + tl, y + tl, tl);
  if (px > x + w - tr && py < y + tr) return !outside(x + w - tr, y + tr, tr);
  if (px > x + w - br && py > y + h - br) return !outside(x + w - br, y + h - br, br);
  if (px < x + bl && py > y + h - bl) return !outside(x + bl, y + h - bl, bl);
  return true;
}

/**
 * Per-Surface state kept by node id across rebuilds: scroll positions, text being edited,
 * animation state. An id missing from two mounted trees in a row loses its state, unless retained.
 */
export class UiStateStore {
  readonly #values = new Map<string, Map<string, unknown>>();
  readonly #missing = new Map<string, number>();
  readonly #retained = new Set<string>();

  get<T>(id: string, slot: string): Optional<T> {
    return this.#values.get(id)?.get(slot) as Optional<T>;
  }

  set<T>(id: string, slot: string, value: T): void {
    let slots = this.#values.get(id);
    if (!slots) {
      slots = new Map();
      this.#values.set(id, slots);
    }
    slots.set(slot, value);
  }

  delete(id: string, slot: string): void {
    this.#values.get(id)?.delete(slot);
  }

  /** Keeps `id`'s state while it is out of the tree, such as during an exit animation. */
  retain(id: string): void {
    this.#retained.add(id);
  }

  release(id: string): void {
    this.#retained.delete(id);
  }

  /** @internal Called with the ids of each newly mounted tree. */
  sweep(present: ReadonlySet<string>): void {
    for (const id of this.#values.keys()) {
      if (present.has(id)) {
        this.#missing.delete(id);
        continue;
      }
      const missing = (this.#missing.get(id) ?? 0) + 1;
      if (missing >= 2 && !this.#retained.has(id)) {
        this.#values.delete(id);
        this.#missing.delete(id);
      } else {
        this.#missing.set(id, missing);
      }
    }
  }
}

export interface UiBuildContext {
  /**
   * A Build Boundary: returns the subtree `build` gave last time under `key` while every one of
   * `deps` is `Object.is` to last time's. `key` is unique across the whole build.
   */
  memo(key: string, deps: readonly unknown[], build: () => UiNode): UiNode;
  /**
   * Whether to build the node `id` with a `presence`: true while `open` and, once not, until it has
   * left. A finished exit invalidates every Build Boundary.
   */
  presence(id: string, open: boolean): { readonly mounted: boolean };
  readonly state: UiStateStore;
}

export type UiBuild = (ctx: UiBuildContext) => UiNode;

/** Where and how a tree paints: a view in device pixels at scale `s`. */
export interface UiPaintTarget {
  readonly width: number;
  readonly height: number;
  readonly scale: number;
  readonly atlas: GlyphAtlas;
  readonly controller?: Optional<UiInteractionController>;
  /** Finds the texture each image node shows. */
  readonly images?: Optional<UiImageResolver>;
  /** Fills the view first. */
  readonly clear?: Optional<UiColor>;
  /**
   * The frame clock in seconds that transitions and smooth scrolling advance by; without it they
   * land at once.
   */
  readonly time?: Optional<number>;
}

export interface UiPaintResult {
  /** False when nothing that paints changed and the list was left as the last paint wrote it. */
  readonly changed: boolean;
}

interface MemoEntry {
  readonly deps: readonly unknown[];
  readonly node: UiNode;
  readonly nested: readonly string[];
}

/** A node placed in the tree: its own layout node, with the mounted id. */
interface Mounted {
  readonly ui: UiNode;
  readonly id: string;
  readonly key: string;
  readonly style?: Optional<LayoutStyle>;
  readonly visible?: Optional<boolean>;
  readonly measure?: LayoutNode["measure"];
  readonly children: readonly Mounted[];
}

/** A scroll container's bar along an axis, as this frame shows it. */
interface Scrollbar {
  readonly entry: LaidOutUiNode;
  readonly axis: 0 | 1;
  readonly opacity: number;
  readonly hovered: boolean;
}

/** A quiet grey that reads on dark and light surfaces alike. */
const DEFAULT_SCROLLBAR: UiColor = [0.5, 0.52, 0.56, 0.5];

/** How a node was last mounted: at which id, and the Portals under it in tree order. */
interface MountRecord {
  readonly id: string;
  readonly hidden: boolean;
  readonly mounted: Mounted;
  readonly portals: readonly Mounted[];
  /** It holds a virtual list, whose rows follow the scroll position: never reused. */
  readonly dynamic: boolean;
}

const CLEAR: UiColor = [0, 0, 0, 0];
/** Selected text's fill when the field gives none. */
const SELECTION: UiColor = [0.26, 0.48, 0.92, 0.4];
const WHITE: UiColor = [1, 1, 1, 1];

/** How text looks when nothing says otherwise. */
const DEFAULT_TEXT_STYLE: TextStyle = { family: "ui", size: 14, lineHeight: 19 };

/** The text a node lays out: its text, or a text box's value (its placeholder when empty). */
function textOf(node: UiNode): Optional<UiText> {
  const edit = node.textInput;
  if (!edit) return node.text;
  return {
    content: edit.value || (edit.placeholder ?? ""),
    style: edit.style ?? DEFAULT_TEXT_STYLE,
    ...(edit.multiline ? { wrap: "word" as const } : {}),
  };
}

function plainText(text: UiText): string {
  return typeof text.content === "string" ? text.content : text.content.map((s) => s.text).join("");
}

/** A rough size without a Text Engine: 0.6 em per Latin character, 1 em per wide one. */
function estimateText(text: UiText): readonly [number, number] {
  const { size, lineHeight } = text.style;
  const lines = plainText(text).split("\n");
  let widest = 0;
  for (const line of lines) {
    let units = 0;
    for (const ch of line) units += (ch.codePointAt(0) ?? 0) > 0xff ? 1 : 0.6;
    widest = Math.max(widest, units);
  }
  return [widest * size, lines.length * lineHeight];
}
/** The id of the Portal the drag preview shows in. */
const DRAG_PREVIEW = "~drag";
/** The id of the Portal the shown tooltip is in. */
const TOOLTIP = "~tooltip";

/** The laid-out node `id` among `list` and their descendants; ids extend their parent's. */
function mountedById(list: readonly Mounted[], id: string): Optional<Mounted> {
  for (const m of list) {
    if (m.id === id) return m;
    if (id.startsWith(`${m.id}/`)) {
      const found = mountedById(m.children, id);
      if (found) return found;
    }
  }
  return undefined;
}

/** Logical pixels a single-line field keeps free right of the caret it scrolls to. */
export const CARET_ROOM = 2;

/** How far a single-line text field has scrolled its text left to keep the caret in view. */
export function textScroll(tree: Pick<UiTree, "state">, id: string): number {
  return tree.state.get<number>(id, "scrollX") ?? 0;
}

/**
 * How a text field lays out `content`, with where the layout's top left is in window logical
 * pixels: one line centres in the content box, scrolled left by `scrollX`; more lines stack from
 * its top.
 */
export function textFieldLayout(
  engine: Pick<TextEngine, "layout">,
  entry: LaidOutUiNode,
  content: string,
  locale?: string,
  scrollX = 0,
): Optional<{ readonly layout: TextLayout; readonly x: number; readonly y: number }> {
  const edit = entry.node.textInput;
  if (!edit) return undefined;
  const text: UiText = {
    content,
    style: edit.style ?? DEFAULT_TEXT_STYLE,
    ...(edit.multiline ? { wrap: "word" as const } : {}),
  };
  const layout = layoutUiText(
    engine,
    text,
    edit.multiline ? entry.contentWidth : undefined,
    locale,
  );
  const y =
    layout.lineCount === 1
      ? entry.contentY + Math.max(0, (entry.contentHeight - layout.height) / 2)
      : entry.contentY;
  return { layout, x: entry.contentX - (edit.multiline ? 0 : scrollX), y };
}

const PENDING: Mounted = { ui: {}, id: "", key: "", children: [] };

function withOpacity(color: UiColor, opacity: number): UiColor {
  return [color[0], color[1], color[2], color[3] * opacity];
}

function fillOpacity(fill: UiColor | UiGradient, opacity: number): UiColor | UiGradient {
  if (!("kind" in fill)) return withOpacity(fill, opacity);
  const stops = fill.stops.map(({ offset, color }) => ({
    offset,
    color: withOpacity(color, opacity),
  }));
  return { ...fill, stops };
}

/** A style's one-or-four value as four, each through `f`. */
function four(
  v: Optional<number | readonly [number, number, number, number]>,
  f: (n: number) => number,
): Sides {
  const [a, b, c, d] = v === undefined ? [0, 0, 0, 0] : typeof v === "number" ? [v, v, v, v] : v;
  return [f(a), f(b), f(c), f(d)];
}

function sameList(a: readonly unknown[], b: readonly unknown[]): boolean {
  return a.length === b.length && a.every((v, i) => Object.is(v, b[i]));
}

function pointInRect(x: number, y: number, rect: LayoutRect): boolean {
  return x >= rect.x && x < rect.x + rect.width && y >= rect.y && y < rect.y + rect.height;
}

const SIDE_OF: Record<UiPlacement, "top" | "bottom" | "left" | "right"> = {
  "bottom-start": "bottom",
  bottom: "bottom",
  "bottom-end": "bottom",
  "top-start": "top",
  top: "top",
  "top-end": "top",
  "right-start": "right",
  right: "right",
  "left-start": "left",
  left: "left",
};

/**
 * Where a `width` x `height` Portal goes next to `anchor` inside a `vw` x `vh` window: on the
 * placement's side, flipped to the opposite side when it only fits there, then shifted along the
 * edges to stay `shift` inside the window.
 */
export function placePortal(
  anchor: LayoutRect,
  width: number,
  height: number,
  vw: number,
  vh: number,
  placement: UiPlacement,
  { offset = 4, flip = true, shift = 8 }: { offset?: number; flip?: boolean; shift?: number } = {},
): readonly [number, number] {
  let side = SIDE_OF[placement];
  const align = placement.endsWith("-start")
    ? "start"
    : placement.endsWith("-end")
      ? "end"
      : "center";
  const room = {
    bottom: vh - shift - (anchor.y + anchor.height + offset),
    top: anchor.y - offset - shift,
    right: vw - shift - (anchor.x + anchor.width + offset),
    left: anchor.x - offset - shift,
  };
  const opposite = { bottom: "top", top: "bottom", right: "left", left: "right" } as const;
  const need = side === "top" || side === "bottom" ? height : width;
  if (flip && room[side] < need && room[opposite[side]] > room[side]) side = opposite[side];
  const along = (start: number, length: number, size: number): number =>
    align === "start"
      ? start
      : align === "end"
        ? start + length - size
        : start + (length - size) / 2;
  let x: number;
  let y: number;
  if (side === "top" || side === "bottom") {
    x = along(anchor.x, anchor.width, width);
    y = side === "bottom" ? anchor.y + anchor.height + offset : anchor.y - offset - height;
  } else {
    y = along(anchor.y, anchor.height, height);
    x = side === "right" ? anchor.x + anchor.width + offset : anchor.x - offset - width;
  }
  const clamp = (v: number, size: number, limit: number) =>
    Math.max(shift, Math.min(v, limit - shift - size));
  return [clamp(x, width, vw), clamp(y, height, vh)];
}

/**
 * A Surface's UI: a tree of keyed nodes rebuilt whole when invalidated, reusing Build Boundary
 * subtrees, with Portals laid out and painted as their own roots on higher UI Layers.
 *
 * Per frame: build only when invalidated, lay out only for a new tree or viewport, repaint only
 * when the tree, the interaction state or a shown image's texture changed.
 */
export class UiTree {
  width: number;
  height: number;
  scale: number;
  readonly state: UiStateStore = new UiStateStore();
  /** Transitions and presences; set its `tokens` for Reduce Motion. */
  readonly motion: UiAnimationStore = new UiAnimationStore(this.state, (id) => {
    this.#memoStale = true;
    this.#dirty = true;
    if (id === TOOLTIP && this.#tooltip?.closing) this.#tooltip = null;
  });
  /** How a shown tooltip looks; without it no tooltip shows. */
  tooltipView: Optional<(tooltip: UiTooltip) => UiNode>;
  /** The language text without its own `lang` is laid out in. */
  locale: Optional<string>;
  /** The frame clock in ms that smooth scrolling advances by; each paint with a `time` sets it. */
  time = 0;
  /** How far one mouse wheel tick scrolls: three rows. */
  wheelStep = 72;
  /** How long a wheel tick takes to cover 95% of its way, in ms; 0 scrolls at once. */
  scrollT95 = 120;
  /** Whether the last paint had a clock; without one smooth scrolling lands at once. */
  #clocked = true;
  #root: UiNode;
  #build: Optional<UiBuild>;
  #dirty = false;
  #memo = new Map<string, MemoEntry>();
  #memoStale = false;
  #paintList: LaidOutUiNode[] = [];
  #byId = new Map<string, LaidOutUiNode>();
  #modalFloor = 0;
  #layoutKey: readonly unknown[] = [];
  #layoutGeneration = 0;
  #mounts = new WeakMap<UiNode, MountRecord>();
  #mountsFor: readonly unknown[] = [];
  /** Each virtual list's rows built for the current range, at the column count they were placed for. */
  readonly #virtualIndex = new Map<string, number>();
  #engine: Optional<Pick<TextEngine, "layout">>;
  #dragPreview: Nullable<{ readonly node: UiNode; readonly at: readonly [number, number] }> = null;
  /** The node whose tooltip shows, or showed and is fading out. */
  #tooltip: Nullable<{
    readonly anchor: string;
    readonly closing: boolean;
    /** The full text of a label cut short, which has no tooltip of its own. */
    readonly cut?: Optional<UiTooltip>;
  }> = null;
  readonly #virtualBuilt = new WeakMap<
    UiVirtual,
    { readonly columns: number; rows: Map<number, UiNode> }
  >();
  /** The box size each virtual list was mounted for this pass: id, width, height. */
  #virtualSizes: [string, number, number][] = [];
  #scrollGeneration = 0;
  #scrollAnimating = false;
  readonly #portalOpened = new Map<string, number>();
  #portalSeq = 0;
  readonly #dismissed = new Set<string>();
  #painted: Optional<{
    readonly list: UiInstanceList;
    readonly key: readonly unknown[];
  }>;

  /** `root` is a fixed node, or the build that `invalidate()` reruns. */
  constructor(root: UiNode | UiBuild, width = 0, height = 0, scale = 1) {
    this.width = width;
    this.height = height;
    this.scale = Math.max(0.5, Math.min(2.5, scale));
    if (typeof root === "function") {
      this.#build = root;
      this.#root = {};
      this.#dirty = true;
    } else {
      this.#root = root;
    }
  }

  get root(): UiNode {
    return this.#root;
  }

  /** Replaces the whole tree; the next layout mounts it. */
  set root(node: UiNode) {
    this.#root = node;
  }

  /** Marks the build stale so the next frame reruns it. */
  invalidate(): void {
    this.#dirty = true;
  }

  /** Reruns the build when invalidated; returns whether it ran. */
  build(): boolean {
    const build = this.#build;
    if (!build || !this.#dirty) return false;
    this.#dirty = false;
    const previous = this.#memoStale ? new Map<string, MemoEntry>() : this.#memo;
    this.#memoStale = false;
    const next = new Map<string, MemoEntry>();
    const nesting: string[][] = [];
    const claim = (key: string): void => {
      if (next.has(key)) throw new Error(`Build Boundary key "${key}" is used twice in one build`);
      nesting[nesting.length - 1]?.push(key);
    };
    const keep = (key: string, entry: MemoEntry): void => {
      if (next.has(key)) throw new Error(`Build Boundary key "${key}" is used twice in one build`);
      next.set(key, entry);
      for (const inner of entry.nested) {
        const kept = previous.get(inner);
        if (kept) keep(inner, kept);
      }
    };
    const ctx: UiBuildContext = {
      state: this.state,
      presence: (id, open) => this.motion.presence(id, open),
      memo: (key, deps, buildNode) => {
        claim(key);
        const last = previous.get(key);
        if (last && sameList(last.deps, deps)) {
          keep(key, last);
          return last.node;
        }
        const nested: string[] = [];
        nesting.push(nested);
        let node: UiNode;
        try {
          node = buildNode();
        } finally {
          nesting.pop();
        }
        next.set(key, { deps: [...deps], node, nested });
        return node;
      },
    };
    this.#root = build(ctx);
    this.#memo = next;
    return true;
  }

  setViewport(width: number, height: number): void {
    this.width = width;
    this.height = height;
  }

  setScale(scale: number): void {
    this.scale = Math.max(0.5, Math.min(2.5, scale));
  }

  get paintList(): readonly LaidOutUiNode[] {
    return this.#paintList;
  }

  /**
   * Builds when stale, then mounts and lays out the root and its Portals, in paint order. Text
   * measures through `engine` in the tree's locale; without one a rough monospace estimate stands in.
   */
  layout(
    engine?: Optional<Pick<TextEngine, "layout"> & Partial<Pick<TextEngine, "revision">>>,
  ): readonly LaidOutUiNode[] {
    this.build();
    let pass = this.#layoutPass(engine);
    // A virtual list mounted for a size it did not get lays out again at the size it got.
    if (pass.resized) pass = this.#layoutPass(engine);
    this.state.sweep(pass.present);
    for (const dismiss of pass.dismissals) dismiss();
    return this.#paintList;
  }

  /**
   * The rows of a virtual list or grid that show at its scroll position, with the overscan, in a
   * box the size it had last layout; rows built before are reused.
   */
  #virtualRows(node: UiNode, v: UiVirtual, id: string): readonly UiNode[] {
    const last = this.#byId.get(id);
    // Rows are placed absolutely, so they are moved inside the list's padding by hand.
    const [pt, pr, , pl] = resolveEdges(node.style?.padding);
    const viewW = Math.max(0, (last?.width ?? 0) - pl - pr);
    const viewH = last?.height ?? 0;
    const gap = v.cellWidth === undefined ? 0 : (v.gap ?? 0);
    const columns =
      v.cellWidth === undefined ? 1 : Math.max(1, Math.floor((viewW + gap) / (v.cellWidth + gap)));
    const pitch = v.rowHeight + gap;
    const rowCount = Math.ceil(v.count / columns);
    const overscan = v.overscan ?? (v.cellWidth === undefined ? 6 : 2);
    const top = this.scrollPosition(id)[1];
    const first = Math.max(0, Math.floor(top / pitch) - overscan);
    const end = Math.min(rowCount, Math.ceil((top + viewH) / pitch) + overscan);
    let built = this.#virtualBuilt.get(v);
    if (!built || built.columns !== columns) {
      built = { columns, rows: new Map() };
      this.#virtualBuilt.set(v, built);
    }
    const rows = new Map<number, UiNode>();
    for (let row = first; row < end; row++) {
      for (let column = 0; column < columns; column++) {
        const index = row * columns + column;
        if (index >= v.count) break;
        let placed = built.rows.get(index);
        if (!placed) {
          const item = v.item(index);
          placed = {
            ...item,
            key: item.key ?? index,
            style: {
              ...item.style,
              position: "absolute",
              top: pt + row * pitch,
              height: v.rowHeight,
              ...(v.cellWidth === undefined
                ? { left: pl, right: pr }
                : { left: pl + column * (v.cellWidth + gap), width: v.cellWidth }),
            },
          };
        }
        rows.set(index, placed);
        this.#virtualIndex.set(`${id}/${String(placed.key)}`, index);
      }
    }
    built.rows = rows;
    this.#virtualSizes.push([id, viewW, viewH]);
    const extent: UiNode = {
      key: "virtual:extent",
      style: {
        width: v.cellWidth === undefined ? 0 : columns * (v.cellWidth + gap) - gap,
        height: Math.max(0, rowCount * pitch - gap),
        flexShrink: 0,
      },
    };
    return [extent, ...rows.values(), ...(node.children ?? [])];
  }

  #layoutPass(
    engine: Optional<Pick<TextEngine, "layout"> & Partial<Pick<TextEngine, "revision">>>,
  ): {
    readonly present: ReadonlySet<string>;
    readonly dismissals: readonly (() => void)[];
    readonly resized: boolean;
  } {
    this.#virtualSizes = [];
    this.#virtualIndex.clear();
    const present = new Set<string>();
    const portals: Mounted[] = [];
    // Text measures by the engine, its Faces and the locale; a change to any mounts afresh.
    const measuredBy = [engine, engine?.revision, this.locale];
    if (!sameList(this.#mountsFor, measuredBy)) {
      this.#mounts = new WeakMap();
      this.#mountsFor = measuredBy;
    }
    const mounts = this.#mounts;
    const visit = (m: Mounted): void => {
      present.add(m.id);
      for (const child of m.children) visit(child);
    };
    let dynamic = 0;
    /**
     * A node mounted at the same id as last time reuses that mounting, so its layout is cached.
     * A Portal under a hidden node stays in place, hidden with it.
     */
    const mount = (node: UiNode, id: string, key: string, hidden: boolean): Mounted => {
      const last = mounts.get(node);
      if (last && last.id === id && last.hidden === hidden && !last.dynamic) {
        visit(last.mounted);
        for (const portal of last.portals) visit(portal);
        portals.push(...last.portals);
        return last.mounted;
      }
      const firstPortal = portals.length;
      const dynamicBefore = dynamic;
      present.add(id);
      const childrenHidden = hidden || node.visible === false;
      const children: Mounted[] = [];
      const seen = new Set<string>();
      if (node.virtual) dynamic++;
      const content = node.virtual
        ? this.#virtualRows(node, node.virtual, id)
        : (node.children ?? []);
      content.forEach((child, index) => {
        const childKey = String(child.key ?? index);
        if (seen.has(childKey)) throw new Error(`Duplicate UI key "${childKey}" under "${id}"`);
        seen.add(childKey);
        const childId = `${id}/${childKey}`;
        if (child.portal && !childrenHidden) {
          // Reserve the slot first so Portals are listed in tree order, outer before inner.
          const slot = portals.push(PENDING) - 1;
          portals[slot] = mount(child, childId, childKey, false);
        } else {
          children.push(mount(child, childId, childKey, childrenHidden));
        }
      });
      const text = textOf(node);
      const iconSize = node.icon?.size;
      const measure =
        children.length > 0
          ? undefined
          : text !== undefined
            ? engine
              ? uiTextMeasure(engine, text, this.locale)
              : () => estimateText(text)
            : iconSize !== undefined
              ? () => [iconSize, iconSize] as const
              : undefined;
      const mounted: Mounted = {
        ui: node,
        id,
        key,
        // An icon is drawn at its size tier only, so its node keeps that size.
        style: iconSize === undefined ? node.style : { flexShrink: 0, ...node.style },
        visible: node.visible,
        ...(measure ? { measure } : {}),
        children,
      };
      mounts.set(node, {
        id,
        hidden,
        mounted,
        portals: portals.slice(firstPortal),
        dynamic: dynamic !== dynamicBefore,
      });
      return mounted;
    };
    const rootKey = String(this.#root.key ?? "root");
    const base = mount(this.#root, rootKey, rootKey, false);
    const preview = this.#dragPreview;
    if (preview) {
      const at = [preview.at[0] + 12, preview.at[1] + 12] as const;
      const holder: UiNode = {
        key: DRAG_PREVIEW,
        pointerEvents: "none",
        portal: {
          layer: "drag",
          anchor: { to: at, placement: "bottom-start", offset: 0, flip: false },
        },
        children: [preview.node],
      };
      portals.push(mount(holder, DRAG_PREVIEW, DRAG_PREVIEW, false));
    }
    const tip = this.#tooltip;
    const mounted = tip && mountedById([base, ...portals], tip.anchor);
    const anchored = mounted && (mounted.ui.tooltip ?? tip.cut);
    if (tip && anchored && this.tooltipView) {
      const holder: UiNode = {
        key: TOOLTIP,
        pointerEvents: "none",
        presence: "fade",
        portal: {
          layer: "tooltip",
          anchor: { to: tip.anchor, placement: anchored.placement ?? "bottom", offset: 8 },
        },
        children: [this.tooltipView(anchored)],
      };
      portals.push(mount(holder, TOOLTIP, TOOLTIP, false));
    }

    for (const portal of portals) {
      if (!this.#portalOpened.has(portal.id)) this.#portalOpened.set(portal.id, this.#portalSeq++);
    }
    for (const id of this.#portalOpened.keys()) if (!present.has(id)) this.#portalOpened.delete(id);
    for (const id of this.#dismissed) if (!present.has(id)) this.#dismissed.delete(id);
    const layerOf = (m: Mounted) => UI_LAYERS.indexOf(m.ui.portal?.layer ?? "base");
    portals.sort(
      (a, b) =>
        layerOf(a) - layerOf(b) ||
        (this.#portalOpened.get(a.id) ?? 0) - (this.#portalOpened.get(b.id) ?? 0),
    );

    const flat: LaidOutUiNode[] = [];
    const byId = new Map<string, LaidOutUiNode>();
    let modalFloor = 0;
    let animating = false;
    /** Places a laid-out subtree, moved by its scroll containers' positions and clipped by them. */
    const collect = (
      m: Mounted,
      box: ComputedLayout,
      parent: Nullable<LaidOutUiNode>,
      layer: UiLayer,
      parentOpacity: number,
      dx = 0,
      dy = 0,
      clip: Nullable<LayoutRect> = null,
    ): void => {
      if (m.ui.visible === false) return;
      const opacity = parentOpacity * (m.ui.style?.opacity ?? 1);
      const x = box.x - dx;
      const y = box.y - dy;
      const overflow = m.ui.style?.overflow ?? "visible";
      const own =
        overflow === "visible"
          ? clip
          : intersectRects(clip, { x, y, width: box.width, height: box.height });
      const entry: LaidOutUiNode = {
        node: m.ui,
        id: m.id,
        key: m.key,
        parent,
        layer,
        x,
        y,
        width: box.width,
        height: box.height,
        contentX: box.contentX - dx,
        contentY: box.contentY - dy,
        contentWidth: box.contentWidth,
        contentHeight: box.contentHeight,
        scrollWidth: box.scrollWidth,
        scrollHeight: box.scrollHeight,
        clipRect: own,
        effectiveOpacity: opacity,
        treeOrder: flat.length,
      };
      flat.push(entry);
      byId.set(m.id, entry);
      let [sx, sy] = [0, 0];
      if (overflow === "scroll") {
        const state = this.state.get<UiScrollState>(m.id, "scroll");
        const at = scrollAt(state, this.time);
        if (state && at !== state.to) animating = true;
        [sx, sy] = clampScroll(entry, at[0], at[1]);
      }
      m.children.forEach((child, i) => {
        const childBox = box.children[i];
        if (childBox) collect(child, childBox, entry, layer, opacity, dx + sx, dy + sy, own);
      });
    };
    collect(base, computeLayout(base, this.width, this.height), null, "base", 1);

    const dismissals: (() => void)[] = [];
    const vw = this.width;
    const vh = this.height;
    const inWindow = (m: Mounted, style: LayoutStyle): ComputedLayout => {
      const lifted: Mounted = { ...m, style: { ...m.style, ...style, position: "absolute" } };
      const frame: Mounted = {
        ui: {},
        id: "",
        key: "",
        style: { width: vw, height: vh },
        children: [lifted],
      };
      return computeLayout(frame, vw, vh).children[0] as ComputedLayout;
    };
    for (const portal of portals) {
      const spec = portal.ui.portal as UiPortal;
      let box: ComputedLayout;
      const anchor = spec.anchor;
      if (anchor) {
        const to = anchor.to;
        const rect: Optional<LayoutRect> =
          typeof to === "string" ? byId.get(to) : { x: to[0], y: to[1], width: 0, height: 0 };
        if (!rect) {
          if (!this.#dismissed.has(portal.id)) {
            this.#dismissed.add(portal.id);
            const onDismiss = spec.onDismiss;
            if (onDismiss) dismissals.push(() => onDismiss("anchor"));
          }
          continue;
        }
        this.#dismissed.delete(portal.id);
        const shift = anchor.shift ?? 8;
        // The window caps a Portal's own bounds, which a tighter one of its own keeps.
        const cap = (own: Optional<DimensionValue>, room: number) =>
          typeof own === "number" ? Math.min(own, room) : room;
        const limits: LayoutStyle = {
          left: 0,
          top: 0,
          maxWidth: cap(portal.style?.maxWidth, Math.max(0, vw - shift * 2)),
          maxHeight: cap(portal.style?.maxHeight, Math.max(0, vh - shift * 2)),
          ...(anchor.matchAnchorWidth ? { width: rect.width } : {}),
        };
        const measured = inWindow(portal, limits);
        const [left, top] = placePortal(
          rect,
          measured.width,
          measured.height,
          vw,
          vh,
          anchor.placement,
          {
            ...(anchor.offset !== undefined ? { offset: anchor.offset } : {}),
            ...(anchor.flip !== undefined ? { flip: anchor.flip } : {}),
            shift,
          },
        );
        box = inWindow(portal, {
          ...limits,
          left,
          top,
          width: measured.width,
          height: measured.height,
        });
      } else {
        box = inWindow(portal, {});
      }
      if (spec.modal && portal.ui.visible !== false) modalFloor = flat.length;
      collect(portal, box, null, spec.layer, 1);
    }

    this.#paintList = flat;
    this.#byId = byId;
    this.#modalFloor = modalFloor;
    this.#layoutKey = [
      this.#root,
      this.width,
      this.height,
      engine,
      this.locale,
      engine?.revision,
      this.#scrollGeneration,
      this.#dragPreview,
      this.#tooltip,
    ];
    this.#engine = engine;
    this.#scrollAnimating = animating;
    this.#layoutGeneration++;
    const resized = this.#virtualSizes.some(([id, w, h]) => {
      const box = byId.get(id);
      return box !== undefined && (box.width !== w || box.height !== h);
    });
    return { present, dismissals, resized };
  }

  /** A scroll container's position now, kept inside its content as last laid out. */
  scrollPosition(id: string): readonly [number, number] {
    const [x, y] = scrollAt(this.state.get<UiScrollState>(id, "scroll"), this.time);
    const entry = this.#byId.get(id);
    return entry ? clampScroll(entry, x, y) : [x, y];
  }

  /** `scrollT95`, or 0 under Reduce Motion or without a clock. */
  #smoothScrollT95(): number {
    return this.#clocked && this.motion.tokens.hover.t95Ms > 0 ? this.scrollT95 : 0;
  }

  /** Scrolls a laid-out scroll container to `(x, y)`, damped over `scrollT95` when `smooth`. */
  scrollTo(id: string, x: number, y: number, smooth = false): void {
    const entry = this.#byId.get(id);
    if (!entry) return;
    const to = clampScroll(entry, x, y);
    const t95 = smooth ? this.#smoothScrollT95() : 0;
    const from = t95 > 0 ? this.scrollPosition(id) : to;
    this.state.set<UiScrollState>(id, "scroll", { from, to, t0: this.time, t95 });
    this.#scrollGeneration++;
  }

  /** Scrolls by `(dx, dy)`; smooth steps add up toward where the last one was heading. */
  scrollBy(id: string, dx: number, dy: number, smooth = false): void {
    const state = this.state.get<UiScrollState>(id, "scroll");
    const [x, y] = smooth && state && state.t95 > 0 ? state.to : this.scrollPosition(id);
    this.scrollTo(id, x + dx, y + dy, smooth);
  }

  /** Scrolls the nearest scroll container around `id` so the node shows at its nearest edge or centre. */
  scrollIntoView(id: string, align: "nearest" | "center" = "nearest"): void {
    const entry = this.#byId.get(id);
    let box = entry?.parent ?? null;
    while (box !== null && box.node.style?.overflow !== "scroll") box = box.parent;
    if (!entry || box === null) return;
    const [sx, sy] = this.scrollPosition(box.id);
    const along = (offset: number, size: number, view: number): number => {
      if (align === "center") return offset + size / 2 - view / 2;
      if (offset < 0) return offset;
      return Math.max(0, offset + size - view);
    };
    this.scrollTo(
      box.id,
      sx + along(entry.x - box.x, entry.width, box.width),
      sy + along(entry.y - box.y, entry.height, box.height),
    );
  }

  /**
   * Routes a wheel turn from the node under `(x, y)` toward the root: to the first `onWheel`, or
   * to the first scroll container that can still move that way. Shift turns it sideways; Ctrl
   * leaves it to `onWheel` alone. Whole ticks scroll `wheelStep` each, damped; fractions (a
   * trackpad) scroll at once. Positive `dy` scrolls toward the top. Returns whether it was used.
   */
  wheel(x: number, y: number, dx: number, dy: number, modifiers: number): boolean {
    const ctrl = (modifiers & 2) !== 0;
    const [wx, wy] = (modifiers & 1) !== 0 && dx === 0 ? [dy, 0] : [dx, dy];
    const smooth = Number.isInteger(wx) && Number.isInteger(wy) && this.#smoothScrollT95() > 0;
    const mx = -wx * this.wheelStep;
    const my = -wy * this.wheelStep;
    let handled = false;
    let stopped = false;
    const stop = () => {
      stopped = true;
    };
    for (let e = this.pick(x, y) ?? null; e !== null; e = e.parent) {
      if (e.node.onWheel) {
        e.node.onWheel({ nodeId: e.id, x, y, dx, dy, modifiers, stop });
        handled = true;
        if (stopped) return true;
      }
      if (ctrl || e.node.style?.overflow !== "scroll") continue;
      const state = this.state.get<UiScrollState>(e.id, "scroll");
      const [bx, by] = smooth && state && state.t95 > 0 ? state.to : this.scrollPosition(e.id);
      const [nx, ny] = clampScroll(e, bx + mx, by + my);
      if (nx !== bx || ny !== by) {
        this.scrollTo(e.id, nx, ny, smooth);
        return true;
      }
    }
    return handled;
  }

  /** The Text Engine the last layout measured with. */
  get textEngine(): Optional<Pick<TextEngine, "layout">> {
    return this.#engine;
  }

  /** Shows `node` on the `drag` layer at 12, 12 past `at`, or nothing; it takes no pointer. */
  setDragPreview(node: Nullable<UiNode>, at: readonly [number, number] = [0, 0]): void {
    this.#dragPreview = node ? { node, at } : null;
  }

  /**
   * Shows the tooltip of node `anchor` as `tooltipView` draws it, on the `tooltip` layer 8 below
   * the node, flipped and shifted like a Portal; it fades in unless `instant`. `null` fades it out.
   */
  showTooltip(anchor: Nullable<string>, instant = false): void {
    const was = this.#tooltip;
    if (anchor === null) {
      if (!was || was.closing) return;
      // A tree that is not painted on a clock has nothing to fade.
      const fades = this.#painted !== undefined && this.#clocked;
      this.#tooltip =
        fades && this.motion.presence(TOOLTIP, false).mounted ? { ...was, closing: true } : null;
      return;
    }
    if (was?.anchor === anchor && !was.closing) return;
    const entry = this.findLayout(anchor);
    const cut = entry && !entry.node.tooltip ? this.#cutText(entry) : undefined;
    this.#tooltip = { anchor, closing: false, ...(cut && { cut }) };
    if (instant) this.motion.show(TOOLTIP);
    else this.motion.presence(TOOLTIP, true);
  }

  /** A tooltip of a label's full text when its box cuts it short; nothing when it all shows. */
  #cutText(entry: LaidOutUiNode): Optional<UiTooltip> {
    const { text, textInput } = entry.node;
    if (!text || textInput || !this.#engine) return undefined;
    const laid = layoutUiText(this.#engine, text, entry.contentWidth, this.locale);
    return laid.truncated ? { title: plainText(text) } : undefined;
  }

  /** The index of a row a virtual list or grid built, by the row's id. */
  virtualIndexOf(id: string): Optional<number> {
    return this.#virtualIndex.get(id);
  }

  /** Scrolls a virtual list or grid so row `index` shows at the nearest edge, built or not. */
  scrollToIndex(id: string, index: number): void {
    const entry = this.#byId.get(id);
    const v = entry?.node.virtual;
    if (!entry || !v) return;
    const gap = v.cellWidth === undefined ? 0 : (v.gap ?? 0);
    const columns = this.#virtualBuilt.get(v)?.columns ?? 1;
    const top = Math.floor(index / columns) * (v.rowHeight + gap);
    const [sx, sy] = this.scrollPosition(id);
    const y = top < sy ? top : Math.max(sy, top + v.rowHeight - entry.height);
    if (y !== sy) this.scrollTo(id, sx, y);
  }

  /**
   * Presses a scrollbar at `(x, y)`: on the thumb it returns the drag that follows the pointer;
   * on the track it pages toward the pointer and returns a drag that does nothing.
   */
  pressScrollbar(x: number, y: number): Optional<(x: number, y: number) => void> {
    for (let i = this.#paintList.length - 1; i >= this.#modalFloor; i--) {
      const box = this.#paintList[i] as LaidOutUiNode;
      if (box.node.style?.overflow !== "scroll") continue;
      if (box.clipRect !== null && !pointInRect(x, y, box.clipRect)) continue;
      for (const axis of [1, 0] as const) {
        if (!onScrollbar(box, axis, x, y)) continue;
        const start = this.scrollPosition(box.id);
        const thumb = scrollThumb(box, axis, start[axis], SCROLLBAR.hoverThumb);
        if (!thumb) continue;
        const at = axis === 1 ? y : x;
        const from = thumb.rect[axis];
        const length = thumb.rect[axis + 2] as number;
        if (at >= from && at < from + length) {
          const range = scrollRange(box)[axis];
          return (nx, ny) => {
            const moved = ((axis === 1 ? ny : nx) - at) * (range / Math.max(1, thumb.travel));
            const [cx, cy] = this.scrollPosition(box.id);
            if (axis === 1) this.scrollTo(box.id, cx, start[1] + moved);
            else this.scrollTo(box.id, start[0] + moved, cy);
          };
        }
        const page = (at < from ? -1 : 1) * (axis === 1 ? box.height : box.width);
        this.scrollBy(box.id, axis === 0 ? page : 0, axis === 1 ? page : 0, this.scrollT95 > 0);
        return () => {};
      }
    }
    return undefined;
  }

  findLayout(id: string): Optional<LaidOutUiNode> {
    return this.#byId.get(id);
  }

  findNode(id: string): Optional<UiNode> {
    return this.#byId.get(id)?.node;
  }

  /** The first laid-out node, in paint order, whose own key is `key`. */
  findKey(key: string | number): Optional<LaidOutUiNode> {
    const wanted = String(key);
    return this.#paintList.find((e) => e.key === wanted);
  }

  /**
   * Returns the top-most interactive UI node at `(x, y)` in reverse paint order, or the top-most
   * one `predicate` accepts. See `pick` for what the pointer reaches.
   */
  hitTest(x: number, y: number, predicate?: (node: UiNode) => boolean): Optional<LaidOutUiNode> {
    for (let i = this.#paintList.length - 1; i >= this.#modalFloor; i--) {
      const entry = this.#paintList[i] as LaidOutUiNode;
      if (entry.node.states?.disabled === true) continue;
      if (predicate ? !predicate(entry.node) : !isUiInteractive(entry.node)) continue;
      if (this.#reaches(entry, x, y)) return entry;
    }
    return undefined;
  }

  /**
   * The node the pointer at `(x, y)` is over: the top-most one in reverse paint order that catches
   * the pointer, with the point in its rounded box grown by `hitSlop` and inside every clipping
   * ancestor's rounded box, skipping layers below an open modal Portal, `pointerEvents: "none"`
   * subtrees and Portals fading out. Nodes moving under a layout transition hit where the layout
   * put them, where the motion ends.
   */
  pick(x: number, y: number): Optional<LaidOutUiNode> {
    for (let i = this.#paintList.length - 1; i >= this.#modalFloor; i--) {
      const entry = this.#paintList[i] as LaidOutUiNode;
      if (catchesPointer(entry.node) && this.#reaches(entry, x, y)) return entry;
    }
    return undefined;
  }

  #reaches(entry: LaidOutUiNode, x: number, y: number): boolean {
    if (entry.clipRect !== null && !pointInRect(x, y, entry.clipRect)) return false;
    if (!inRoundedBox(entry, x, y, entry.node.hitSlop ?? 0)) return false;
    for (let at: Nullable<LaidOutUiNode> = entry; at !== null; at = at.parent) {
      if (at.node.pointerEvents === "none" || this.motion.leaving(at.id)) return false;
      const overflow = at.node.style?.overflow;
      if (at !== entry && overflow !== undefined && overflow !== "visible") {
        if (!inRoundedBox(at, x, y, 0)) return false;
      }
    }
    return true;
  }

  /**
   * Resolves the tooltip-bearing node under `(x, y)` by finding the top-most visible visual or
   * interactive element (respecting clip bounds and opaque blockers above it) and walking up its
   * ancestor chain for the nearest `tooltip`. Includes disabled buttons and non-interactive labels.
   */
  hitTestTooltip(x: number, y: number): Optional<LaidOutUiNode> {
    const hasNonInteractiveAncestor = (entry: LaidOutUiNode): boolean => {
      let cur: Nullable<LaidOutUiNode> = entry;
      while (cur !== null) {
        if (cur.node.interactive === false) return true;
        cur = cur.parent;
      }
      return false;
    };
    for (let i = this.#paintList.length - 1; i >= this.#modalFloor; i--) {
      const entry = this.#paintList[i] as LaidOutUiNode;
      const node = entry.node;
      if (node.visible === false || entry.effectiveOpacity <= 0) continue;
      if (entry.clipRect !== null && !pointInRect(x, y, entry.clipRect)) continue;
      if (!pointInRect(x, y, entry)) continue;
      if (hasNonInteractiveAncestor(entry)) continue;
      const fill = node.style?.background;
      const bgAlpha = fill === undefined ? 0 : "kind" in fill ? 1 : fill[3];
      const blocks =
        node.tooltip !== undefined ||
        node.text !== undefined ||
        node.role === "button" ||
        node.textInput !== undefined ||
        node.interactive === true ||
        bgAlpha >= 0.05;
      if (!blocks) continue;
      let cur: Nullable<LaidOutUiNode> = entry;
      while (cur !== null) {
        if (cur.node.tooltip !== undefined) return showsTooltip(cur.node) ? cur : undefined;
        cur = cur.parent;
      }
      return this.#cutText(entry) ? entry : undefined;
    }
    return undefined;
  }

  /**
   * Runs the frame's build, layout and paint, each only when what it reads changed, writing the
   * instances into `list` in device pixels.
   */
  paint(list: UiInstanceList, target: UiPaintTarget): UiPaintResult {
    const { width: dw, height: dh, scale: s, atlas, controller, images } = target;
    const animating = this.motion.active;
    this.motion.beginFrame(target.time);
    this.#clocked = target.time !== undefined;
    if (target.time !== undefined) this.time = target.time * 1000;
    this.build();
    this.setViewport(dw / s, dh / s);
    const engine = atlas.engine;
    // A Face that joined the fallback chains changes how text measures, so the layout reruns.
    const layoutKey = [
      this.#root,
      this.width,
      this.height,
      engine,
      this.locale,
      engine.revision,
      this.#scrollGeneration,
      this.#dragPreview,
      this.#tooltip,
    ];
    if (this.#scrollAnimating || !sameList(this.#layoutKey, layoutKey)) {
      this.layout(engine);
    }
    const input = controller?.state;
    const focused = input?.focusedId != null ? this.#byId.get(input.focusedId) : undefined;
    // Resolved every frame, even when nothing repaints: it keeps uploads alive and notices a
    // Window Texture that was replaced.
    const shownTextures = this.#paintList.flatMap((e) =>
      e.node.image ? [images?.resolve(e.node.image.source)] : [],
    );
    const key: unknown[] = [
      this.#layoutGeneration,
      // Glyphs the last paint placed may have been evicted from the atlas since.
      atlas.generation,
      dw,
      dh,
      s,
      ...(target.clear ?? CLEAR),
      controller?.revision,
      focused && controller ? controller.displayTextFor(this, focused) : undefined,
      ...shownTextures,
    ];
    const bars = this.#scrollbars(input);
    for (const bar of bars) key.push(bar.entry.id, bar.axis, bar.opacity, bar.hovered);
    const last = this.#painted;
    if (!animating && last && last.list === list && sameList(last.key, key)) {
      return { changed: false };
    }
    list.reset();
    const clear = target.clear;
    if (clear !== undefined && clear[3] > 0) list.rect([0, 0, dw, dh], [0, 0, 0, 0], clear);
    this.#paintInto(list, s, atlas, controller, images, bars);
    this.#painted = { list, key };
    return { changed: true };
  }

  /**
   * The bars to show: a scroll container's, while the pointer is over it and for a second after it
   * leaves or the container scrolls, then fading out over `motion.exit`.
   */
  #scrollbars(input: Optional<UiInputState>): Scrollbar[] {
    const bars: Scrollbar[] = [];
    const now = this.time;
    for (const entry of this.#paintList) {
      if (entry.node.style?.overflow !== "scroll") continue;
      const range = scrollRange(entry);
      if (range[0] <= 0 && range[1] <= 0) continue;
      const px = input?.pointerX ?? Number.NaN;
      const py = input?.pointerY ?? Number.NaN;
      const over =
        pointInRect(px, py, entry) &&
        (entry.clipRect === null || pointInRect(px, py, entry.clipRect));
      if (over) this.state.set(entry.id, "scrollbarSeen", now);
      const seen = this.state.get<number>(entry.id, "scrollbarSeen") ?? Number.NEGATIVE_INFINITY;
      const scrolled =
        this.state.get<UiScrollState>(entry.id, "scroll")?.t0 ?? Number.NEGATIVE_INFINITY;
      const age = now - Math.max(seen, scrolled) - SCROLLBAR.linger;
      const fade = this.motion.tokens.exit.durationMs;
      const opacity = age <= 0 ? 1 : fade > 0 ? Math.max(0, 1 - age / fade) : 0;
      if (opacity <= 0) continue;
      for (const axis of [1, 0] as const) {
        if (range[axis] <= 0) continue;
        bars.push({ entry, axis, opacity, hovered: onScrollbar(entry, axis, px, py) });
      }
    }
    return bars;
  }

  #paintInto(
    list: UiInstanceList,
    s: number,
    atlas: GlyphAtlas,
    controller: Optional<UiInteractionController>,
    images: Optional<UiImageResolver>,
    bars: readonly Scrollbar[],
  ): void {
    const tree = this;
    const input = controller?.state;
    const outlines: (() => void)[] = [];
    const opacities = new Map<LaidOutUiNode, number>();
    /** Text and icon color, inherited from the nearest ancestor that sets one. */
    const colors = new Map<LaidOutUiNode, UiColor>();
    const resolved = new Map<LaidOutUiNode, UiStyle>();
    const motion = this.motion;
    const { hover, press, layout } = motion.tokens;
    /** Each node as painted: moved by its own and its ancestors' layout transitions and slides. */
    const placed = new Map<LaidOutUiNode, LaidOutUiNode>();
    const offsets = new Map<LaidOutUiNode, readonly [number, number]>();
    /** The damping a node's paint changes take, or undefined when they show at once. */
    const lambdaOf = (entry: LaidOutUiNode): Optional<number> => {
      const node = entry.node;
      if ((node.transition ?? (isUiInteractive(node) ? "auto" : "none")) === "none")
        return undefined;
      return input?.activeId === entry.id ? press.lambda : hover.lambda;
    };

    /** The style after the variants for the node's current interaction state. */
    const styleOf = (entry: LaidOutUiNode): UiStyle => {
      const known = resolved.get(entry);
      if (known) return known;
      const v = entry.node.variants;
      let style: UiStyle = entry.node.style ?? {};
      if (v && input && entry.node.states?.disabled !== true) {
        const id = entry.id;
        if (v.hover && input.hovered.has(id)) style = { ...style, ...v.hover };
        if (v.press && input.activeId === id) style = { ...style, ...v.press };
        if (v.dropTarget && input.drag?.targetId === id) style = { ...style, ...v.dropTarget };
        if (v.focusVisible && input.focusVisible && input.focusedId === id) {
          style = { ...style, ...v.focusVisible };
        }
      }
      const lambda = lambdaOf(entry);
      if (lambda !== undefined) {
        // Text color damps in the paint loop, once inherited.
        const color = (prop: string, c: Optional<UiColor>) =>
          motion.dampColor(entry.id, prop, c, lambda);
        const ring = color("outline", style.outline?.color);
        const fill = style.background;
        const border = style.border;
        style = {
          ...style,
          // A gradient changes at once.
          background: fill === undefined || "kind" in fill ? fill : color("background", fill),
          border: border && { ...border, color: color("border", border.color) ?? border.color },
          opacity: motion.damp(entry.id, "opacity", style.opacity ?? 1, lambda),
          outline: style.outline && ring && { ...style.outline, color: ring },
        };
      }
      resolved.set(entry, style);
      return style;
    };

    /** The clip a node's children paint in: its own clip, narrowed by its padding box if it clips. */
    const childClips = new Map<LaidOutUiNode, { readonly index: number; readonly clip?: UiClip }>();
    const clipOf = (
      entry: Nullable<LaidOutUiNode>,
    ): { readonly index: number; readonly clip?: UiClip } => {
      if (entry === null) return { index: 0 };
      const known = childClips.get(entry);
      if (known) return known;
      const outer = clipOf(entry.parent);
      let own = outer;
      const style = styleOf(entry);
      const field = entry.node.textInput;
      // A single-line field scrolls its text inside its box.
      if (
        style.overflow === "clip" ||
        style.overflow === "scroll" ||
        (field !== undefined && !field.multiline)
      ) {
        const at = placed.get(entry) ?? entry;
        const [x, y, w, h] = snapRect(at.x, at.y, at.width, at.height, s);
        const [t, r, b, l] = four(style.border?.width, (v) => snapStroke(v, s));
        const radii = fitRadii(
          four(style.radius, (v) => v * s),
          w,
          h,
        );
        const inner: Radii = [
          Math.max(0, radii[0] - Math.max(t, l)),
          Math.max(0, radii[1] - Math.max(t, r)),
          Math.max(0, radii[2] - Math.max(b, r)),
          Math.max(0, radii[3] - Math.max(b, l)),
        ];
        const clip = intersectClip(outer.clip, [x + l, y + t, w - l - r, h - t - b], inner);
        own = { index: list.clip(clip), clip };
      }
      childClips.set(entry, own);
      return own;
    };

    const barsOf = new Map<LaidOutUiNode, Scrollbar[]>();
    for (const bar of bars) barsOf.set(bar.entry, [...(barsOf.get(bar.entry) ?? []), bar]);
    /** Scroll containers whose subtree is painting; their bars go over it once it is done. */
    const open: LaidOutUiNode[] = [];
    const within = (item: LaidOutUiNode, box: LaidOutUiNode): boolean => {
      for (let p = item.parent; p !== null; p = p.parent) if (p === box) return true;
      return false;
    };
    const closeUntil = (item: Optional<LaidOutUiNode>): void => {
      for (let box = open.at(-1); box && !(item && within(item, box)); box = open.at(-1)) {
        open.pop();
        paintBars(box);
      }
    };

    let layer: UiLayer = "base";
    for (const item of this.#paintList) {
      closeUntil(item);
      if (item.layer !== layer) {
        closeUntil(undefined);
        // Focus rings paint last in their layer so later siblings do not cover them.
        for (const outline of outlines) outline();
        outlines.length = 0;
        layer = item.layer;
      }
      const own = styleOf(item);
      let opacity =
        (item.parent === null ? 1 : (opacities.get(item.parent) ?? 1)) * (own.opacity ?? 1);
      let [dx, dy] = (item.parent && offsets.get(item.parent)) ?? [0, 0];
      let { width, height } = item;
      const node = item.node;
      if (node.presence) {
        const shown = motion.presence(item.id).value;
        opacity *= shown;
        if (node.presence === "fade-slide") {
          const slide = (1 - shown) * 4;
          const side = SIDE_OF[node.portal?.anchor?.placement ?? "bottom"];
          if (side === "bottom") dy -= slide;
          else if (side === "top") dy += slide;
          else if (side === "right") dx -= slide;
          else dx += slide;
        }
      }
      if (node.layoutTransition) {
        const at = (prop: string, v: number) => motion.spring(item.id, prop, v, layout, 0.01 / s);
        dx += at("x", item.x) - item.x;
        dy += at("y", item.y) - item.y;
        width = at("width", width);
        height = at("height", height);
      }
      offsets.set(item, [dx, dy]);
      const moved =
        dx === 0 && dy === 0 && width === item.width && height === item.height
          ? item
          : {
              ...item,
              x: item.x + dx,
              y: item.y + dy,
              width,
              height,
              contentX: item.contentX + dx,
              contentY: item.contentY + dy,
            };
      placed.set(item, moved);
      opacities.set(item, opacity);
      const inherited =
        own.color ?? (item.parent === null ? WHITE : (colors.get(item.parent) ?? WHITE));
      const lambda = lambdaOf(item);
      const color =
        lambda === undefined
          ? inherited
          : (motion.dampColor(item.id, "color", inherited, lambda) ?? inherited);
      colors.set(item, color);
      if (opacity > 0) paintNode(moved, own.color === color ? own : { ...own, color }, opacity);
      if (barsOf.has(item)) open.push(item);
    }
    closeUntil(undefined);
    for (const outline of outlines) outline();

    function paintBars(box: LaidOutUiNode): void {
      const opacity = opacities.get(box) ?? 1;
      if (opacity <= 0) return;
      const base = styleOf(box).scrollbarColor ?? DEFAULT_SCROLLBAR;
      const clip = clipOf(box).index;
      for (const bar of barsOf.get(box) ?? []) {
        const width = bar.hovered ? SCROLLBAR.hoverThumb : SCROLLBAR.thumb;
        const pos = tree.scrollPosition(box.id)[bar.axis];
        const thumb = scrollThumb(placed.get(box) ?? box, bar.axis, pos, width);
        if (!thumb) continue;
        const [x, y, w, h] = thumb.rect;
        const r = (width * s) / 2;
        list.rect(
          snapRect(x, y, w, h, s),
          [r, r, r, r],
          withOpacity(base, opacity * bar.opacity),
          clip,
        );
      }
    }

    function paintNode(item: LaidOutUiNode, style: UiStyle, opacity: number): void {
      const { node } = item;
      const clip = clipOf(item.parent).index;
      const box = snapRect(item.x, item.y, item.width, item.height, s);
      const [, , bw, bh] = box;
      const radii = fitRadii(
        four(style.radius, (v) => v * s),
        bw,
        bh,
      );
      const focused = input?.focusedId === item.id;

      const background = style.background;
      const borderWidths = four(style.border?.width, (v) => snapStroke(v, s));
      const border = borderWidths.some((v) => v > 0)
        ? { widths: borderWidths, color: withOpacity(style.border?.color ?? CLEAR, opacity) }
        : undefined;

      const shadows = (style.shadows ?? []).map((layer) =>
        snapShadow({ ...layer, color: withOpacity(layer.color, opacity) }, s),
      );
      for (const shadow of shadows) if (!shadow.inset) list.shadow(box, radii, shadow, clip);
      const insets = shadows.filter((shadow) => shadow.inset);

      const backdropBlur = (style.backdropBlur ?? 0) * s;
      if (backdropBlur > 0) list.backdrop(box, radii, backdropBlur, clip, opacity);
      if (insets.length > 0) {
        // Inset shadows sit between the fill and the border.
        if (background) list.rect(box, radii, fillOpacity(background, opacity), clip);
        for (const shadow of insets) list.shadow(box, radii, shadow, clip);
        if (border) list.rect(box, radii, CLEAR, clip, border);
      } else if (background || border) {
        list.rect(box, radii, fillOpacity(background ?? CLEAR, opacity), clip, border);
      }

      const image = node.image;
      const texture = image && images?.resolve(image.source);
      if (image && texture) {
        const ns = image.nineSlice;
        const placed = ns
          ? { rect: box, uv: [0, 0, 1, 1] as const, texelExact: false }
          : fitImage(box, [texture.width, texture.height], image.fit ?? "fill");
        const sampling = image.sampling ?? "auto";
        const nearest = sampling === "nearest" || (sampling === "auto" && placed.texelExact);
        const opaque = image.opaque === true || "windowTexture" in image.source;
        list.image(placed.rect, texture, {
          radii: fitRadii(radii, placed.rect[2], placed.rect[3]),
          uv: placed.uv,
          tint: withOpacity(image.tint ?? [1, 1, 1, 1], opacity),
          clip,
          flags:
            (nearest ? UiImageFlag.nearest : 0) |
            (opaque ? UiImageFlag.opaque : 0) |
            (ns ? UiImageFlag.nineSlice : 0),
          ...(ns
            ? {
                nineSlice: [ns.top, ns.right, ns.bottom, ns.left],
                size: [ns.texWidth ?? texture.width, ns.texHeight ?? texture.height],
              }
            : {}),
        });
      }

      if (style.outline) {
        const { width, offset, color } = style.outline;
        const w = snapStroke(width, s);
        const ring = outlineRect(box, radii, w, Math.round(offset * s));
        outlines.push(() =>
          list.rect(ring.rect, ring.radii, CLEAR, clip, {
            widths: [w, w, w, w],
            color: withOpacity(color, opacity),
          }),
        );
      }

      const strokeColor = withOpacity(style.color ?? [1, 1, 1, 1], opacity);
      for (const stroke of node.vectorPaths ?? []) {
        const pts = stroke.points.map(([px, py]) => [item.x + px, item.y + py] as const);
        const width = snapStroke(stroke.width ?? 1.5, s);
        const color = stroke.color ? withOpacity(stroke.color, opacity) : strokeColor;
        if (stroke.curve === "quadratic") {
          const at = (i: number) => {
            const [px, py] = pts[i] as readonly [number, number];
            return [px * s, py * s] as const;
          };
          for (let i = 0; i + 2 < pts.length; i += 2)
            list.bezier(at(i), at(i + 1), at(i + 2), width, color, clip);
          continue;
        }
        const count = stroke.closed ? pts.length : pts.length - 1;
        for (let i = 0; i < count; i++) {
          const [p0, p1] = snapLine(
            pts[i] as readonly [number, number],
            pts[(i + 1) % pts.length] as readonly [number, number],
            width,
            s,
          );
          list.segment(p0, p1, width, color, clip, stroke.cap !== "butt");
        }
      }

      if (node.icon) {
        // The em box is P device pixels, centered in the snapped box on whole pixels; bin 0.
        const { name, size } = node.icon;
        const p = Math.round(size * s);
        const inst = atlas.engine.primary({ family: "icon", size });
        const glyph = atlas.engine.glyphFor(inst, iconCodePoint(name, size));
        const entry = atlas.glyph(inst, glyph, p * 64, 0);
        if (entry && entry.width > 0) {
          const x = box[0] + Math.floor((bw - p) / 2) + entry.left;
          const y = box[1] + Math.floor((bh - p) / 2) + p - entry.top;
          list.glyph(
            [x, y, entry.width, entry.height],
            [entry.x, entry.y, entry.x + entry.width, entry.y + entry.height],
            strokeColor,
            clip,
            entry.page,
          );
        }
      }

      paintText(item, style, node.textInput ? clipOf(item).index : clip, opacity, focused);
    }

    function paintText(
      item: LaidOutUiNode,
      style: UiStyle,
      clip: number,
      opacity: number,
      focused: boolean,
    ): void {
      const { node } = item;
      const edit = node.textInput;
      const raw = edit
        ? controller
          ? controller.displayTextFor(tree, item)
          : edit.value
        : node.text
          ? plainText(node.text)
          : "";
      const shown = raw.length > 0 ? raw : (edit?.placeholder ?? "");
      const placeholder = raw.length === 0 && shown.length > 0;
      const own: UiText = edit
        ? {
            content: "",
            style: edit.style ?? DEFAULT_TEXT_STYLE,
            ...(edit.multiline ? { wrap: "word" as const } : {}),
          }
        : (node.text ?? { content: "", style: DEFAULT_TEXT_STYLE });
      // A text box shows plain strings; a text node keeps its spans.
      const text = (content: string): UiText => (edit ? { ...own, content } : own);
      // Text breaks or truncates at the content box; a text box lays its value out unbounded.
      const width = edit && !edit.multiline ? undefined : item.contentWidth;
      const left = item.contentX - (edit && focused ? textScroll(tree, item.id) : 0);
      const laid = layoutUiText(atlas.engine, text(shown), width, tree.locale);
      // One line centres its line box in the content box; more lines stack from the top.
      const top =
        laid.lineCount === 1
          ? item.contentY + Math.max(0, (item.contentHeight - laid.height) / 2)
          : item.contentY;
      const field =
        edit && focused && input
          ? layoutUiText(atlas.engine, text(raw), width, tree.locale)
          : undefined;
      const [from, to] = input?.selection ?? [0, 0];
      if (field && from !== to && !input?.imeComposing) {
        const fill = withOpacity(edit?.selectionColor ?? SELECTION, opacity);
        for (const r of field.selectionRects(from, to)) {
          list.rect(
            snapRect(left + r.x, top + r.y, r.width, r.height, s),
            [0, 0, 0, 0],
            fill,
            clip,
          );
        }
      }
      if (shown.length > 0) {
        const base = style.color ?? ([1, 1, 1, 1] as const);
        const color = withOpacity(
          placeholder ? [base[0], base[1], base[2], base[3] * 0.48] : base,
          opacity,
        );
        // The layout aligns each line in the content box it was given.
        paintTextLayout(list, atlas, laid, s, left, top, color, clip);
      }

      if (field && input?.caretVisible) {
        // The preedit is in the text shown, so the caret moves on by its cursor.
        const caretAt = field.caretRect(input.caret + (input.imeComposing ? input.imeCursor : 0));
        const caret = snapRect(left + caretAt.x, top + caretAt.y, 1.5, caretAt.height, s);
        list.rect(caret, [0, 0, 0, 0], withOpacity(style.color ?? [1, 1, 1, 1], opacity), clip);
      }
    }
  }
}
