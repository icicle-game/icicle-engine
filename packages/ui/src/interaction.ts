import type { HostInput, HostInputEvent, JsonValue, Nullable, Optional } from "@icicle-engine/core";
import {
  deleteBackward,
  deleteForward,
  nextGrapheme,
  nextWord,
  prevGrapheme,
  prevWord,
  replaceSelection,
  selectionOf,
  TextUndoStack,
  type UiTextEdit,
  wordAt,
} from "./text-edit.ts";
import {
  CARET_ROOM,
  isUiFocusable,
  isUiInteractive,
  type LaidOutUiNode,
  showsTooltip,
  textFieldLayout,
  textScroll,
  type UiDragPayload,
  type UiDropEffect,
  type UiKeyEvent,
  type UiNode,
  type UiPointerEvent,
  type UiRole,
  type UiTree,
} from "./ui-tree.ts";

/** How the focus last moved: only a keyboard move shows the focus ring. */
export type UiInputModality = "keyboard" | "pointer";

/** A drag under way: what it carries and where it would land. */
export interface UiDragState {
  readonly payload: UiDragPayload;
  readonly sourceId: string;
  readonly x: number;
  readonly y: number;
  /** The nearest node on the hover path whose `drop.accept` takes the payload. */
  readonly targetId: Nullable<string>;
  readonly effect: Optional<UiDropEffect>;
  /** What the target asked to draw, such as its insertion line. */
  readonly feedback: Optional<JsonValue>;
}

export interface UiInputState {
  /** The pressable node under the pointer: the nearest interactive one on the hover path. */
  readonly hoveredId: Nullable<string>;
  /** The hover path: the node under the pointer and all its ancestors. */
  readonly hovered: ReadonlySet<string>;
  /** The node with a tooltip under the pointer, at once. */
  readonly tooltipId: Nullable<string>;
  /** The node whose tooltip shows, once its delay has passed. */
  readonly shownTooltipId: Nullable<string>;
  readonly pointerX: number;
  readonly pointerY: number;
  /** The pressed node. */
  readonly activeId: Nullable<string>;
  readonly capturedId: Nullable<string>;
  readonly focusedId: Nullable<string>;
  /** Whether the focus ring shows: the focus moved by keyboard, or a text field has it. */
  readonly focusVisible: boolean;
  readonly modality: UiInputModality;
  /** The caret in the focused text field. */
  readonly caret: number;
  /** Whether the blinking caret is lit this frame. */
  readonly caretVisible: boolean;
  /** The selected range of the focused text field, start first. */
  readonly selection: readonly [number, number];
  readonly imeComposing: boolean;
  readonly imePreedit: string;
  readonly imeCursor: number;
  readonly pressedKeys: ReadonlySet<string>;
  readonly drag: Nullable<UiDragState>;
}

/** Keyboard dispatch stages the owner fills in, after the focused node and navigation. */
export interface UiKeyRouting {
  /** The Shortcuts of the Panel with the focus; true when one ran. */
  readonly panel?: Optional<(chord: string, panel: string, event: UiKeyEvent) => boolean>;
  /** The Shortcuts that work anywhere; true when one ran. */
  readonly global?: Optional<(chord: string, event: UiKeyEvent) => boolean>;
}

export type UiShortcutHandler = () => void;

type PointerEvent = Extract<HostInputEvent, { readonly kind: "pointer" }>;
type KeyEvent = Extract<HostInputEvent, { readonly kind: "key" }>;

const CTRL = 2;
const SHIFT = 1;
const ALT = 4;
const META = 8;

const NAMED_CODES: Readonly<Record<string, string>> = {
  Equal: "=",
  Minus: "-",
  BracketLeft: "[",
  BracketRight: "]",
  Semicolon: ";",
  Quote: "'",
  Comma: ",",
  Period: ".",
  Slash: "/",
  Backslash: "\\",
  Backquote: "`",
  Space: "Space",
  ArrowUp: "Up",
  ArrowDown: "Down",
  ArrowLeft: "Left",
  ArrowRight: "Right",
};

/**
 * The canonical chord of a key press, `[Ctrl+][Alt+][Shift+][Meta+]<Key>`: a letter by the
 * layout's `key`, everything else by the US name of the physical `code`, so Shift+= stays `=`.
 */
export function formatChord(key: string, code: string, modifiers: number): string {
  let name: string;
  if (/^[a-z]$/i.test(key)) name = key.toUpperCase();
  else if (/^Digit\d$/.test(code)) name = code.slice(5);
  else if (/^Key[A-Z]$/.test(code)) name = code.slice(3);
  else name = NAMED_CODES[code] ?? (code || (key === " " ? "Space" : key));
  const mods = [
    modifiers & CTRL ? "Ctrl+" : "",
    modifiers & ALT ? "Alt+" : "",
    modifiers & SHIFT ? "Shift+" : "",
    modifiers & META ? "Meta+" : "",
  ];
  return mods.join("") + name;
}

/** The chord as `registerShortcut` took it before: Ctrl, Shift, Alt, Meta and the `key`. */
function legacyCombo(key: string, modifiers: number): string {
  const parts: string[] = [];
  if (modifiers & CTRL) parts.push("Ctrl");
  if (modifiers & SHIFT) parts.push("Shift");
  if (modifiers & ALT) parts.push("Alt");
  if (modifiers & META) parts.push("Meta");
  parts.push(key.length === 1 ? key.toUpperCase() : key);
  return parts.join("+");
}

/** Composite widgets: one Tab stop, arrow keys move inside, along their axis. */
const COMPOSITES: Partial<Record<UiRole, "vertical" | "horizontal" | "both" | "grid">> = {
  list: "vertical",
  tree: "vertical",
  menu: "vertical",
  tablist: "horizontal",
  toolbar: "horizontal",
  radiogroup: "both",
  grid: "grid",
};
const WRAPPING: ReadonlySet<Optional<UiRole>> = new Set<UiRole>([
  "menu",
  "tablist",
  "toolbar",
  "radiogroup",
]);
const TYPE_AHEAD: ReadonlySet<Optional<UiRole>> = new Set<UiRole>(["list", "tree", "menu"]);
/** Roles an arrow key stops on even when disabled, so their reason can be read. */
const ITEM_ROLES: ReadonlySet<Optional<UiRole>> = new Set<UiRole>([
  "listitem",
  "treeitem",
  "gridcell",
  "menuitem",
  "tab",
  "button",
  "radio",
  "checkbox",
]);
/** Roles Enter and Space click. */
const ACTIVATES: ReadonlySet<Optional<UiRole>> = new Set<UiRole>([
  "button",
  "menuitem",
  "tab",
  "checkbox",
  "radio",
  "switch",
]);

/** The `buttons` bit of each `button`: primary, middle, secondary. */
const BUTTON_BITS: Readonly<Record<number, number>> = { 0: 1, 1: 4, 2: 2 };

const CLICK_MS = 400;
const CLICK_DISTANCE = 4;

/** Whether `p` is in the triangle from `apex` to the near edge of `rect`, the side facing it. */
export function inSafeTriangle(
  p: readonly [number, number],
  apex: readonly [number, number],
  rect: { readonly x: number; readonly y: number; readonly width: number; readonly height: number },
): boolean {
  const edgeX = apex[0] <= rect.x + rect.width / 2 ? rect.x : rect.x + rect.width;
  const a = apex;
  const b = [edgeX, rect.y] as const;
  const c = [edgeX, rect.y + rect.height] as const;
  const cross = (o: readonly number[], u: readonly number[], v: readonly number[]) =>
    ((u[0] as number) - (o[0] as number)) * ((v[1] as number) - (o[1] as number)) -
    ((u[1] as number) - (o[1] as number)) * ((v[0] as number) - (o[0] as number));
  const d1 = cross(a, b, p);
  const d2 = cross(b, c, p);
  const d3 = cross(c, a, p);
  const neg = d1 < 0 || d2 < 0 || d3 < 0;
  const pos = d1 > 0 || d2 > 0 || d3 > 0;
  return !(neg && pos);
}

/** The default drag preview: the payload's label in a capsule. */
export function defaultDragPreview(payload: UiDragPayload): UiNode {
  return {
    key: "capsule",
    style: {
      height: 24,
      maxWidth: 240,
      padding: [0, 8],
      radius: 4,
      background: [0.16, 0.17, 0.19, 0.96],
      color: [0.92, 0.93, 0.95, 1],
      shadows: [
        { x: 0, y: 1, blur: 2, spread: 0, color: [0, 0, 0, 0.24] },
        { x: 0, y: 2, blur: 6, spread: 0, color: [0, 0, 0, 0.16] },
      ],
    },
    text: { content: payload.label, style: { family: "ui", size: 12, lineHeight: 16 } },
  };
}

/** Text typed into a text box, kept in the tree's state store until the owner catches up. */
interface UiTextDraft {
  /** The node's value when the draft was last in step with it. */
  readonly seen: string;
  readonly text: string;
}

interface Press {
  readonly id: string;
  readonly targetId: string;
  readonly startX: number;
  readonly startY: number;
  readonly button: number;
  readonly clickCount: number;
  /** The node whose `drag` starts once the press moves past the threshold. */
  readonly dragSource: Optional<string>;
  moved: boolean;
}

