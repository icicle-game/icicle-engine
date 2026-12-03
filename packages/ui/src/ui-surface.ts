import {
  type HostInput,
  type HostInputEvent,
  InputModifier,
  type JsonValue,
  type Nullable,
  type Optional,
} from "@icicle-engine/core";
import {
  fieldText,
  UiTextSession,
  type UiTextSessionHost,
  type UiTextSessionState,
} from "./text-session.ts";
import {
  catchesPointer,
  inRoundedBox,
  isUiFocusable,
  isUiInteractive,
  type LaidOutUiNode,
  pointInRect,
  showsTooltip,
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

export interface UiInputState extends UiTextSessionState {
  /** The pressable node under the pointer: the nearest interactive one on the hover path. */
  readonly hoveredId: Nullable<string>;
  /** The hover path: the node under the pointer and all its ancestors. */
  readonly hovered: ReadonlySet<string>;
  /** The node with a tooltip under the pointer, at once. */
  readonly tooltipId: Nullable<string>;
  /** The node whose tooltip shows, once its delay has passed. */
  readonly shownTooltipId: Nullable<string>;
  /** Where the pointer last was; `NaN` once it was cancelled. */
  readonly pointerX: number;
  readonly pointerY: number;
  /** The pressed node. */
  readonly activeId: Nullable<string>;
  readonly capturedId: Nullable<string>;
  readonly focusedId: Nullable<string>;
  /** Whether the focus ring shows: the focus moved by keyboard, or a text field has it. */
  readonly focusVisible: boolean;
  readonly modality: UiInputModality;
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

type PointerEvent = Extract<HostInputEvent, { readonly kind: "pointer" }>;
type KeyEvent = Extract<HostInputEvent, { readonly kind: "key" }>;

const { Shift: SHIFT, Control: CTRL, Alt: ALT, Meta: META } = InputModifier;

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

/** What the text state is without a focused text field. */
const NO_TEXT: UiTextSessionState = {
  caret: 0,
  caretVisible: false,
  selection: [0, 0],
  imeComposing: false,
  imePreedit: "",
  imeCursor: 0,
};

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

export interface UiSurfaceOptions {
  /** The Window whose cursor, IME and pointer lock the Surface asks the Host for; `"main"` by default. */
  readonly windowId?: Optional<string>;
  /** Milliseconds, which input timers run on. */
  readonly now?: Optional<() => number>;
  readonly separateOutput?: Optional<GPUTexture>;
  readonly publishOverlay?: Optional<boolean>;
}

/** How often any Surface was given a focus. */
let focusMoves = 0;

/**
 * A tree with the input state that is about it: hover path, presses and clicks, pointer capture,
 * drag and drop, focus scopes and keyboard navigation, keyboard routing, hover intent and
 * tooltips, text editing with IME, and overlay dismissal. Host events go through `dispatch`, in
 * the tree's logical pixels; `update` runs the timers each frame.
 */
export class UiSurface {
  readonly tree: UiTree;
  readonly windowId: string;
  /**
   * Optional separate offscreen UI texture (`rgba8unorm`, `COPY_DST | TEXTURE_BINDING`) that
   * receives a clean copy of the rendered UI without the underlying 3D scene.
   */
  readonly separateOutput: Optional<GPUTexture>;
  /** Publishes `icicle.uiOverlay` in the RenderGraph when true. */
  readonly publishOverlay: boolean;
  readonly #now: () => number;
  /** The Panel and global stages of key dispatch. */
  keyRouting: UiKeyRouting = {};
  /** What a drag shows when its source has no preview. */
  dragPreview: (payload: UiDragPayload) => UiNode = defaultDragPreview;

  #host: Optional<HostInput>;
  #hovered = new Set<string>();
  #hoveredId: Nullable<string> = null;
  #pointerX = 0;
  #pointerY = 0;
  #lastMoveAt = 0;
  #press: Nullable<Press> = null;
  #activeId: Nullable<string> = null;
  #capturedId: Nullable<string> = null;
  /** The captured node as last built, which hears the gesture end once it left the tree. */
  #captured: Optional<UiNode>;
  #locked = false;
  #lastX = 0;
  #lastY = 0;
  #lastClick: Nullable<{ x: number; y: number; at: number; button: number; count: number }> = null;
  #drag: Nullable<Drag> = null;
  #scrollbarDrag: Optional<(x: number, y: number) => void>;
  #focusedId: Nullable<string> = null;
  #focusedAt = 0;
  /** The focus's text session, while a text field has it. */
  #text: Nullable<UiTextSession> = null;
  #modality: UiInputModality = "pointer";
  #clipboard = "";
  #lastCursor = "";
  readonly #pressedKeys = new Set<string>();
  /** Whether Alt is down with nothing pressed since, so letting it go is the Shortcut `Alt`. */
  #altAlone = false;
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
  #signature = "";
  #revision = 0;

  readonly #textHost: UiTextSessionHost = {
    now: () => this.#now(),
    copy: (text) => this.copy(text),
    paste: (insert) => {
      if (this.#host?.readClipboard)
        void this.paste()
          .then(insert)
          .catch(() => {});
      else insert(this.#clipboard);
    },
    setIme: (state) => this.#host?.setImeState?.(this.windowId, state),
  };

  constructor(tree: UiTree, options: UiSurfaceOptions = {}) {
    this.tree = tree;
    this.windowId = options.windowId ?? "main";
    this.separateOutput = options.separateOutput;
    this.publishOverlay = options.publishOverlay ?? false;
    // Without a clock no time passes: timers wait, and presses in one spot count as repeats.
    this.#now = options.now ?? (() => 0);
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
      ...(this.#text?.state ?? NO_TEXT),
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
      ...Object.values(this.#text?.state ?? NO_TEXT),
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

  /** @internal Orders the focused Surfaces by when each was last given its focus; 0 without one. */
  get focusedAt(): number {
    return this.#focusedId === null ? 0 : this.#focusedAt;
  }

  get #focusVisible(): boolean {
    return this.#focusedId !== null && (this.#modality === "keyboard" || this.#text !== null);
  }

  /**
   * Submits the focused one-line text box as Enter does, with what was typed; nothing for one in
   * a Portal, such as a Palette's or a dialog's, whose Enter is its own.
   */
  submitText(): void {
    const entry = this.#text ? this.tree.findLayout(this.#text.id) : undefined;
    if (!chain(entry).some((e) => e.node.portal)) this.#text?.submit();
  }

  /** Returns the visual text for a text box, including inline IME preedit when composing. */
  displayTextFor(entry: LaidOutUiNode): string {
    return this.#text?.id === entry.id ? this.#text.shown : fieldText(this.tree, entry);
  }

  /** Handles one Host event; returns whether the UI used it. */
  dispatch(event: HostInputEvent, hostInput?: HostInput): boolean {
    // What the events before it changed is built, for handlers that read what a build works out.
    this.tree.build();
    this.#bind(hostInput);
    this.#followCapture();
    switch (event.kind) {
      case "pointer":
        return this.#handlePointer(event);
      case "wheel":
        this.#hideTooltip("dismiss");
        return this.tree.wheel(this.pick(event.x, event.y), event);
      case "key":
        return this.#handleKey(event);
      case "text":
        return this.#text?.type(event.text) ?? false;
      case "ime":
        return this.#text?.ime(event) ?? false;
      case "drop":
        return this.#dropFiles(event.x, event.y, event.paths);
      case "focus":
        if (!event.focused) this.#blurWindow();
        return false;
      case "gamepad":
      case "touch":
        return false;
    }
  }

  /**
   * Runs the frame's timers on the tree as last laid out: hover intents, the safe triangle's
   * grace, tooltips, focus going back to a closed Portal's opener and `autoFocus`. Returns whether
   * a timer is still waiting, so the caller keeps drawing frames.
   */
  update(hostInput?: HostInput): boolean {
    this.#bind(hostInput);
    this.#followCapture();
    const now = this.#now();
    const list = this.tree.paintList;
    if (list !== this.#lastList) {
      this.#lastList = list;
      this.#afterLayout();
    }
    const { delay } = this.tree.motion.tokens;
    let waiting = false;
    if (this.#safe) {
      if (now - this.#lastMoveAt >= delay.submenuGrace) this.#releaseSafe(now);
      else waiting = true;
    }
    for (const [id, intent] of this.#intents) {
      if (intent.fired) continue;
      const hi = this.tree.findNode(id)?.hoverIntent;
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
      this.tree.showTooltip(this.#tooltipShown, this.#tooltipWarm);
    }
    if (this.#text?.blink(now, delay)) waiting = true;
    const dt = Math.min(0.1, Math.max(0, (now - this.#updatedAt) / 1000));
    this.#updatedAt = now;
    if (this.#drag && this.#autoScroll(dt)) waiting = true;
    return waiting;
  }

  /**
   * Scrolls the nearest scroll container under a drag whose edge the pointer is within
   * `drag.autoScrollEdge` of, at `20 + 980 (1 - d / edge)^2` px/s; whether it is scrolling.
   */
  #autoScroll(dt: number): boolean {
    const edge = this.tree.motion.tokens.drag.autoScrollEdge;
    const speed = (d: number) =>
      d < edge ? (20 + 980 * (1 - Math.max(0, d) / edge) ** 2) * dt : 0;
    const x = this.#pointerX;
    const y = this.#pointerY;
    for (const id of this.#hovered) {
      const box = this.tree.findLayout(id);
      if (box?.node.style?.overflow !== "scroll") continue;
      const dy = speed(y - box.y) > 0 ? -speed(y - box.y) : speed(box.y + box.height - y);
      const dx = speed(x - box.x) > 0 ? -speed(x - box.x) : speed(box.x + box.width - x);
      if (dx === 0 && dy === 0) continue;
      const before = this.tree.scrollPosition(id);
      this.tree.scrollBy(id, dx, dy);
      const after = this.tree.scrollPosition(id);
      if (after[0] !== before[0] || after[1] !== before[1]) return true;
    }
    return false;
  }

  /** Takes a Host's input; a new Host hears the cursor and IME asked for before it came. */
  #bind(hostInput: Optional<HostInput>): void {
    if (!hostInput || hostInput === this.#host) return;
    this.#host = hostInput;
    if (this.#lastCursor !== "") hostInput.setCursor?.(this.windowId, this.#lastCursor);
    this.#text?.placeIme();
  }

  /** Puts `text` on the clipboard a text field pastes from: the Host's, when it has one. */
  copy(text: string): void {
    this.#clipboard = text;
    void this.#host?.writeClipboard?.(text).catch(() => {});
  }

  /** The clipboard's text: the Host's, when it has one and lets it be read, else what `copy` put on it last. */
  async paste(): Promise<string> {
    try {
      return (await this.#host?.readClipboard?.()) ?? this.#clipboard;
    } catch {
      return this.#clipboard;
    }
  }

  /** Moves the focus to `id`, or clears it; a move a Shortcut makes counts as from the keyboard. */
  focus(id: Nullable<string>, modality: UiInputModality = "keyboard"): void {
    this.#setFocus(id === null ? null : (this.tree.findLayout(id) ?? null), modality);
  }

  /** The Panel the focus is in; while an overlay has it, the Panel of the node that opened it. */
  focusedPanel(): Nullable<string> {
    const entry = this.#focusedId === null ? undefined : this.tree.findLayout(this.#focusedId);
    return entry ? this.#panelOf(entry) : null;
  }

  /** Focuses row `index` of the virtual list `list`, scrolling it in and building it first if need be. */
  focusIndex(list: string, index: number): void {
    const count = this.tree.findNode(list)?.virtual?.count ?? 0;
    const at = Math.max(0, Math.min(count - 1, index));
    const built = this.#items(this.tree.findLayout(list) as LaidOutUiNode).find(
      (e) => this.tree.virtualIndexOf(e.id) === at,
    );
    this.tree.scrollToIndex(list, at);
    if (built) {
      this.#setFocus(built, "keyboard");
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

  /**
   * The node the pointer at `(x, y)` is over: the top-most one in reverse paint order that
   * catches the pointer, with the point in its rounded box grown by `hitSlop` and inside every
   * clipping ancestor's rounded box, skipping layers below an open modal Portal,
   * `pointerEvents: "none"` subtrees and Portals fading out. Nodes moving under a layout
   * transition hit where the layout put them, where the motion ends.
   */
  pick(x: number, y: number): Optional<LaidOutUiNode> {
    return this.#pick(x, y, catchesPointer);
  }

  #pick(x: number, y: number, catches: (node: UiNode) => boolean): Optional<LaidOutUiNode> {
    const { paintList, modalFloor } = this.tree;
    for (let i = paintList.length - 1; i >= modalFloor; i--) {
      const entry = paintList[i] as LaidOutUiNode;
      if (catches(entry.node) && this.#reaches(entry, x, y)) return entry;
    }
    return undefined;
  }

  #reaches(entry: LaidOutUiNode, x: number, y: number): boolean {
    if (entry.clipRect !== null && !pointInRect(x, y, entry.clipRect)) return false;
    if (!inRoundedBox(entry, x, y, entry.node.hitSlop ?? 0)) return false;
    for (let at: Nullable<LaidOutUiNode> = entry; at !== null; at = at.parent) {
      if (at.node.pointerEvents === "none" || this.tree.motion.leaving(at.id)) return false;
      const overflow = at.node.style?.overflow;
      if (at !== entry && overflow !== undefined && overflow !== "visible") {
        if (!inRoundedBox(at, x, y, 0)) return false;
      }
    }
    return true;
  }

  /** Moves the hover path to what is under `(x, y)`, with enter and leave callbacks and intents. */
  #hover(x: number, y: number): LaidOutUiNode[] {
    const path = chain(this.pick(x, y));
    this.#setHover(path);
    return path;
  }

  #setHover(path: readonly LaidOutUiNode[]): void {
    const next = new Set(path.map((e) => e.id));
    const now = this.#now();
    for (const id of this.#hovered) {
      if (next.has(id)) continue;
      const node = this.tree.findNode(id);
      node?.onPointerLeave?.();
      this.#intents.delete(id);
      const submenu = node?.hoverIntent?.safeTriangle;
      const rect = submenu ? this.tree.findLayout(submenu) : undefined;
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
    this.#hoveredId = this.#pressable(path)?.id ?? path[0]?.id ?? null;
  }

  /** The submenu safe triangle: while the pointer heads for the submenu, crossed nodes wait. */
  #checkSafe(x: number, y: number): void {
    const safe = this.#safe;
    if (!safe) return;
    const rect = this.tree.findLayout(safe.submenu);
    if (!rect || !inSafeTriangle([x, y], safe.apex, rect)) this.#releaseSafe(this.#now());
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
    if (this.#tooltipShown !== null) this.#tooltipClosedAt = this.#now();
    this.#tooltipShown = null;
    if (how === "close" || this.#tooltipCandidate === null) return;
    if (how === "suppress") this.#tooltipSuppressed = this.#tooltipCandidate;
    this.#tooltipCandidate = null;
  }

  /**
   * The node whose tooltip the hover path shows: the nearest with one, or else the node under the
   * pointer when its box cuts its text short.
   */
  #tooltipOn(path: readonly LaidOutUiNode[]): Nullable<string> {
    const own = path.find((e) => e.node.tooltip !== undefined);
    if (own) return showsTooltip(own.node) ? own.id : null;
    const [target] = path;
    return target && this.tree.cutText(target) ? target.id : null;
  }

  #setTooltipCandidate(hit: Nullable<string>): void {
    if (hit !== this.#tooltipSuppressed) this.#tooltipSuppressed = null;
    const id = hit === this.#tooltipSuppressed ? null : hit;
    if (id === this.#tooltipCandidate) return;
    this.#hideTooltip("close");
    this.#tooltipCandidate = id;
    this.#tooltipSince = this.#now();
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
    this.#captured = this.tree.findNode(id);
    if (pointerLock && !this.#locked) {
      this.#locked = true;
      this.#host?.setPointerLock?.(this.windowId, true);
    }
  }

  /** Whether a press, drag or capture holds the pointer, wherever it goes. */
  get holdsPointer(): boolean {
    return this.#capturedId !== null || this.#drag !== null || this.#scrollbarDrag !== undefined;
  }

  /**
   * Cancels the drag or the captured gesture under way, as Esc does: a captured node's
   * `onPointerCancel` puts things back. Answers whether there was one.
   */
  cancelGesture(): boolean {
    if (this.#drag) this.#endDrag();
    else if (this.#capturedId !== null) {
      const captured = this.#captured;
      this.#release();
      captured?.onPointerCancel?.();
    } else return false;
    return true;
  }

  /** Follows the captured node through rebuilds; when it left the tree its gesture is cancelled. */
  #followCapture(): void {
    if (this.#capturedId === null) return;
    const node = this.tree.findNode(this.#capturedId);
    if (node) this.#captured = node;
    else this.cancelGesture();
  }

  #release(): void {
    this.#capturedId = null;
    this.#captured = undefined;
    this.#activeId = null;
    this.#press = null;
    if (this.#locked) {
      this.#locked = false;
      this.#host?.setPointerLock?.(this.windowId, false);
    }
  }

  #handlePointer(e: PointerEvent): boolean {
    // Alt held through a press, such as for an orbit, is no Shortcut of its own.
    if (e.phase === "down") this.#altAlone = false;
    if (e.x !== this.#pointerX || e.y !== this.#pointerY) this.#lastMoveAt = this.#now();
    this.#lastX = this.#pointerX;
    this.#lastY = this.#pointerY;
    this.#pointerX = e.x;
    this.#pointerY = e.y;

    if (e.phase === "cancel") return this.#cancelPointer();
    const scrollbar = this.#scrollbarDrag;
    if (scrollbar) {
      if (e.phase === "move" && e.buttons !== 0) scrollbar(e.x, e.y);
      else this.#scrollbarDrag = undefined;
      return true;
    }
    if (this.#drag) return this.#dragPointer(e);
    if (this.#capturedId !== null) {
      const held = this.#press ? (BUTTON_BITS[this.#press.button] ?? 0) : 0;
      // A press of the held button again, or one without it, means its release never came.
      const again =
        e.phase === "down" && (e.button === this.#press?.button || (e.buttons & held) === 0);
      if ((e.phase === "move" && e.buttons === 0) || again) {
        // Released outside the window, such as after a window manager drag took over.
        this.#letGo();
      } else return this.#capturedPointer(e);
    }

    if (e.phase === "down") return this.#down(e);
    this.#checkSafe(e.x, e.y);
    const path = this.#hover(e.x, e.y);
    this.#setCursor(this.#cursorFor(path));
    if (e.phase === "move") {
      this.#setTooltipCandidate(e.buttons === 0 ? this.#tooltipOn(path) : null);
      this.#bubble(path, (n) => n.onPointerMove, e, 0);
    }
    return path.length > 0;
  }

  /**
   * The pointer is gone, such as off a world panel: a gesture ends as its release would, without a
   * click or a drop, and the pointer leaves the hover path.
   */
  #cancelPointer(): boolean {
    const used = this.holdsPointer || this.#hovered.size > 0;
    this.#scrollbarDrag = undefined;
    if (this.#drag) this.#endDrag();
    this.#endCapture();
    this.#setHover([]);
    this.#safe = null;
    this.#intents.clear();
    this.#setTooltipCandidate(null);
    this.#setCursor("default");
    this.#pointerX = this.#pointerY = Number.NaN;
    return used;
  }

  #down(e: PointerEvent): boolean {
    this.#modality = "pointer";
    let path = this.#hover(e.x, e.y);
    this.#setTooltipCandidate(this.#tooltipOn(path));
    this.#hideTooltip("suppress");
    if (e.button === 0) {
      this.#scrollbarDrag = this.tree.pressScrollbar(e.x, e.y);
      if (this.#scrollbarDrag) return true;
    }
    const overlays = this.#overlays();
    const target = path[0];
    if (overlays.length > 0 && !(target && rootOf(target).layer !== "base")) {
      for (const o of [...overlays].reverse()) o.node.portal?.onDismiss?.("outside");
      // The press that closed them does not reach what is below, except a right press.
      if (e.button !== 2) return true;
    }
    let pressed = this.#pressable(path);
    if (e.button !== 0 && pressed?.node.primaryButtonOnly) {
      pressed = this.#pick(e.x, e.y, (n) => !n.primaryButtonOnly && isUiInteractive(n));
      path = chain(pressed);
    }
    const now = this.#now();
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
      this.#setFocus(focusable, "pointer");
      if (!selectAll) this.#text?.press(e.x, e.y, (e.modifiers & SHIFT) !== 0, clickCount);
    } else {
      const panel = path.find((n) => n.node.panel !== undefined);
      this.#setFocus(panel ? (this.#panelTarget(panel) ?? null) : null, "pointer");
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
      this.#capture(pressed.id, false);
    } else this.#press = null;
    this.#bubble(path, (n) => n.onPointerDown, e, clickCount);
    return path.length > 0;
  }

  #capturedPointer(e: PointerEvent): boolean {
    const press = this.#press;
    const capId = this.#capturedId as string;
    const captured = this.tree.findLayout(capId);
    if (e.phase === "move") {
      this.#setTooltipCandidate(null);
      // A Host that refused the lock sends no dx; the pointer position still moves.
      const dx = this.#locked && e.dx !== undefined ? e.dx : e.x - this.#lastX;
      const dy = this.#locked && e.dy !== undefined ? e.dy : e.y - this.#lastY;
      if (press && !press.moved) {
        const threshold = this.tree.motion.tokens.drag.threshold;
        if (Math.hypot(e.x - press.startX, e.y - press.startY) > threshold) {
          press.moved = true;
          this.#hideTooltip("suppress");
          if (press.dragSource && press.button === 0 && !this.#locked) {
            return this.#startDrag(press.dragSource, e);
          }
        }
      }
      if (captured) {
        this.#setCursor(this.#cursorFor(chain(captured)));
        if (press?.id === capId && this.#text?.id === capId) {
          this.#text.press(e.x, e.y, true, 1);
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
    const path = this.#hover(e.x, e.y);
    this.#setCursor(this.#cursorFor(path));
    if (press && !press.moved && path.some((n) => n.id === press.id)) {
      const node = this.tree.findNode(press.id);
      const entry = this.tree.findLayout(press.id) as LaidOutUiNode;
      const ev = this.#pointerEvent(entry, press.targetId, e, press.clickCount, () => {});
      if (e.button === 2) {
        // A right click opens the context menu of the nearest node that has one.
        let at: Nullable<LaidOutUiNode> = entry;
        while (at && !at.node.onRightClick) at = at.parent;
        at?.node.onRightClick?.(ev);
      } else if (e.button < 2) node?.onClick?.(ev);
    }
    return true;
  }

  // ---- Drag and drop ----

  /** Builds the shown drag preview again, such as once the Theme changed during the drag. */
  refreshDragPreview(): void {
    const drag = this.#drag;
    if (drag && !drag.hidePreview)
      this.tree.setDragPreview(drag.preview(), [this.#pointerX, this.#pointerY]);
  }

  /**
   * Asks the drop targets under a resting drag again, such as once one learned what is under the
   * pointer after it stopped.
   */
  retarget(): void {
    if (this.#drag) this.#dragOver(this.#pointerX, this.#pointerY);
  }

  #startDrag(sourceId: string, e: PointerEvent): boolean {
    const source = this.tree.findNode(sourceId);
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
    this.#dragOver(e.x, e.y);
    return true;
  }

  /** Finds the nearest accepting node under `(x, y)` and updates the target and preview. */
  #dragOver(x: number, y: number): void {
    const drag = this.#drag as Drag;
    const path = this.#hover(x, y);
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
    if (changed) this.tree.invalidate();
    this.tree.setDragPreview(hidePreview ? null : drag.preview(), [x, y]);
    this.#setCursor(target === null ? "not-allowed" : "default");
  }

  #dragPointer(e: PointerEvent): boolean {
    const drag = this.#drag as Drag;
    if (e.phase === "move" && e.buttons !== 0) {
      this.#dragOver(e.x, e.y);
      return true;
    }
    if (e.phase === "up" || (e.phase === "move" && e.buttons === 0)) {
      const node = drag.targetId === null ? undefined : this.tree.findNode(drag.targetId);
      this.#endDrag();
      if (node?.drop && drag.effect) node.drop.onDrop(drag.payload, [e.x, e.y], drag.effect);
    }
    return true;
  }

  #endDrag(): void {
    this.#drag = null;
    this.tree.setDragPreview(null);
    this.tree.invalidate();
    const path = this.#hover(this.#pointerX, this.#pointerY);
    this.#setCursor(this.#cursorFor(path));
  }

  #dropFiles(x: number, y: number, paths: readonly string[]): boolean {
    const name = paths[0]?.split(/[\\/]/).pop() ?? "";
    const payload: UiDragPayload = {
      kind: "files",
      data: { paths: [...paths] },
      label: paths.length > 1 ? `${name} +${paths.length - 1}` : name,
    };
    for (const e of chain(this.pick(x, y))) {
      const answer = e.node.drop?.accept(payload, [x, y]);
      if (answer === undefined) continue;
      e.node.drop?.onDrop(payload, [x, y], typeof answer === "string" ? answer : answer.effect);
      return true;
    }
    return false;
  }

  // ---- Window focus ----

  /** The window lost the system focus: overlays close, a drag ends, a capture lets go. */
  #blurWindow(): void {
    for (const o of [...this.#overlays()].reverse()) o.node.portal?.onDismiss?.("blur");
    if (this.#drag) this.#endDrag();
    this.#scrollbarDrag = undefined;
    this.#letGo();
  }

  /** Ends a captured gesture where the pointer last was, as its release would, without a click. */
  #endCapture(): void {
    const captured = this.#capturedId === null ? undefined : this.tree.findLayout(this.#capturedId);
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
  }

  /** Ends a captured gesture and forgets the held keys, tooltip and hover intents. */
  #letGo(): void {
    this.#endCapture();
    this.#pressedKeys.clear();
    this.#hideTooltip("dismiss");
    this.#tooltipCandidate = null;
    this.#safe = null;
    this.#intents.clear();
    this.#text?.cancelIme();
  }

  /** The open overlay-layer Portals that can be dismissed, oldest first. */
  #overlays(): LaidOutUiNode[] {
    return this.tree.paintList.filter(
      (e) =>
        e.parent === null &&
        e.layer === "overlay" &&
        e.node.portal?.onDismiss !== undefined &&
        !this.tree.motion.leaving(e.id),
    );
  }

  // ---- Focus ----

  /** The Panel `entry` is in: a Portal's is that of the node that opened it, or of its owner. */
  #panelOf(entry: LaidOutUiNode): Nullable<string> {
    for (const e of chain(entry)) if (e.node.panel !== undefined) return e.node.panel;
    const root = rootOf(entry);
    if (root.layer === "base") return null;
    const opener = this.#openers.get(root.id);
    const from = opener === undefined ? undefined : this.tree.findLayout(opener);
    if (from) return this.#panelOf(from);
    // A Portal's id starts with the id of the node it was built under.
    for (let id = root.id; id.includes("/"); ) {
      id = id.slice(0, id.lastIndexOf("/"));
      const owner = this.tree.findLayout(id);
      if (owner) return this.#panelOf(owner);
    }
    return null;
  }

  /** What a Panel focuses when entered: its last focus, its default, or its first Tab stop. */
  #panelTarget(panel: LaidOutUiNode): Optional<LaidOutUiNode> {
    const id = panel.node.panel as string;
    const remembered = this.#panelFocus.get(id);
    const last = remembered === undefined ? undefined : this.tree.findLayout(remembered);
    if (last && isUiFocusable(last.node)) return last;
    const inside = this.tree.paintList.filter((e) => chain(e).includes(panel));
    return (
      inside.find((e) => e.node.defaultFocus && isUiFocusable(e.node)) ?? this.#tabStops(panel)[0]
    );
  }

  #setFocus(next: Nullable<LaidOutUiNode>, modality: UiInputModality): void {
    this.#modality = modality;
    this.#focusedAt = ++focusMoves;
    const nextId = next?.id ?? null;
    if (nextId === this.#focusedId) return;
    const from = this.#focusedId;
    const prev = from === null ? undefined : this.tree.findLayout(from);
    this.#leave();
    if (next) {
      const root = rootOf(next);
      if (root.layer !== "base" && from !== null && (!prev || rootOf(prev) !== root)) {
        if (!this.#openers.has(root.id)) this.#openers.set(root.id, from);
      }
      const panel = this.#panelOf(next);
      if (panel !== null && root.layer === "base") this.#panelFocus.set(panel, next.id);
      const composite = this.#compositeOf(next);
      if (composite) this.#roving.set(composite.id, next.id);
    }
    this.#focusedId = nextId;
    if (next) this.#enterText(next);
    next?.node.onFocus?.();
    if (next && modality === "keyboard") {
      const tip = chain(next).find((e) => e.node.tooltip !== undefined);
      this.#setTooltipCandidate(tip && showsTooltip(tip.node) ? tip.id : null);
    }
    this.#text?.placeIme();
  }

  /** Starts the text session of `focused`, when it is a text field; Tabbing in selects it all. */
  #enterText(focused: LaidOutUiNode): void {
    if (!focused.node.textInput) return;
    this.#text = new UiTextSession(
      this.tree,
      focused,
      this.#textHost,
      this.#modality === "keyboard",
    );
  }

  /** Ends the focus's text session, when it has one. */
  #leaveText(): void {
    this.#text?.end();
    this.#text = null;
  }

  /** The one way out of the focused node, still in the tree or not. */
  #leave(): void {
    const id = this.#focusedId;
    if (id === null) return;
    this.#leaveText();
    this.#focusedId = null;
    this.tree.findNode(id)?.onBlur?.();
    // Where an `onBlur` moves the focus, the move it was called for leaves too.
    this.#leave();
  }

  /** After a new layout: a Portal that closed hands the focus back; `autoFocus` nodes take it. */
  #afterLayout(): void {
    const closing = (portal: string) =>
      !this.tree.findLayout(portal) || this.tree.motion.leaving(portal);
    // Innermost first, over a copy: handing the focus back records openers again.
    for (const [portal, opener] of [...this.#openers].reverse()) {
      if (!closing(portal)) continue;
      this.#openers.delete(portal);
      const focused = this.#focusedId === null ? undefined : this.tree.findLayout(this.#focusedId);
      let back = this.tree.findLayout(opener) ?? standIn(this.tree, opener);
      // An opener in a Portal closing too hands the focus on to that Portal's opener.
      const passed = new Set<string>();
      for (let root = back && rootOf(back); root && root.layer !== "base" && closing(root.id); ) {
        if (passed.has(root.id)) break;
        passed.add(root.id);
        const next = this.#openers.get(root.id);
        back = next === undefined ? undefined : this.tree.findLayout(next);
        root = back && rootOf(back);
      }
      if (back && (!focused || rootOf(focused).id === portal)) {
        this.#setFocus(back, this.#modality);
      }
    }
    const focused = this.#focusedId === null ? undefined : this.tree.findLayout(this.#focusedId);
    if (!focused) this.#leave();
    else if (!focused.node.textInput) this.#leaveText();
    else if (this.#text) this.#text.placeIme(true);
    else this.#enterText(focused);
    const seen = new Set<string>();
    for (const e of this.tree.paintList) {
      if (!e.node.autoFocus) continue;
      seen.add(e.id);
      if (!this.#autoFocusSeen.has(e.id)) this.#setFocus(e, this.#modality);
    }
    this.#autoFocusSeen = seen;
    const pending = this.#pendingIndex;
    if (pending) {
      const list = this.tree.findLayout(pending.list);
      const row =
        list && this.#items(list).find((e) => this.tree.virtualIndexOf(e.id) === pending.index);
      if (row) {
        this.#pendingIndex = null;
        this.#setFocus(row, "keyboard");
      }
    }
    if (this.#capturedId === null && this.#drag === null && this.#hovered.size > 0) {
      this.#hover(this.#pointerX, this.#pointerY);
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
  #items(composite: LaidOutUiNode): LaidOutUiNode[] {
    return this.tree.paintList.filter(
      (e) =>
        e !== composite &&
        this.#compositeOf(e) === composite &&
        (isUiFocusable(e.node) ||
          (e.node.states?.disabled === true && ITEM_ROLES.has(e.node.role))),
    );
  }

  /** Where Tab and the Panel's default stop: a Panel, an overlay or the whole base this.tree. */
  #scopeOf(entry: LaidOutUiNode): LaidOutUiNode {
    for (const e of chain(entry)) if (e.node.panel !== undefined || e.parent === null) return e;
    return entry;
  }

  #tabStops(scope: LaidOutUiNode): LaidOutUiNode[] {
    const stops: LaidOutUiNode[] = [];
    const taken = new Set<LaidOutUiNode>();
    for (const e of this.tree.paintList) {
      if (!isUiFocusable(e.node) || this.#scopeOf(e) !== scope) continue;
      const composite = this.#compositeOf(e);
      if (!composite) {
        stops.push(e);
        continue;
      }
      if (taken.has(composite)) continue;
      taken.add(composite);
      const items = this.#items(composite).filter((i) => isUiFocusable(i.node));
      const remembered = this.#roving.get(composite.id);
      const stop =
        items.find((i) => i.id === remembered) ??
        items.find((i) => i.node.states?.selected) ??
        items[0];
      if (stop) stops.push(stop);
    }
    return stops;
  }

  #tab(back: boolean): boolean {
    const focused = this.#focusedId === null ? undefined : this.tree.findLayout(this.#focusedId);
    const modal = [...this.tree.paintList]
      .reverse()
      .find((e) => e.parent === null && e.node.portal?.modal);
    const scope = focused ? this.#scopeOf(focused) : (modal ?? this.tree.paintList[0]);
    if (!scope) return false;
    const stops = this.#tabStops(scope);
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
    const stop = stops[next] as LaidOutUiNode;
    this.#setFocus(stop, "keyboard");
    this.tree.scrollIntoView(stop.id, "nearest");
    return true;
  }

  /** Moves the focus to where it last was in the next Panel in tree order, or with `back` the one before. */
  cyclePanels(back: boolean): boolean {
    const panels = this.tree.paintList.filter(
      (e) => e.layer === "base" && e.node.panel !== undefined,
    );
    if (panels.length === 0) return false;
    const current = this.focusedPanel();
    const at = panels.findIndex((p) => p.node.panel === current);
    const step = back ? -1 : 1;
    for (let i = 1; i <= panels.length; i++) {
      const start = at === -1 ? (back ? 0 : -1) : at;
      const panel = panels[(start + step * i + panels.length * 2) % panels.length] as LaidOutUiNode;
      const target = this.#panelTarget(panel) ?? (isUiFocusable(panel.node) ? panel : undefined);
      if (target) {
        this.#setFocus(target, "keyboard");
        return true;
      }
    }
    return false;
  }

  /** Arrow keys, Home, End and the page keys inside the composite around the focus. */
  #rove(focused: LaidOutUiNode, key: string): boolean {
    const own = focused.node.role && COMPOSITES[focused.node.role] ? focused : undefined;
    const composite = own ?? this.#compositeOf(focused);
    if (!composite) return false;
    const axis = COMPOSITES[composite.node.role as UiRole];
    const items = this.#items(composite);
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
        pending?.list === composite.id
          ? pending.index
          : (this.tree.virtualIndexOf(focused.id) ?? 0);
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
      this.focusIndex(composite.id, to);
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
    this.#setFocus(item, "keyboard");
    this.tree.scrollIntoView(item.id, "nearest");
    return true;
  }

  /** Type-ahead: letters typed within `delay.keyBurst` find the next item they start. */
  #typeAhead(focused: LaidOutUiNode, key: string): boolean {
    const composite = this.#compositeOf(focused);
    if (!composite || !TYPE_AHEAD.has(composite.node.role)) return false;
    const now = this.#now();
    if (now - this.#typedAt > this.tree.motion.tokens.delay.keyBurst) this.#typed = "";
    this.#typedAt = now;
    this.#typed += key.toLowerCase();
    const items = this.#items(composite);
    const repeat = [...this.#typed].every((c) => c === this.#typed[0]);
    const prefix = repeat ? (this.#typed[0] as string) : this.#typed;
    const at = items.indexOf(focused);
    // A new letter looks past the focus; a longer prefix may still match the focused item.
    const from = repeat ? at + 1 : at;
    for (let i = 0; i < items.length; i++) {
      const item = items[(from + i + items.length) % items.length] as LaidOutUiNode;
      if (this.#nameOf(item).toLowerCase().startsWith(prefix)) {
        if (item !== focused) this.#setFocus(item, "keyboard");
        this.tree.scrollIntoView(item.id, "nearest");
        return true;
      }
    }
    return true;
  }

  #nameOf(entry: LaidOutUiNode): string {
    const own = entry.node.name ?? plain(entry.node);
    if (own !== undefined) return own;
    const inside = this.tree.paintList.find(
      (e) => e.id.startsWith(`${entry.id}/`) && plain(e.node),
    );
    return inside ? (plain(inside.node) as string) : "";
  }

  // ---- Keys ----

  /**
   * @internal Follows which keys are down; one another Surface `used` is no Alt of this one's.
   * Answers whether `e` lets go of an Alt pressed alone.
   */
  followKey(e: KeyEvent, used: boolean): boolean {
    const alt = e.code === "AltLeft" || e.code === "AltRight";
    const alone = alt && this.#altAlone;
    if (e.phase === "up") {
      this.#pressedKeys.delete(e.code);
      if (alt) this.#altAlone = false;
      return alone;
    }
    if (!e.repeat) this.#altAlone = alt && !used;
    this.#pressedKeys.add(e.code);
    return false;
  }

  /** @internal Whether a key is its before a world panel's: it has the focus, an overlay or a gesture. */
  get holdsKeys(): boolean {
    return this.#focusedId !== null || this.holdsPointer || this.#overlays().length > 0;
  }

  #handleKey(pressed: KeyEvent): boolean {
    let e = pressed;
    const altAlone = this.followKey(e, false);
    if (e.phase === "up") {
      if (!altAlone) return false;
      // Alt let go with nothing pressed since goes on as the Shortcut `Alt`.
      e = { ...e, phase: "down", key: "Alt", code: "", modifiers: 0, repeat: false };
    }
    this.#hideTooltip("dismiss");
    const chord = formatChord(e.key, e.code, e.modifiers);

    if (e.key === "Escape" && this.cancelGesture()) return true;
    const overlays = this.#overlays();
    if (e.key === "Escape" && overlays.length > 0 && !this.#text?.state.imeComposing) {
      overlays[overlays.length - 1]?.node.portal?.onDismiss?.("escape");
      return true;
    }
    if (this.#text?.state.imeComposing) return false;

    const focused = this.#focusedId === null ? undefined : this.tree.findLayout(this.#focusedId);
    const typed = this.#text?.key(e);
    if (typed === "leave") this.#setFocus(null, this.#modality);
    if (typed) return true;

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

    if (this.#navigate(focused, e, chord)) return true;
    // An open overlay keeps the keys from the Panels and global Shortcuts.
    if (overlays.length > 0) return true;
    const at = focused?.id ?? "";
    const panel = focused ? this.#panelOf(focused) : null;
    if (panel !== null && this.keyRouting.panel?.(chord, panel, event(at))) return true;
    if (this.keyRouting.global?.(chord, event(at))) return true;
    return false;
  }

  #navigate(focused: Optional<LaidOutUiNode>, e: KeyEvent, chord: string): boolean {
    if (chord === "Tab" || chord === "Shift+Tab") return this.#tab(chord !== "Tab");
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
      this.#rove(focused, e.key)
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
        keyboard: true,
        stop: () => {},
        capture: () => {},
      });
      return true;
    }
    if (plainKey && e.key.length === 1 && e.key !== " ") return this.#typeAhead(focused, e.key);
    return false;
  }
}