interface Drag {
  readonly payload: UiDragPayload;
  readonly sourceId: string;
  /** Builds what follows the pointer, again when the owner's look changes. */
  readonly preview: () => UiNode;
  targetId: Nullable<string>;
  effect: Optional<UiDropEffect>;
  feedback: Optional<JsonValue>;
  hidePreview: boolean;
}

/** The layout chain from `entry` up to its root: the node, then its ancestors. */
function chain(entry: Optional<LaidOutUiNode>): LaidOutUiNode[] {
  const out: LaidOutUiNode[] = [];
  for (let at = entry ?? null; at !== null; at = at.parent) out.push(at);
  return out;
}

const rootOf = (entry: LaidOutUiNode): LaidOutUiNode => {
  let at = entry;
  while (at.parent) at = at.parent;
  return at;
};

/**
 * What stands in for a node `id` gone from the tree, such as a text box that became its value
 * again: the first focusable node in its nearest remaining parent.
 */
function standIn(tree: UiTree, id: string): Optional<LaidOutUiNode> {
  for (let cut = id.lastIndexOf("/"); cut > 0; cut = id.lastIndexOf("/", cut - 1)) {
    const parent = id.slice(0, cut);
    if (!tree.findLayout(parent)) continue;
    return tree.paintList.find((e) => e.id.startsWith(`${parent}/`) && isUiFocusable(e.node));
  }
  return undefined;
}

function plain(node: UiNode): Optional<string> {
  const c = node.text?.content;
  if (c === undefined) return undefined;
  return typeof c === "string" ? c : c.map((s) => s.text).join("");
}

/**
 * A Surface's input: hover path, presses and clicks, pointer capture, drag and drop, focus scopes
 * and keyboard navigation, keyboard routing, hover intent and tooltips, text editing with IME,
 * and overlay dismissal. Events go through `dispatchEvent`; `update` runs its timers each frame.
 */
export class UiInteractionController {
  readonly windowId: string;
  /** Milliseconds; the frame clock in tests. */
  now: () => number;
  /** The Panel and global stages of key dispatch. */
  keyRouting: UiKeyRouting = {};
  /** What a drag shows when its source has no preview. */
  dragPreview: (payload: UiDragPayload) => UiNode = defaultDragPreview;

  #host: Optional<HostInput>;
  #target: Nullable<string> = null;
  #hovered = new Set<string>();
  #hoveredId: Nullable<string> = null;
  #pointerX = 0;
  #pointerY = 0;
  #lastMoveAt = 0;
  #press: Nullable<Press> = null;
  #activeId: Nullable<string> = null;
  #capturedId: Nullable<string> = null;
  #locked = false;
  #lastX = 0;
  #lastY = 0;
  #lastClick: Nullable<{ x: number; y: number; at: number; button: number; count: number }> = null;
  #drag: Nullable<Drag> = null;
  #scrollbarDrag: Optional<(x: number, y: number) => void>;
  #focusedId: Nullable<string> = null;
  /** The focused text field's id, when a text field has the focus. */
  #editingId: Nullable<string> = null;
  #modality: UiInputModality = "pointer";
  #anchor = 0;
  #caret = 0;
  /** The focused field's text when it took the focus, which Esc goes back to. */
  #editStart = "";
  #imeComposing = false;
  #imePreedit = "";
  #imeCursor = 0;
  #clipboard = "";
  #lastCursor = "";
  readonly #pressedKeys = new Set<string>();
  /** Whether Alt is down with nothing pressed since, so letting it go is the Shortcut `Alt`. */
  #altAlone = false;
  readonly #shortcuts = new Map<string, UiShortcutHandler>();
  /** Per Panel, the node that last had the focus in it. */
  readonly #panelFocus = new Map<string, string>();
  /** Per Portal root, the node that had the focus before the focus went into it. */
  readonly #openers = new Map<string, string>();
  /** Per composite, the item that is its Tab stop. */
  readonly #roving = new Map<string, string>();
  #autoFocusSeen = new Set<string>();
  /** A row of a virtual list to focus once it is built. */
  #pendingIndex: Nullable<{ list: string; index: number }> = null;
  #typed = "";
  #typedAt = Number.NEGATIVE_INFINITY;
  readonly #intents = new Map<string, { since: number; fired: boolean }>();
  #safe: Nullable<{ apex: readonly [number, number]; submenu: string }> = null;
  #tooltipCandidate: Nullable<string> = null;
  #tooltipSince = 0;
  #tooltipShown: Nullable<string> = null;
  #tooltipClosedAt = Number.NEGATIVE_INFINITY;
  #tooltipSuppressed: Nullable<string> = null;
  #tooltipWarm = false;
  /** The tooltip the tree was last told to show. */
  #tooltipDrawn: Nullable<string> = null;
  #lastList: readonly LaidOutUiNode[] = [];
  #updatedAt = 0;
  /** When the caret last moved or the text changed, which its blink counts from. */
  #caretAt = 0;
  #caretOn = true;
  #signature = "";
  #revision = 0;

  constructor(windowId = "main", options: { readonly now?: Optional<() => number> } = {}) {
    this.windowId = windowId;
    // Without a clock no time passes: timers wait, and presses in one spot count as repeats.
    this.now = options.now ?? (() => 0);
  }

  /** Registers a global keyboard shortcut (e.g. `"Ctrl+S"`, `"F5"`, `"Delete"`). */
  registerShortcut(combo: string, handler: UiShortcutHandler): () => void {
    this.#shortcuts.set(combo, handler);
    return () => {
      if (this.#shortcuts.get(combo) === handler) this.#shortcuts.delete(combo);
    };
  }

  get state(): UiInputState {
    return {
      hoveredId: this.#hoveredId,
      hovered: this.#hovered,
      tooltipId: this.#tooltipCandidate,
      shownTooltipId: this.#tooltipShown,
      pointerX: this.#pointerX,
      pointerY: this.#pointerY,
      activeId: this.#activeId,
      capturedId: this.#capturedId,
      focusedId: this.#focusedId,
      focusVisible: this.#focusVisible,
      modality: this.#modality,
      caret: this.#caret,
      caretVisible: this.#caretOn,
      selection: [Math.min(this.#anchor, this.#caret), Math.max(this.#anchor, this.#caret)],
      imeComposing: this.#imeComposing,
      imePreedit: this.#imePreedit,
      imeCursor: this.#imeCursor,
      pressedKeys: this.#pressedKeys,
      drag: this.#drag && {
        payload: this.#drag.payload,
        sourceId: this.#drag.sourceId,
        x: this.#pointerX,
        y: this.#pointerY,
        targetId: this.#drag.targetId,
        effect: this.#drag.effect,
        feedback: this.#drag.feedback,
      },
    };
  }

  /** Goes up whenever something the tree paints from the input state changed. */
  get revision(): number {
    const d = this.#drag;
    const signature = [
      [...this.#hovered].join(","),
      this.#activeId,
      this.#focusedId,
      this.#focusVisible,
      this.#anchor,
      this.#caret,
      this.#caretOn,
      this.#imeComposing,
      this.#imePreedit,
      this.#imeCursor,
      d?.targetId,
      d?.effect,
      this.#tooltipShown,
    ].join("|");
    if (signature !== this.#signature) {
      this.#signature = signature;
      this.#revision++;
    }
    return this.#revision;
  }

  get #focusVisible(): boolean {
    return this.#focusedId !== null && (this.#modality === "keyboard" || this.#editingId !== null);
  }

  /**
   * Submits the focused one-line text box as Enter does, with what was typed; nothing for one in
   * a Portal, such as a Palette's or a dialog's, whose Enter is its own.
   */
  submitText(tree: UiTree): void {
    const entry = this.#focusedId === null ? undefined : tree.findLayout(this.#focusedId);
    const input = entry?.node.textInput;
    if (!entry || !input?.onSubmit || input.multiline) return;
    for (let at: Nullable<LaidOutUiNode> = entry; at !== null; at = at.parent) {
      if (at.node.portal) return;
    }
    input.onSubmit(this.#edit(tree, entry).text);
  }

  /** Returns the visual text for a text box, including inline IME preedit when composing. */
  displayTextFor(tree: UiTree, entry: LaidOutUiNode): string {
    const base = this.#textOf(tree, entry.id, entry.node);
    if (this.#focusedId === entry.id && this.#imeComposing && this.#imePreedit.length > 0) {
      const pos = Math.min(Math.max(0, this.#caret), base.length);
      return base.slice(0, pos) + this.#imePreedit + base.slice(pos);
    }
    return base;
  }

  /** The text box's current text: what was typed, until the owner rebuilds it with a new value. */
  #textOf(tree: UiTree, id: string, node: UiNode): string {
    const value = node.textInput?.value ?? "";
    const draft = tree.state.get<UiTextDraft>(id, "text");
    if (!draft || draft.seen === value) return draft?.text ?? value;
    tree.state.delete(id, "text");
    return value;
  }

  /** Synchronizes the Host IME candidate rectangle with the caret of the focused text field. */
  syncIme(tree: UiTree, hostInput?: HostInput): void {
    const host = hostInput ?? this.#host;
    if (!host?.setImeState) return;
    const laid = this.#focusedId === null ? undefined : tree.findLayout(this.#focusedId);
    if (!laid?.node.textInput) {
      host.setImeState(this.windowId, null);
      return;
    }
    const text = this.#textOf(tree, laid.id, laid.node);
    const s = tree.scale || 1;
    const field =
      tree.textEngine &&
      textFieldLayout(tree.textEngine, laid, text, tree.locale, textScroll(tree, laid.id));
    const r = field?.layout.caretRect(this.#caret);
    const rect: readonly [number, number, number, number] =
      field && r
        ? [(field.x + r.x) * s, (field.y + r.y) * s, Math.max(1, r.width) * s, r.height * s]
        : [laid.x * s, laid.y * s, laid.width * s, laid.height * s];
    host.setImeState(this.windowId, {
      rect,
      text,
      selection: [...selectionOf(this.#edit(tree, laid))],
    });
  }

  processEvents(tree: UiTree, events: readonly HostInputEvent[], hostInput?: HostInput): void {
    for (const event of events) {
      if (event.window !== this.windowId) continue;
      this.dispatchEvent(tree, event, hostInput);
    }
  }

  /** Dispatches one Host event; returns whether the UI used it. */
  dispatchEvent(tree: UiTree, event: HostInputEvent, hostInput?: HostInput): boolean {
    this.#host = hostInput;
    switch (event.kind) {
      case "pointer":
        return this.#handlePointer(tree, event);
      case "wheel":
        this.#hideTooltip("dismiss");
        return tree.wheel(event.x, event.y, event.dx, event.dy, event.modifiers);
      case "key":
        return this.#handleKey(tree, event);
      case "text":
        return this.#handleText(tree, event.text);
      case "ime":
        return this.#handleIme(tree, event);
      case "drop":
        return this.#dropFiles(tree, event.x, event.y, event.paths);
      case "focus":
        if (!event.focused) this.#blurWindow(tree);
        return false;
    }
  }

  /**
   * Runs the frame's timers on the tree as last laid out: hover intents, the safe triangle's
   * grace, tooltips, focus going back to a closed Portal's opener and `autoFocus`. Returns whether
   * a timer is still waiting, so the caller keeps drawing frames.
   */
  update(tree: UiTree, hostInput?: HostInput): boolean {
    if (hostInput) this.#host = hostInput;
    const now = this.now();
    const list = tree.paintList;
    if (list !== this.#lastList) {
      this.#lastList = list;
      this.#afterLayout(tree);
    }
    const { delay } = tree.motion.tokens;
    let waiting = false;
    if (this.#safe) {
      if (now - this.#lastMoveAt >= delay.submenuGrace) this.#releaseSafe(now);
      else waiting = true;
    }
    for (const [id, intent] of this.#intents) {
      if (intent.fired) continue;
      const hi = tree.findNode(id)?.hoverIntent;
      if (!hi || !this.#runsNow(hi.duringDrag)) continue;
      if (now - intent.since >= hi.delay) {
        intent.fired = true;
        hi.onIntent();
      } else waiting = true;
    }
    const candidate = this.#tooltipCandidate;
    if (candidate !== null && this.#tooltipShown === null) {
      const warm = now - this.#tooltipClosedAt <= delay.tooltipWarmWindow;
      if (now - this.#tooltipSince >= (warm ? delay.tooltipWarm : delay.tooltip)) {
        this.#tooltipShown = candidate;
        this.#tooltipWarm = warm;
      } else waiting = true;
    }
    if (this.#tooltipShown !== this.#tooltipDrawn) {
      this.#tooltipDrawn = this.#tooltipShown;
      // A warm tooltip changes content without entering again.
      tree.showTooltip(this.#tooltipShown, this.#tooltipWarm);
    }
    if (this.#editingId !== null) {
      // The caret blinks from the last edit or move, and rests lit once idle.
      const since = now - this.#caretAt;
      this.#caretOn = since >= delay.caretIdle || Math.floor(since / delay.caretBlink) % 2 === 0;
      if (since < delay.caretIdle) waiting = true;
    }
    const dt = Math.min(0.1, Math.max(0, (now - this.#updatedAt) / 1000));
    this.#updatedAt = now;
    if (this.#drag && this.#autoScroll(tree, dt)) waiting = true;
    return waiting;
  }

  /**
   * Scrolls the nearest scroll container under a drag whose edge the pointer is within
   * `drag.autoScrollEdge` of, at `20 + 980 (1 - d / edge)^2` px/s; whether it is scrolling.
   */
  #autoScroll(tree: UiTree, dt: number): boolean {
    const edge = tree.motion.tokens.drag.autoScrollEdge;
    const speed = (d: number) =>
      d < edge ? (20 + 980 * (1 - Math.max(0, d) / edge) ** 2) * dt : 0;
    const x = this.#pointerX;
    const y = this.#pointerY;
    for (const id of this.#hovered) {
      const box = tree.findLayout(id);
      if (box?.node.style?.overflow !== "scroll") continue;
      const dy = speed(y - box.y) > 0 ? -speed(y - box.y) : speed(box.y + box.height - y);
      const dx = speed(x - box.x) > 0 ? -speed(x - box.x) : speed(box.x + box.width - x);
      if (dx === 0 && dy === 0) continue;
      const before = tree.scrollPosition(id);
      tree.scrollBy(id, dx, dy);
      const after = tree.scrollPosition(id);
      if (after[0] !== before[0] || after[1] !== before[1]) return true;
    }
    return false;
  }

  /** Puts `text` on the clipboard a text field pastes from: the Host's, when it has one. */
  copy(text: string): void {
    this.#clipboard = text;
    void this.#host?.writeClipboard?.(text);
  }

  /** The clipboard's text: the Host's, when it has one, else what `copy` put on it last. */
  paste(): Promise<string> {
    const read = this.#host?.readClipboard;
    return read ? read.call(this.#host) : Promise.resolve(this.#clipboard);
  }

  /** Moves the focus to `id`, or clears it; a move a Shortcut makes counts as from the keyboard. */
  focus(tree: UiTree, id: Nullable<string>, modality: UiInputModality = "keyboard"): void {
    this.#setFocus(tree, id === null ? null : (tree.findLayout(id) ?? null), modality);
  }

  /** The Panel the focus is in; while an overlay has it, the Panel of the node that opened it. */
  focusedPanel(tree: UiTree): Nullable<string> {
    const entry = this.#focusedId === null ? undefined : tree.findLayout(this.#focusedId);
    return entry ? this.#panelOf(tree, entry) : null;
  }

  /** Focuses row `index` of the virtual list `list`, scrolling it in and building it first if need be. */
  focusIndex(tree: UiTree, list: string, index: number): void {
    const count = tree.findNode(list)?.virtual?.count ?? 0;
    const at = Math.max(0, Math.min(count - 1, index));
    const built = this.#items(tree, tree.findLayout(list) as LaidOutUiNode).find(
      (e) => tree.virtualIndexOf(e.id) === at,
    );
    tree.scrollToIndex(list, at);
    if (built) {
      this.#setFocus(tree, built, "keyboard");
      this.#pendingIndex = null;
    } else this.#pendingIndex = { list, index: at };
  }

  #runsNow(duringDrag: Optional<boolean>): boolean {
    return (this.#drag !== null) === (duringDrag === true);
  }

  #setCursor(cursor: string): void {
    if (cursor === this.#lastCursor) return;
    this.#lastCursor = cursor;
    this.#host?.setCursor?.(this.windowId, cursor);
  }

  #cursorFor(path: readonly LaidOutUiNode[]): string {
    for (const e of path) {
      if (e.node.states?.disabled) return "default";
      if (e.node.style?.cursor) return e.node.style.cursor;
      if (e.node.role === "button") return "pointer";
      if (e.node.textInput) return "text";
    }
    return "default";
  }

  // ---- Hover ----

  /** Moves the hover path to what is under `(x, y)`, with enter and leave callbacks and intents. */
  #hover(tree: UiTree, x: number, y: number): LaidOutUiNode[] {
    const target = tree.pick(x, y);
    const path = chain(target);
    const next = new Set(path.map((e) => e.id));
    const now = this.now();
    for (const id of this.#hovered) {
      if (next.has(id)) continue;
      const node = tree.findNode(id);
      node?.onPointerLeave?.();
      this.#intents.delete(id);
      const submenu = node?.hoverIntent?.safeTriangle;
      const rect = submenu ? tree.findLayout(submenu) : undefined;
      if (submenu && rect && !next.has(submenu)) {
        this.#safe = { apex: [this.#lastX, this.#lastY], submenu };
      }
    }
    for (const e of [...path].reverse()) {
      if (this.#hovered.has(e.id)) continue;
      e.node.onPointerEnter?.();
      if (e.node.hoverIntent && !this.#safe) this.#intents.set(e.id, { since: now, fired: false });
    }
    this.#hovered = next;
    this.#target = target?.id ?? null;
    this.#hoveredId = this.#pressable(path)?.id ?? this.#target;
    return path;
  }

  /** The submenu safe triangle: while the pointer heads for the submenu, crossed nodes wait. */
  #checkSafe(tree: UiTree, x: number, y: number): void {
    const safe = this.#safe;
    if (!safe) return;
    const rect = tree.findLayout(safe.submenu);
    if (!rect || !inSafeTriangle([x, y], safe.apex, rect)) this.#releaseSafe(this.now());
    else this.#safe = { ...safe, apex: [x, y] };
  }

  #releaseSafe(now: number): void {
    this.#safe = null;
    // The nodes the pointer is on now start their timers from here.
    this.#intents.clear();
    for (const id of this.#hovered) this.#intents.set(id, { since: now, fired: false });
  }

  #pressable(path: readonly LaidOutUiNode[]): Optional<LaidOutUiNode> {
    for (const e of path) {
      if (e.node.states?.disabled) return undefined;
      if (isUiInteractive(e.node)) return e;
    }
    return undefined;
  }

  // ---- Tooltips ----

  /**
   * `close` hides the tooltip shown; `dismiss` also forgets the node it waits on until the pointer
   * moves; `suppress` keeps it away from that node until the pointer leaves it.
   */
  #hideTooltip(how: "close" | "dismiss" | "suppress"): void {
    if (this.#tooltipShown !== null) this.#tooltipClosedAt = this.now();
    this.#tooltipShown = null;
    if (how === "close" || this.#tooltipCandidate === null) return;
    if (how === "suppress") this.#tooltipSuppressed = this.#tooltipCandidate;
    this.#tooltipCandidate = null;
  }

  #setTooltipCandidate(hit: Nullable<string>): void {
    if (hit !== this.#tooltipSuppressed) this.#tooltipSuppressed = null;
    const id = hit === this.#tooltipSuppressed ? null : hit;
    if (id === this.#tooltipCandidate) return;
    this.#hideTooltip("close");
    this.#tooltipCandidate = id;
    this.#tooltipSince = this.now();
  }

  // ---- Pointer ----

  #pointerEvent(
    entry: LaidOutUiNode,
    targetId: string,
    e: PointerEvent,
    clickCount: number,
    stop: () => void,
  ): UiPointerEvent {
    return {
      nodeId: entry.id,
      targetId,
      pressedId: this.#press?.id ?? null,
      x: e.x,
      y: e.y,
      button: e.button,
      modifiers: e.modifiers,
      clickCount,
      stop,
      capture: (options) => this.#capture(entry.id, options?.pointerLock === true),
    };
  }

  /** Runs `handler` of each node on `path` until one stops the event; whether any ran. */
  #bubble(
    path: readonly LaidOutUiNode[],
    handler: (node: UiNode) => Optional<(e: UiPointerEvent) => void>,
    e: PointerEvent,
    clickCount: number,
  ): boolean {
    let stopped = false;
    let ran = false;
    const targetId = path[0]?.id ?? "";
    for (const entry of path) {
      const h = handler(entry.node);
      if (!h) continue;
      ran = true;
      h(this.#pointerEvent(entry, targetId, e, clickCount, () => (stopped = true)));
      if (stopped) break;
    }
    return ran;
  }

  #capture(id: string, pointerLock: boolean): void {
    this.#capturedId = id;
    if (pointerLock && !this.#locked) {
      this.#locked = true;
      this.#host?.setPointerLock?.(this.windowId, true);
    }
  }

  /**
   * Cancels the drag or the captured gesture under way, as Esc does: a captured node's
   * `onPointerCancel` puts things back. Answers whether there was one.
   */
  cancelGesture(tree: UiTree): boolean {
    if (this.#drag) this.#endDrag(tree);
    else if (this.#capturedId !== null) {
      const captured = tree.findNode(this.#capturedId);
      this.#release();
      captured?.onPointerCancel?.();
    } else return false;
    return true;
  }

  #release(): void {
    this.#capturedId = null;
    this.#activeId = null;
    this.#press = null;
    if (this.#locked) {
      this.#locked = false;
      this.#host?.setPointerLock?.(this.windowId, false);
    }
  }

  #handlePointer(tree: UiTree, e: PointerEvent): boolean {
    // Alt held through a press, such as for an orbit, is no Shortcut of its own.
    if (e.phase === "down") this.#altAlone = false;
    if (e.x !== this.#pointerX || e.y !== this.#pointerY) this.#lastMoveAt = this.now();
    this.#lastX = this.#pointerX;
    this.#lastY = this.#pointerY;
    this.#pointerX = e.x;
    this.#pointerY = e.y;

    const scrollbar = this.#scrollbarDrag;
    if (scrollbar) {
      if (e.phase === "move" && e.buttons !== 0) scrollbar(e.x, e.y);
      else this.#scrollbarDrag = undefined;
      return true;
    }
    if (this.#drag) return this.#dragPointer(tree, e);
    if (this.#capturedId !== null) {
      const held = this.#press ? (BUTTON_BITS[this.#press.button] ?? 0) : 0;
      // A press of the held button again, or one without it, means its release never came.
      const again =
        e.phase === "down" && (e.button === this.#press?.button || (e.buttons & held) === 0);
      if ((e.phase === "move" && e.buttons === 0) || again) {
        // Released outside the window, such as after a window manager drag took over.
        this.#letGo(tree);
      } else return this.#capturedPointer(tree, e);
    }

    if (e.phase === "down") return this.#down(tree, e);
    this.#checkSafe(tree, e.x, e.y);
    const path = this.#hover(tree, e.x, e.y);
    this.#setCursor(this.#cursorFor(path));
    if (e.phase === "move") {
      this.#setTooltipCandidate(
        e.buttons === 0 ? (tree.hitTestTooltip(e.x, e.y)?.id ?? null) : null,
      );
      this.#bubble(path, (n) => n.onPointerMove, e, 0);
    } else if (e.phase === "cancel") {
      this.#hovered = new Set();
      this.#hoveredId = null;
      this.#setTooltipCandidate(null);
      this.#setCursor("default");
    }
    return path.length > 0;
  }

  #down(tree: UiTree, e: PointerEvent): boolean {
    this.#modality = "pointer";
    this.#setTooltipCandidate(tree.hitTestTooltip(e.x, e.y)?.id ?? null);
    this.#hideTooltip("suppress");
    if (e.button === 0) {
      this.#scrollbarDrag = tree.pressScrollbar(e.x, e.y);
      if (this.#scrollbarDrag) return true;
    }
    let path = this.#hover(tree, e.x, e.y);
    const overlays = this.#overlays(tree);
    const target = path[0];
    if (overlays.length > 0 && !(target && rootOf(target).layer !== "base")) {
      for (const o of [...overlays].reverse()) o.node.portal?.onDismiss?.("outside");
      // The press that closed them does not reach what is below, except a right press.
      if (e.button !== 2) return true;
    }
    let pressed = this.#pressable(path);
    if (e.button !== 0 && pressed?.node.primaryButtonOnly) {
      pressed = tree.hitTest(e.x, e.y, (n) => !n.primaryButtonOnly && isUiInteractive(n));
      path = chain(pressed);
    }
    const now = this.now();
    const last = this.#lastClick;
    const clickCount =
      last &&
      last.button === e.button &&
      now - last.at <= CLICK_MS &&
      Math.hypot(e.x - last.x, e.y - last.y) <= CLICK_DISTANCE
        ? last.count + 1
        : 1;
    this.#lastClick = { x: e.x, y: e.y, at: now, button: e.button, count: clickCount };

    const focusable = path.find((n) => isUiFocusable(n.node));
    if (focusable) {
      const selectAll =
        focusable.id !== this.#focusedId && focusable.node.textInput?.selectOnFocus === true;
      this.#setFocus(tree, focusable, "pointer");
      if (focusable.node.textInput && !selectAll) this.#placeCaret(tree, focusable, e, clickCount);
    } else {
      const panel = path.find((n) => n.node.panel !== undefined);
      this.#setFocus(tree, panel ? (this.#panelTarget(tree, panel) ?? null) : null, "pointer");
    }

    if (pressed) {
      this.#press = {
        id: pressed.id,
        targetId: path[0]?.id ?? pressed.id,
        startX: e.x,
        startY: e.y,
        button: e.button,
        clickCount,
        dragSource: path.find((n) => n.node.drag !== undefined)?.id,
        moved: false,
      };
      this.#activeId = pressed.id;
      this.#capturedId = pressed.id;
    } else this.#press = null;
    this.#bubble(path, (n) => n.onPointerDown, e, clickCount);
    return path.length > 0;
  }

  #capturedPointer(tree: UiTree, e: PointerEvent): boolean {
    const press = this.#press;
    const capId = this.#capturedId as string;
    const captured = tree.findLayout(capId);
    if (e.phase === "move") {
      this.#setTooltipCandidate(null);
      // A Host that refused the lock sends no dx; the pointer position still moves.
      const dx = this.#locked && e.dx !== undefined ? e.dx : e.x - this.#lastX;
      const dy = this.#locked && e.dy !== undefined ? e.dy : e.y - this.#lastY;
      if (press && !press.moved) {
        const threshold = tree.motion.tokens.drag.threshold;
        if (Math.hypot(e.x - press.startX, e.y - press.startY) > threshold) {
          press.moved = true;
          this.#hideTooltip("suppress");
          if (press.dragSource && press.button === 0 && !this.#locked) {
            return this.#startDrag(tree, press.dragSource, e);
          }
        }
      }
      if (captured) {
        this.#setCursor(this.#cursorFor(chain(captured)));
        if (captured.node.textInput && press?.id === capId) {
          this.#caret = this.#indexAt(tree, captured, e.x, e.y);
          this.#reveal(tree, captured);
        }
        // A move reports the button that started the gesture.
        const held = { ...e, button: press?.button ?? 0 };
        const ev = this.#pointerEvent(captured, capId, held, 0, () => {});
        captured.node.onPointerMove?.(ev);
        captured.node.onDrag?.({
          ...ev,
          dx,
          dy,
          startX: press?.startX ?? e.x,
          startY: press?.startY ?? e.y,
        });
      }
      return true;
    }
    if (e.phase === "down") {
      if (captured)
        captured.node.onCapturePress?.(this.#pointerEvent(captured, capId, e, 0, () => {}));
      return true;
    }
    this.#release();
    if (captured) captured.node.onPointerUp?.(this.#pointerEvent(captured, capId, e, 0, () => {}));
    const path = this.#hover(tree, e.x, e.y);
    this.#setCursor(this.#cursorFor(path));
    if (e.phase === "up" && press && !press.moved && path.some((n) => n.id === press.id)) {
      const node = tree.findNode(press.id);
      const entry = tree.findLayout(press.id) as LaidOutUiNode;
      const ev = this.#pointerEvent(entry, press.targetId, e, press.clickCount, () => {});
      if (e.button === 2) {
        // A right click opens the context menu of the nearest node that has one.
        let at: Nullable<LaidOutUiNode> = entry;
        while (at && !at.node.onRightClick) at = at.parent;
        at?.node.onRightClick?.(ev);
      } else node?.onClick?.(ev);
    }
    return true;
  }

  // ---- Drag and drop ----

  /** Builds the shown drag preview again, such as once the Theme changed during the drag. */
  refreshDragPreview(tree: UiTree): void {
    const drag = this.#drag;
    if (drag && !drag.hidePreview)
      tree.setDragPreview(drag.preview(), [this.#pointerX, this.#pointerY]);
  }

  /**
   * Asks the drop targets under a resting drag again, such as once one learned what is under the
   * pointer after it stopped.
   */
  retarget(tree: UiTree): void {
    if (this.#drag) this.#dragOver(tree, this.#pointerX, this.#pointerY);
  }

  #startDrag(tree: UiTree, sourceId: string, e: PointerEvent): boolean {
    const source = tree.findNode(sourceId);
    const spec = source?.drag;
    if (!spec) return true;
    const payload = spec.payload();
    this.#release();
    this.#drag = {
      payload,
      sourceId,
      preview: () => spec.preview?.() ?? this.dragPreview(payload),
      targetId: null,
      effect: undefined,
      feedback: undefined,
      hidePreview: false,
    };
    this.#hideTooltip("suppress");
    this.#dragOver(tree, e.x, e.y);
    return true;
  }

  /** Finds the nearest accepting node under `(x, y)` and updates the target and preview. */
  #dragOver(tree: UiTree, x: number, y: number): void {
    const drag = this.#drag as Drag;
    const path = this.#hover(tree, x, y);
    let target: Nullable<string> = null;
    let effect: Optional<UiDropEffect>;
    let feedback: Optional<JsonValue>;
    let hidePreview = false;
    for (const e of path) {
      const answer = e.node.drop?.accept(drag.payload, [x, y]);
      if (answer === undefined) continue;
      target = e.id;
      if (typeof answer === "string") effect = answer;
      else ({ effect, feedback, hidePreview = false } = answer);
      break;
    }
    const changed =
      target !== drag.targetId ||
      effect !== drag.effect ||
      JSON.stringify(feedback) !== JSON.stringify(drag.feedback);
    Object.assign(drag, { targetId: target, effect, feedback, hidePreview });
    // A target draws its feedback in its build.
    if (changed) tree.invalidate();
    tree.setDragPreview(hidePreview ? null : drag.preview(), [x, y]);
    this.#setCursor(target === null ? "not-allowed" : "default");
  }

  #dragPointer(tree: UiTree, e: PointerEvent): boolean {
    const drag = this.#drag as Drag;
    if (e.phase === "move" && e.buttons !== 0) {
      this.#dragOver(tree, e.x, e.y);
      return true;
    }
    if (e.phase === "up" || (e.phase === "move" && e.buttons === 0)) {
      const node = drag.targetId === null ? undefined : tree.findNode(drag.targetId);
      this.#endDrag(tree);
      if (node?.drop && drag.effect) node.drop.onDrop(drag.payload, [e.x, e.y], drag.effect);
    } else if (e.phase === "cancel") this.#endDrag(tree);
    return true;
  }

  #endDrag(tree: UiTree): void {
    this.#drag = null;
    tree.setDragPreview(null);
    tree.invalidate();
    const path = this.#hover(tree, this.#pointerX, this.#pointerY);
    this.#setCursor(this.#cursorFor(path));
  }

  #dropFiles(tree: UiTree, x: number, y: number, paths: readonly string[]): boolean {
    const name = paths[0]?.split(/[\\/]/).pop() ?? "";
    const payload: UiDragPayload = {
      kind: "files",
      data: { paths: [...paths] },
      label: paths.length > 1 ? `${name} +${paths.length - 1}` : name,
    };
    for (const e of chain(tree.pick(x, y))) {
      const answer = e.node.drop?.accept(payload, [x, y]);
      if (answer === undefined) continue;
      e.node.drop?.onDrop(payload, [x, y], typeof answer === "string" ? answer : answer.effect);
      return true;
    }
    return false;
  }

  // ---- Window focus ----

  /** The window lost the system focus: overlays close, a drag ends, a capture lets go. */
  #blurWindow(tree: UiTree): void {
    for (const o of [...this.#overlays(tree)].reverse()) o.node.portal?.onDismiss?.("blur");
    if (this.#drag) this.#endDrag(tree);
    this.#scrollbarDrag = undefined;
    this.#letGo(tree);
  }

  /** Ends a captured gesture where the pointer last was, as its release would, without a click. */
  #letGo(tree: UiTree): void {
    const captured = this.#capturedId === null ? undefined : tree.findLayout(this.#capturedId);
    const press = this.#press;
    this.#release();
    if (captured) {
      captured.node.onPointerUp?.({
        nodeId: captured.id,
        targetId: press?.targetId ?? captured.id,
        pressedId: press?.id ?? null,
        x: this.#pointerX,
        y: this.#pointerY,
        button: press?.button ?? 0,
        modifiers: 0,
        clickCount: 0,
        stop: () => {},
        capture: () => {},
      });
    }
    this.#pressedKeys.clear();
    this.#hideTooltip("dismiss");
    this.#tooltipCandidate = null;
    this.#safe = null;
    this.#intents.clear();
    this.#imeComposing = false;
    this.#imePreedit = "";
    this.#imeCursor = 0;
  }

  /** The open overlay-layer Portals that can be dismissed, oldest first. */
  #overlays(tree: UiTree): LaidOutUiNode[] {
    return tree.paintList.filter(
      (e) =>
        e.parent === null &&
        e.layer === "overlay" &&
        e.node.portal?.onDismiss !== undefined &&
        !tree.motion.leaving(e.id),
    );
  }

  // ---- Focus ----

  /** The Panel `entry` is in: a Portal's is that of the node that opened it, or of its owner. */
  #panelOf(tree: UiTree, entry: LaidOutUiNode): Nullable<string> {
    for (const e of chain(entry)) if (e.node.panel !== undefined) return e.node.panel;
    const root = rootOf(entry);
    if (root.layer === "base") return null;
    const opener = this.#openers.get(root.id);
    const from = opener === undefined ? undefined : tree.findLayout(opener);
    if (from) return this.#panelOf(tree, from);
    // A Portal's id starts with the id of the node it was built under.
    for (let id = root.id; id.includes("/"); ) {
      id = id.slice(0, id.lastIndexOf("/"));
      const owner = tree.findLayout(id);
      if (owner) return this.#panelOf(tree, owner);
    }
    return null;
  }

  /** What a Panel focuses when entered: its last focus, its default, or its first Tab stop. */
  #panelTarget(tree: UiTree, panel: LaidOutUiNode): Optional<LaidOutUiNode> {
    const id = panel.node.panel as string;
    const remembered = this.#panelFocus.get(id);
    const last = remembered === undefined ? undefined : tree.findLayout(remembered);
    if (last && isUiFocusable(last.node)) return last;
    const inside = tree.paintList.filter((e) => chain(e).includes(panel));
    return (
      inside.find((e) => e.node.defaultFocus && isUiFocusable(e.node)) ??
      this.#tabStops(tree, panel)[0]
    );
  }

  #setFocus(tree: UiTree, next: Nullable<LaidOutUiNode>, modality: UiInputModality): void {
    this.#modality = modality;
    const nextId = next?.id ?? null;
    if (nextId === this.#focusedId) return;
    const prev = this.#focusedId === null ? undefined : tree.findLayout(this.#focusedId);
    if (this.#focusedId !== null) {
      this.#imeComposing = false;
      this.#imePreedit = "";
      this.#imeCursor = 0;
      // A field shows its start again once it is left.
      tree.state.delete(this.#focusedId, "scrollX");
      prev?.node.onBlur?.();
    }
    if (next) {
      const root = rootOf(next);
      if (root.layer !== "base" && this.#focusedId !== null && (!prev || rootOf(prev) !== root)) {
        if (!this.#openers.has(root.id)) this.#openers.set(root.id, this.#focusedId);
      }
      const panel = this.#panelOf(tree, next);
      if (panel !== null && root.layer === "base") this.#panelFocus.set(panel, next.id);
      const composite = this.#compositeOf(next);
      if (composite) this.#roving.set(composite.id, next.id);
    }
    this.#focusedId = nextId;
    this.#editingId = next?.node.textInput ? nextId : null;
    this.#caretAt = this.now();
    this.#caretOn = true;
    if (next?.node.textInput) {
      const text = this.#textOf(tree, next.id, next.node);
      this.#editStart = text;
      // Tabbing in selects it all; a press places the caret where it lands.
      const all = next.node.textInput.selectOnFocus ?? modality === "keyboard";
      this.#anchor = all ? 0 : text.length;
      this.#caret = text.length;
    } else {
      this.#anchor = 0;
      this.#caret = 0;
    }
    if (next) this.#reveal(tree, next);
    next?.node.onFocus?.();
    if (next && modality === "keyboard") {
      const tip = chain(next).find((e) => e.node.tooltip !== undefined);
      this.#setTooltipCandidate(tip && showsTooltip(tip.node) ? tip.id : null);
    }
    this.syncIme(tree);
  }

  /** After a new layout: a Portal that closed hands the focus back; `autoFocus` nodes take it. */
  #afterLayout(tree: UiTree): void {
    const closing = (portal: string) => !tree.findLayout(portal) || tree.motion.leaving(portal);
    // Innermost first, over a copy: handing the focus back records openers again.
    for (const [portal, opener] of [...this.#openers].reverse()) {
      if (!closing(portal)) continue;
      this.#openers.delete(portal);
      const focused = this.#focusedId === null ? undefined : tree.findLayout(this.#focusedId);
      let back = tree.findLayout(opener) ?? standIn(tree, opener);
      // An opener in a Portal closing too hands the focus on to that Portal's opener.
      const passed = new Set<string>();
      for (let root = back && rootOf(back); root && root.layer !== "base" && closing(root.id); ) {
        if (passed.has(root.id)) break;
        passed.add(root.id);
        const next = this.#openers.get(root.id);
        back = next === undefined ? undefined : tree.findLayout(next);
        root = back && rootOf(back);
      }
      if (back && (!focused || rootOf(focused).id === portal)) {
        this.#setFocus(tree, back, this.#modality);
      }
    }
    if (this.#focusedId !== null && !tree.findLayout(this.#focusedId)) {
      this.#focusedId = null;
      this.#editingId = null;
    }
    const seen = new Set<string>();
    for (const e of tree.paintList) {
      if (!e.node.autoFocus) continue;
      seen.add(e.id);
      if (!this.#autoFocusSeen.has(e.id)) this.#setFocus(tree, e, this.#modality);
    }
    this.#autoFocusSeen = seen;
    const pending = this.#pendingIndex;
    if (pending) {
      const list = tree.findLayout(pending.list);
      const row =
        list && this.#items(tree, list).find((e) => tree.virtualIndexOf(e.id) === pending.index);
      if (row) {
        this.#pendingIndex = null;
        this.#setFocus(tree, row, "keyboard");
      }
    }
    if (this.#capturedId === null && this.#drag === null && this.#hovered.size > 0) {
      this.#hover(tree, this.#pointerX, this.#pointerY);
    }
  }

  /** The nearest composite widget above `entry`. */
  #compositeOf(entry: LaidOutUiNode): Optional<LaidOutUiNode> {
    for (let at = entry.parent; at !== null; at = at.parent) {
      if (at.node.role && COMPOSITES[at.node.role]) return at;
    }
    return undefined;
  }

  /** The items arrow keys move between in `composite`, in tree order. */
  #items(tree: UiTree, composite: LaidOutUiNode): LaidOutUiNode[] {
    return tree.paintList.filter(
      (e) =>
        e !== composite &&
        this.#compositeOf(e) === composite &&
        (isUiFocusable(e.node) ||
          (e.node.states?.disabled === true && ITEM_ROLES.has(e.node.role))),
    );
  }

  /** Where Tab and the Panel's default stop: a Panel, an overlay or the whole base tree. */
  #scopeOf(entry: LaidOutUiNode): LaidOutUiNode {
    for (const e of chain(entry)) if (e.node.panel !== undefined || e.parent === null) return e;
    return entry;
  }

  #tabStops(tree: UiTree, scope: LaidOutUiNode): LaidOutUiNode[] {
    const stops: LaidOutUiNode[] = [];
    const taken = new Set<LaidOutUiNode>();
    for (const e of tree.paintList) {
      if (!isUiFocusable(e.node) || this.#scopeOf(e) !== scope) continue;
      const composite = this.#compositeOf(e);
      if (!composite) {
        stops.push(e);
        continue;
      }
      if (taken.has(composite)) continue;
      taken.add(composite);
      const items = this.#items(tree, composite).filter((i) => isUiFocusable(i.node));
      const remembered = this.#roving.get(composite.id);
      const stop =
        items.find((i) => i.id === remembered) ??
        items.find((i) => i.node.states?.selected) ??
        items[0];
      if (stop) stops.push(stop);
    }
    return stops;
  }

  #tab(tree: UiTree, back: boolean): boolean {
    const focused = this.#focusedId === null ? undefined : tree.findLayout(this.#focusedId);
    const modal = [...tree.paintList]
      .reverse()
      .find((e) => e.parent === null && e.node.portal?.modal);
    const scope = focused ? this.#scopeOf(focused) : (modal ?? tree.paintList[0]);
    if (!scope) return false;
    const stops = this.#tabStops(tree, scope);
    if (stops.length === 0) return false;
    let at = focused ? stops.findIndex((s) => s.id === focused.id) : -1;
    if (at === -1 && focused) {
      const composite = this.#compositeOf(focused);
      at = stops.findIndex((s) => composite && this.#compositeOf(s) === composite);
    }
    let next = at === -1 ? (back ? stops.length - 1 : 0) : at + (back ? -1 : 1);
    if (next < 0 || next >= stops.length) {
      const portal = scope.node.portal;
      if (
        scope.parent === null &&
        scope.layer === "overlay" &&
        !portal?.modal &&
        portal?.onDismiss
      ) {
        portal.onDismiss("tab");
        return true;
      }
      next = (next + stops.length) % stops.length;
    }
    this.#setFocus(tree, stops[next] as LaidOutUiNode, "keyboard");
    return true;
  }

  #cyclePanels(tree: UiTree, back: boolean): boolean {
    const panels = tree.paintList.filter((e) => e.layer === "base" && e.node.panel !== undefined);
    if (panels.length === 0) return false;
    const current = this.focusedPanel(tree);
    const at = panels.findIndex((p) => p.node.panel === current);
    const step = back ? -1 : 1;
    for (let i = 1; i <= panels.length; i++) {
      const start = at === -1 ? (back ? 0 : -1) : at;
      const panel = panels[(start + step * i + panels.length * 2) % panels.length] as LaidOutUiNode;
      const target =
        this.#panelTarget(tree, panel) ?? (isUiFocusable(panel.node) ? panel : undefined);
      if (target) {
        this.#setFocus(tree, target, "keyboard");
        return true;
      }
    }
    return false;
  }

  /** Arrow keys, Home, End and the page keys inside the composite around the focus. */
  #rove(tree: UiTree, focused: LaidOutUiNode, key: string): boolean {
    const own = focused.node.role && COMPOSITES[focused.node.role] ? focused : undefined;
    const composite = own ?? this.#compositeOf(focused);
    if (!composite) return false;
    const axis = COMPOSITES[composite.node.role as UiRole];
    const items = this.#items(tree, composite);
    if (items.length === 0) return false;
    const virtual = composite.node.virtual;
    const at = items.indexOf(focused);
    const forward =
      (key === "ArrowDown" && axis !== "horizontal") ||
      (key === "ArrowRight" && (axis === "horizontal" || axis === "both" || axis === "grid"));
    const backward =
      (key === "ArrowUp" && axis !== "horizontal") ||
      (key === "ArrowLeft" && (axis === "horizontal" || axis === "both" || axis === "grid"));
    const pageRows = Math.max(1, Math.floor(composite.height / Math.max(1, focused.height)) - 1);
    if (virtual) {
      // Rows by index, built or not.
      const pending = this.#pendingIndex;
      const index =
        pending?.list === composite.id ? pending.index : (tree.virtualIndexOf(focused.id) ?? 0);
      const columns = Math.max(1, items.filter((i) => i.y === focused.y).length);
      const step = axis === "grid" && (key === "ArrowDown" || key === "ArrowUp") ? columns : 1;
      const to =
        key === "Home"
          ? 0
          : key === "End"
            ? virtual.count - 1
            : key === "PageDown"
              ? index + pageRows
              : key === "PageUp"
                ? index - pageRows
                : forward
                  ? index + step
                  : backward
                    ? index - step
                    : undefined;
      if (to === undefined) return false;
      this.focusIndex(tree, composite.id, to);
      return true;
    }
    let next: Optional<number>;
    if (key === "Home") next = 0;
    else if (key === "End") next = items.length - 1;
    else if (key === "PageDown" && axis === "vertical")
      next = Math.min(items.length - 1, at + pageRows);
    else if (key === "PageUp" && axis === "vertical") next = Math.max(0, at - pageRows);
    else if (axis === "grid" && (key === "ArrowDown" || key === "ArrowUp")) {
      const down = key === "ArrowDown";
      const cx = focused.x + focused.width / 2;
      const rows = items.filter((i) => (down ? i.y > focused.y : i.y < focused.y));
      if (rows.length === 0) return true;
      const rowY = down ? Math.min(...rows.map((i) => i.y)) : Math.max(...rows.map((i) => i.y));
      const row = rows.filter((i) => i.y === rowY);
      const best = row.reduce((a, b) =>
        Math.abs(a.x + a.width / 2 - cx) <= Math.abs(b.x + b.width / 2 - cx) ? a : b,
      );
      next = items.indexOf(best);
    } else if (forward || backward) {
      const raw = (at === -1 ? (forward ? -1 : items.length) : at) + (forward ? 1 : -1);
      next = WRAPPING.has(composite.node.role)
        ? (raw + items.length) % items.length
        : Math.max(0, Math.min(items.length - 1, raw));
    }
    if (next === undefined) return false;
    const item = items[next] as LaidOutUiNode;
    this.#setFocus(tree, item, "keyboard");
    tree.scrollIntoView(item.id, "nearest");
    return true;
  }

  /** Type-ahead: letters typed within `delay.keyBurst` find the next item they start. */
  #typeAhead(tree: UiTree, focused: LaidOutUiNode, key: string): boolean {
    const composite = this.#compositeOf(focused);
    if (!composite || !TYPE_AHEAD.has(composite.node.role)) return false;
    const now = this.now();
    if (now - this.#typedAt > tree.motion.tokens.delay.keyBurst) this.#typed = "";
    this.#typedAt = now;
    this.#typed += key.toLowerCase();
    const items = this.#items(tree, composite);
    const repeat = [...this.#typed].every((c) => c === this.#typed[0]);
    const prefix = repeat ? (this.#typed[0] as string) : this.#typed;
    const at = items.indexOf(focused);
    // A new letter looks past the focus; a longer prefix may still match the focused item.
    const from = repeat ? at + 1 : at;
    for (let i = 0; i < items.length; i++) {
      const item = items[(from + i + items.length) % items.length] as LaidOutUiNode;
      if (this.#nameOf(tree, item).toLowerCase().startsWith(prefix)) {
        if (item !== focused) this.#setFocus(tree, item, "keyboard");
        tree.scrollIntoView(item.id, "nearest");
        return true;
      }
    }
    return true;
  }

  #nameOf(tree: UiTree, entry: LaidOutUiNode): string {
    const own = entry.node.name ?? plain(entry.node);
    if (own !== undefined) return own;
    const inside = tree.paintList.find((e) => e.id.startsWith(`${entry.id}/`) && plain(e.node));
    return inside ? (plain(inside.node) as string) : "";
  }

  // ---- Keys ----

  #handleKey(tree: UiTree, pressed: KeyEvent): boolean {
    let e = pressed;
    const alt = e.code === "AltLeft" || e.code === "AltRight";
    if (e.phase === "up") {
      this.#pressedKeys.delete(e.code);
      if (!alt || !this.#altAlone) return false;
      this.#altAlone = false;
      // Alt let go with nothing pressed since goes on as the Shortcut `Alt`.
      e = { ...e, phase: "down", key: "Alt", code: "", modifiers: 0, repeat: false };
    } else {
      if (!e.repeat) this.#altAlone = alt;
      this.#pressedKeys.add(e.code);
    }
    this.#hideTooltip("dismiss");
    const chord = formatChord(e.key, e.code, e.modifiers);

    if (e.key === "Escape" && this.cancelGesture(tree)) return true;
    const overlays = this.#overlays(tree);
    if (e.key === "Escape" && overlays.length > 0 && !this.#imeComposing) {
      overlays[overlays.length - 1]?.node.portal?.onDismiss?.("escape");
      return true;
    }
    if (this.#imeComposing) return false;

    const focused = this.#focusedId === null ? undefined : tree.findLayout(this.#focusedId);
    if (focused?.node.textInput && this.#editKey(tree, focused, e)) return true;

    let stopped = false;
    const event = (nodeId: string): UiKeyEvent => ({
      nodeId,
      key: e.key,
      code: e.code,
      modifiers: e.modifiers,
      repeat: e.repeat,
      chord,
      stop: () => {
        stopped = true;
      },
    });
    for (const entry of chain(focused)) {
      entry.node.onKeyDown?.(event(entry.id));
      if (stopped) return true;
    }

    if (this.#navigate(tree, focused, e, chord)) return true;
    // An open overlay keeps the keys from the Panels and global Shortcuts.
    if (overlays.length > 0) return true;
    const at = focused?.id ?? "";
    const panel = focused ? this.#panelOf(tree, focused) : null;
    if (panel !== null && this.keyRouting.panel?.(chord, panel, event(at))) return true;
    if (this.keyRouting.global?.(chord, event(at))) return true;
    const shortcut =
      this.#shortcuts.get(chord) ?? this.#shortcuts.get(legacyCombo(e.key, e.modifiers));
    if (shortcut) {
      shortcut();
      return true;
    }
    return false;
  }

  #navigate(tree: UiTree, focused: Optional<LaidOutUiNode>, e: KeyEvent, chord: string): boolean {
    if (chord === "Tab" || chord === "Shift+Tab") return this.#tab(tree, chord !== "Tab");
    if (chord === "F6" || chord === "Shift+F6") return this.#cyclePanels(tree, chord !== "F6");
    if (!focused) return false;
    if (chord === "Shift+F10" || chord === "ContextMenu") {
      // The context menu of the nearest node that has one, below the focused node.
      let at: Nullable<LaidOutUiNode> = focused;
      while (at && !at.node.onRightClick) at = at.parent;
      at?.node.onRightClick?.({
        nodeId: at.id,
        targetId: focused.id,
        pressedId: null,
        x: focused.x,
        y: focused.y + focused.height,
        button: 2,
        modifiers: e.modifiers,
        clickCount: 1,
        keyboard: true,
        stop: () => {},
        capture: () => {},
      });
      return at !== null;
    }
    const plainKey = (e.modifiers & (CTRL | ALT | META)) === 0;
    if (
      plainKey &&
      (e.key.startsWith("Arrow") || ["Home", "End", "PageUp", "PageDown"].includes(e.key)) &&
      this.#rove(tree, focused, e.key)
    ) {
      return true;
    }
    // Only a bare Enter or Space clicks, so Shift+Space stays free for a Shortcut.
    if (
      e.modifiers === 0 &&
      (e.key === "Enter" || e.key === " ") &&
      ACTIVATES.has(focused.node.role)
    ) {
      focused.node.onClick?.({
        nodeId: focused.id,
        targetId: focused.id,
        pressedId: null,
        x: focused.x + focused.width / 2,
        y: focused.y + focused.height / 2,
        button: 0,
        modifiers: e.modifiers,
        clickCount: 1,
        stop: () => {},
        capture: () => {},
      });
      return true;
    }
    if (plainKey && e.key.length === 1 && e.key !== " ")
      return this.#typeAhead(tree, focused, e.key);
    return false;
  }

  // ---- Text editing ----

  /** The focused field's text and selection. */
  #edit(tree: UiTree, entry: LaidOutUiNode): UiTextEdit {
    const text = this.#textOf(tree, entry.id, entry.node);
    const clamp = (i: number) => Math.min(Math.max(0, i), text.length);
    return { text, anchor: clamp(this.#anchor), focus: clamp(this.#caret) };
  }

  #undoOf(tree: UiTree, id: string): TextUndoStack {
    let stack = tree.state.get<TextUndoStack>(id, "undo");
    if (!stack) {
      stack = new TextUndoStack();
      tree.state.set(id, "undo", stack);
    }
    return stack;
  }

  /** Makes `next` the field's text and selection, noting an undo step unless `kind` is none. */
  #apply(
    tree: UiTree,
    entry: LaidOutUiNode,
    next: UiTextEdit,
    kind: Optional<"type" | "delete" | "other">,
  ): void {
    const before = this.#edit(tree, entry);
    this.#caretAt = this.now();
    this.#caretOn = true;
    if (kind && next.text !== before.text)
      this.#undoOf(tree, entry.id).record(before, kind, this.now());
    this.#anchor = next.anchor;
    this.#caret = next.focus;
    if (next.text !== before.text) {
      tree.state.set<UiTextDraft>(entry.id, "text", {
        seen: entry.node.textInput?.value ?? "",
        text: next.text,
      });
      entry.node.textInput?.onChange?.(next.text);
    }
    this.#reveal(tree, entry);
    this.syncIme(tree);
  }

  #indexAt(tree: UiTree, entry: LaidOutUiNode, x: number, y: number): number {
    const text = this.#textOf(tree, entry.id, entry.node);
    const field =
      tree.textEngine &&
      textFieldLayout(tree.textEngine, entry, text, tree.locale, textScroll(tree, entry.id));
    return field ? field.layout.hitTest(x - field.x, y - field.y) : text.length;
  }

  /** Scrolls a single-line field sideways just enough that its caret shows. */
  #reveal(tree: UiTree, entry: LaidOutUiNode): void {
    const input = entry.node.textInput;
    if (!input || input.multiline || !tree.textEngine) return;
    const text = this.#textOf(tree, entry.id, entry.node);
    const field = textFieldLayout(tree.textEngine, entry, text, tree.locale);
    if (!field) return;
    const x = field.layout.caretRect(this.#caret).x;
    const room = Math.max(0, entry.contentWidth - CARET_ROOM);
    let scroll = textScroll(tree, entry.id);
    if (x - scroll > room) scroll = x - room;
    if (x < scroll) scroll = x;
    scroll = Math.min(scroll, Math.max(0, field.layout.width - room));
    if (scroll > 0) tree.state.set(entry.id, "scrollX", scroll);
    else tree.state.delete(entry.id, "scrollX");
  }

  #placeCaret(tree: UiTree, entry: LaidOutUiNode, e: PointerEvent, clickCount: number): void {
    const edit = this.#edit(tree, entry);
    const at = this.#indexAt(tree, entry, e.x, e.y);
    if (clickCount >= 3)
      this.#apply(tree, entry, { ...edit, anchor: 0, focus: edit.text.length }, undefined);
    else if (clickCount === 2) {
      const [start, end] = wordAt(edit.text, at);
      this.#apply(tree, entry, { ...edit, anchor: start, focus: end }, undefined);
    } else {
      const anchor = e.modifiers & SHIFT ? edit.anchor : at;
      this.#apply(tree, entry, { ...edit, anchor, focus: at }, undefined);
    }
  }

  /** The caret one line up or down in a multi-line field, or at the ends past the first or last line. */
  #lineMove(tree: UiTree, entry: LaidOutUiNode, edit: UiTextEdit, down: boolean): number {
    const field =
      tree.textEngine && textFieldLayout(tree.textEngine, entry, edit.text, tree.locale);
    if (!field) return down ? edit.text.length : 0;
    const r = field.layout.caretRect(edit.focus);
    const line = field.layout.lines.findIndex((l) => edit.focus >= l.start && edit.focus <= l.end);
    if (down ? line >= field.layout.lineCount - 1 : line <= 0) return down ? edit.text.length : 0;
    return field.layout.hitTest(r.x, down ? r.y + r.height + 1 : r.y - 1);
  }

  #lineEdge(tree: UiTree, entry: LaidOutUiNode, edit: UiTextEdit, end: boolean): number {
    const field =
      tree.textEngine && textFieldLayout(tree.textEngine, entry, edit.text, tree.locale);
    const line = field?.layout.lines.find((l) => edit.focus >= l.start && edit.focus <= l.end);
    if (!line) return end ? edit.text.length : 0;
    if (!end) return line.start;
    return edit.text[line.end - 1] === "\n" ? line.end - 1 : line.end;
  }

  /** Editing keys of the focused text field; printable keys are taken here and typed by `text`. */
  #editKey(tree: UiTree, entry: LaidOutUiNode, e: KeyEvent): boolean {
    const input = entry.node.textInput;
    if (!input) return false;
    const ctrl = (e.modifiers & CTRL) !== 0;
    const shift = (e.modifiers & SHIFT) !== 0;
    const byWord = ctrl || (e.modifiers & ALT) !== 0;
    const edit = this.#edit(tree, entry);
    const [start, end] = selectionOf(edit);
    const move = (to: number) =>
      this.#apply(tree, entry, { ...edit, anchor: shift ? edit.anchor : to, focus: to }, undefined);
    const multiline = input.multiline === true;
    switch (e.key) {
      case "ArrowLeft":
        if (start !== end && !shift) move(start);
        else move(byWord ? prevWord(edit.text, edit.focus) : prevGrapheme(edit.text, edit.focus));
        return true;
      case "ArrowRight":
        if (start !== end && !shift) move(end);
        else move(byWord ? nextWord(edit.text, edit.focus) : nextGrapheme(edit.text, edit.focus));
        return true;
      case "ArrowUp":
      case "ArrowDown":
        if (!multiline) return false;
        move(this.#lineMove(tree, entry, edit, e.key === "ArrowDown"));
        return true;
      case "Home":
      case "End": {
        // Ctrl+Home / Ctrl+End of one line go on to the list it filters, as Up and Down do.
        if (ctrl && !multiline) return false;
        const end = e.key === "End";
        move(
          multiline && !ctrl ? this.#lineEdge(tree, entry, edit, end) : end ? edit.text.length : 0,
        );
        return true;
      }
      case "Backspace":
        this.#apply(tree, entry, deleteBackward(edit, ctrl), "delete");
        return true;
      case "Delete":
        this.#apply(tree, entry, deleteForward(edit, ctrl), "delete");
        return true;
      case "Enter":
        if (multiline && !ctrl) this.#apply(tree, entry, replaceSelection(edit, "\n"), "other");
        else input.onSubmit?.(edit.text);
        return true;
      case "Escape":
        if (input.onEscape) {
          input.onEscape();
          return true;
        }
        if (edit.text !== this.#editStart) {
          this.#apply(tree, entry, { text: this.#editStart, anchor: 0, focus: 0 }, "other");
        }
        this.#setFocus(tree, null, this.#modality);
        return true;
    }
    if (ctrl && !(e.modifiers & (ALT | META))) {
      const letter = e.key.toLowerCase();
      if (letter === "a") {
        this.#apply(tree, entry, { ...edit, anchor: 0, focus: edit.text.length }, undefined);
        return true;
      }
      if (letter === "c" || letter === "x") {
        const picked = edit.text.slice(start, end);
        if (picked.length > 0) {
          this.#clipboard = picked;
          void this.#host?.writeClipboard?.(picked);
          if (letter === "x") this.#apply(tree, entry, replaceSelection(edit, ""), "delete");
        }
        return true;
      }
      if (letter === "v") {
        const read = this.#host?.readClipboard;
        if (!read) this.#insertText(tree, this.#clipboard, "other");
        else {
          const id = entry.id;
          void read
            .call(this.#host)
            .then((text) => {
              if (this.#focusedId === id)
                this.#insertText(tree, text.replace(/\r\n?/g, "\n"), "other");
            })
            .catch(() => {});
        }
        return true;
      }
      if (letter === "z" || letter === "y") {
        const stack = this.#undoOf(tree, entry.id);
        const step = letter === "y" || shift ? stack.redo(edit) : stack.undo(edit);
        if (step) this.#apply(tree, entry, step, undefined);
        return true;
      }
    }
    // A printable key types through the text event; no Shortcut sees it.
    return e.key.length === 1 && (e.modifiers & (CTRL | ALT | META)) === 0;
  }

  #insertText(tree: UiTree, inserted: string, kind: "type" | "other" = "type"): boolean {
    const id = this.#focusedId;
    if (id === null || inserted.length === 0) return false;
    const entry = tree.findLayout(id);
    if (!entry?.node.textInput) return false;
    const text = entry.node.textInput.multiline ? inserted : inserted.replace(/[\r\n]+/g, " ");
    this.#apply(tree, entry, replaceSelection(this.#edit(tree, entry), text), kind);
    return true;
  }

  #handleText(tree: UiTree, text: string): boolean {
    if (this.#imeComposing) return false;
    return this.#insertText(tree, text);
  }

  #handleIme(tree: UiTree, event: Extract<HostInputEvent, { readonly kind: "ime" }>): boolean {
    if (this.#focusedId === null) return false;
    const node = tree.findNode(this.#focusedId);
    if (!node?.textInput) return false;
    switch (event.phase) {
      case "start":
      case "update":
        this.#imeComposing = true;
        this.#imePreedit = event.text;
        this.#imeCursor = event.cursor ?? event.text.length;
        return true;
      case "commit":
        this.#imeComposing = false;
        this.#imePreedit = "";
        this.#imeCursor = 0;
        return this.#insertText(tree, event.text);
      case "cancel":
        this.#imeComposing = false;
        this.#imePreedit = "";
        this.#imeCursor = 0;
        return true;
    }
  }
}
