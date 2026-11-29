import type { HostInput, HostInputEvent, Nullable, Optional } from "@icicle-engine/core";
import {
  isUiFocusable,
  isUiInteractive,
  type LaidOutUiNode,
  type UiNode,
  type UiTree,
} from "./ui-tree.ts";

export interface UiInputState {
  readonly hoveredId: Nullable<string>;
  readonly tooltipId: Nullable<string>;
  readonly pointerX: number;
  readonly pointerY: number;
  readonly activeId: Nullable<string>;
  readonly capturedId: Nullable<string>;
  readonly focusedId: Nullable<string>;
  readonly caret: number;
  readonly imeComposing: boolean;
  readonly imePreedit: string;
  readonly imeCursor: number;
  readonly pressedKeys: ReadonlySet<string>;
}

/** Normalized keyboard shortcut descriptor (`"Ctrl+S"`, `"Shift+F5"`, `"Delete"`, etc.). */
export type UiShortcutHandler = () => void;

function formatShortcutCombo(key: string, modifiers: number): string {
  const parts: string[] = [];
  if (modifiers & 2) parts.push("Ctrl");
  if (modifiers & 1) parts.push("Shift");
  if (modifiers & 4) parts.push("Alt");
  if (modifiers & 8) parts.push("Meta");
  const normKey = key.length === 1 ? key.toUpperCase() : key;
  parts.push(normKey);
  return parts.join("+");
}

function defaultCursorFor(node: Optional<UiNode>): string {
  if (!node) return "default";
  if (node.style?.cursor) return node.style.cursor;
  if (node.kind === "button") return "pointer";
  if (node.kind === "input") return "text";
  return "default";
}

/**
 * Stateful UI input controller managing hover, active press, keyboard focus, text editing caret,
 * CJK IME composition preedit, and Host cursor / IME candidate box synchronization.
 */
export class UiInteractionController {
  readonly windowId: string;
  #hoveredId: Nullable<string> = null;
  #tooltipId: Nullable<string> = null;
  #pointerX = 0;
  #pointerY = 0;
  #activeId: Nullable<string> = null;
  #capturedId: Nullable<string> = null;
  #dragStartX = 0;
  #dragStartY = 0;
  #dragLastX = 0;
  #dragLastY = 0;
  #dragButton = 0;
  #focusedId: Nullable<string> = null;
  #caret = 0;
  #imeComposing = false;
  #imePreedit = "";
  #imeCursor = 0;
  #lastCursor = "";
  readonly #pressedKeys = new Set<string>();
  readonly #shortcuts = new Map<string, UiShortcutHandler>();

  constructor(windowId = "main") {
    this.windowId = windowId;
  }

  /** Registers a global keyboard shortcut (e.g. `"Ctrl+S"`, `"Ctrl+Z"`, `"F5"`, `"Delete"`). */
  registerShortcut(combo: string, handler: UiShortcutHandler): () => void {
    this.#shortcuts.set(combo, handler);
    return () => {
      if (this.#shortcuts.get(combo) === handler) this.#shortcuts.delete(combo);
    };
  }

  get state(): UiInputState {
    return {
      hoveredId: this.#hoveredId,
      tooltipId: this.#tooltipId,
      pointerX: this.#pointerX,
      pointerY: this.#pointerY,
      activeId: this.#activeId,
      capturedId: this.#capturedId,
      focusedId: this.#focusedId,
      caret: this.#caret,
      imeComposing: this.#imeComposing,
      imePreedit: this.#imePreedit,
      imeCursor: this.#imeCursor,
      pressedKeys: this.#pressedKeys,
    };
  }

  /** Returns the visual text for `node`, including inline IME preedit when actively composing. */
  displayTextFor(node: UiNode): string {
    const base = node.text ?? "";
    if (this.#focusedId === node.id && this.#imeComposing && this.#imePreedit.length > 0) {
      const pos = Math.min(Math.max(0, this.#caret), base.length);
      return base.slice(0, pos) + this.#imePreedit + base.slice(pos);
    }
    return base;
  }

  /** Synchronizes the Host IME candidate rectangle with the currently focused input node. */
  syncIme(tree: UiTree, hostInput?: HostInput): void {
    if (!hostInput?.setImeState) return;
    if (this.#focusedId === null) {
      hostInput.setImeState(this.windowId, null);
      return;
    }
    const laid = tree.findLayout(this.#focusedId);
    if (laid?.node.kind !== "input") {
      hostInput.setImeState(this.windowId, null);
      return;
    }
    const text = laid.node.text ?? "";
    const pos = Math.min(Math.max(0, this.#caret), text.length);
    const s = tree.scale || 1;
    hostInput.setImeState(this.windowId, {
      rect: [laid.x * s, laid.y * s, laid.width * s, laid.height * s],
      text,
      selection: [pos, pos],
    });
  }

  processEvents(tree: UiTree, events: readonly HostInputEvent[], hostInput?: HostInput): void {
    for (const event of events) {
      if (event.window !== this.windowId) continue;
      this.dispatchEvent(tree, event, hostInput);
    }
  }

  dispatchEvent(tree: UiTree, event: HostInputEvent, hostInput?: HostInput): boolean {
    switch (event.kind) {
      case "pointer":
        return this.#handlePointer(tree, event, hostInput);
      case "wheel":
        return this.#handleWheel(tree, event);
      case "key":
        return this.#handleKey(tree, event, hostInput);
      case "text":
        return this.#handleText(tree, event.text, hostInput);
      case "ime":
        return this.#handleIme(tree, event, hostInput);
      case "focus":
        if (!event.focused) {
          this.#tooltipId = null;
          this.#capturedId = null;
          this.#activeId = null;
          this.#pressedKeys.clear();
          this.#setFocus(tree, null, hostInput);
        }
        return false;
    }
  }

  #setCursor(cursor: string, hostInput?: HostInput): void {
    if (cursor === this.#lastCursor) return;
    this.#lastCursor = cursor;
    hostInput?.setCursor?.(this.windowId, cursor);
  }

  #setFocus(tree: UiTree, next: Nullable<LaidOutUiNode>, hostInput?: HostInput): void {
    const nextId = next?.node.id ?? null;
    if (nextId === this.#focusedId) {
      if (next?.node.kind === "input") this.syncIme(tree, hostInput);
      return;
    }
    if (this.#focusedId !== null) {
      const prev = tree.findNode(this.#focusedId);
      this.#imeComposing = false;
      this.#imePreedit = "";
      this.#imeCursor = 0;
      prev?.onBlur?.();
    }
    this.#focusedId = nextId;
    if (next) {
      if (next.node.kind === "input") {
        this.#caret = (next.node.text ?? "").length;
      }
      next.node.onFocus?.();
    }
    this.syncIme(tree, hostInput);
  }

  #handlePointer(
    tree: UiTree,
    event: Extract<HostInputEvent, { readonly kind: "pointer" }>,
    hostInput?: HostInput,
  ): boolean {
    this.#pointerX = event.x;
    this.#pointerY = event.y;
    if (this.#capturedId !== null) {
      if (event.phase === "move" && event.buttons === 0) {
        // Pointer was released outside the window (for example after an OS WM drag/resize handoff).
        this.#capturedId = null;
        this.#activeId = null;
      } else {
        this.#tooltipId = null;
        const captured = tree.findNode(this.#capturedId);
        if (event.phase === "move") {
          const dx = event.x - this.#dragLastX;
          const dy = event.y - this.#dragLastY;
          this.#dragLastX = event.x;
          this.#dragLastY = event.y;
          if (captured) {
            this.#setCursor(defaultCursorFor(captured), hostInput);
            captured.onDrag?.({
              nodeId: captured.id,
              x: event.x,
              y: event.y,
              dx,
              dy,
              startX: this.#dragStartX,
              startY: this.#dragStartY,
              button: this.#dragButton,
              modifiers: event.modifiers,
            });
          }
          return true;
        }
        if (event.phase === "up" || event.phase === "cancel") {
          const capId = this.#capturedId;
          this.#capturedId = null;
          this.#activeId = null;
          if (captured) {
            captured.onPointerUp?.({
              nodeId: capId,
              x: event.x,
              y: event.y,
              button: event.button,
              modifiers: event.modifiers,
            });
          }
          const hitAfter = tree.hitTest(event.x, event.y);
          this.#hoveredId = hitAfter?.node.id ?? null;
          this.#setCursor(defaultCursorFor(hitAfter?.node), hostInput);
          if (event.phase === "up" && hitAfter?.node.id === capId) {
            if (event.button === 2) {
              hitAfter.node.onRightClick?.({
                nodeId: capId,
                x: event.x,
                y: event.y,
                button: event.button,
                modifiers: event.modifiers,
              });
            } else {
              hitAfter.node.onClick?.({
                nodeId: capId,
                x: event.x,
                y: event.y,
                button: event.button,
                modifiers: event.modifiers,
              });
            }
          }
          return true;
        }
      }
    }

    const hit =
      event.phase === "down" && event.button !== 0
        ? tree.hitTest(
            event.x,
            event.y,
            (n) => !n.primaryButtonOnly && !n.disabled && isUiInteractive(n),
          )
        : tree.hitTest(event.x, event.y);
    this.#hoveredId = hit?.node.id ?? null;
    this.#setCursor(defaultCursorFor(hit?.node), hostInput);

    if (event.phase === "move") {
      this.#tooltipId =
        event.buttons === 0 ? (tree.hitTestTooltip(event.x, event.y)?.node.id ?? null) : null;
    }

    if (event.phase === "down") {
      this.#tooltipId = null;
      this.#capturedId = null;
      const tracksUp =
        hit !== undefined &&
        Boolean(
          hit.node.onClick || hit.node.onRightClick || hit.node.onDrag || hit.node.onPointerUp,
        );
      this.#activeId = tracksUp ? hit.node.id : null;
      if (hit) {
        if (isUiFocusable(hit.node)) {
          this.#setFocus(tree, hit, hostInput);
        } else {
          this.#setFocus(tree, null, hostInput);
        }
        hit.node.onPointerDown?.({
          nodeId: hit.node.id,
          x: event.x,
          y: event.y,
          button: event.button,
          modifiers: event.modifiers,
        });
        if (hit.node.onDrag || hit.node.onPointerUp) {
          this.#capturedId = hit.node.id;
          this.#dragStartX = event.x;
          this.#dragStartY = event.y;
          this.#dragLastX = event.x;
          this.#dragLastY = event.y;
          this.#dragButton = event.button;
        }
      } else {
        this.#setFocus(tree, null, hostInput);
      }
      return hit !== undefined;
    }

    if (event.phase === "up") {
      const wasActive = this.#activeId;
      this.#activeId = null;
      if (hit && wasActive === hit.node.id) {
        if (event.button === 2) {
          hit.node.onRightClick?.({
            nodeId: hit.node.id,
            x: event.x,
            y: event.y,
            button: event.button,
            modifiers: event.modifiers,
          });
        } else {
          hit.node.onClick?.({
            nodeId: hit.node.id,
            x: event.x,
            y: event.y,
            button: event.button,
            modifiers: event.modifiers,
          });
        }
        return true;
      }
      return false;
    }

    if (event.phase === "cancel") {
      this.#activeId = null;
      this.#capturedId = null;
      this.#hoveredId = null;
      this.#tooltipId = null;
      this.#setCursor("default", hostInput);
    }

    return hit !== undefined;
  }

  #handleWheel(tree: UiTree, event: Extract<HostInputEvent, { readonly kind: "wheel" }>): boolean {
    this.#tooltipId = null;
    const hit = tree.hitTest(event.x, event.y, (n) => n.onWheel !== undefined);
    if (!hit) return false;
    hit.node.onWheel?.({
      nodeId: hit.node.id,
      x: event.x,
      y: event.y,
      dx: event.dx,
      dy: event.dy,
      modifiers: event.modifiers,
    });
    return true;
  }

  #cycleFocus(tree: UiTree, backwards: boolean, hostInput?: HostInput): boolean {
    const focusables = tree.paintList.filter((e) => isUiFocusable(e.node));
    if (focusables.length === 0) return false;
    const currentIdx = focusables.findIndex((e) => e.node.id === this.#focusedId);
    const nextIdx =
      currentIdx === -1
        ? backwards
          ? focusables.length - 1
          : 0
        : (currentIdx + (backwards ? -1 : 1) + focusables.length) % focusables.length;
    const next = focusables[nextIdx] ?? null;
    this.#setFocus(tree, next, hostInput);
    return next !== null;
  }

  #handleKey(
    tree: UiTree,
    event: Extract<HostInputEvent, { readonly kind: "key" }>,
    hostInput?: HostInput,
  ): boolean {
    if (event.phase === "up") {
      this.#pressedKeys.delete(event.code);
      return false;
    }
    if (event.phase !== "down") return false;
    this.#pressedKeys.add(event.code);
    this.#tooltipId = null;

    // Dispatch global editor shortcuts when not actively composing IME or typing unmodified keys in an input.
    const focusedNode = this.#focusedId !== null ? tree.findNode(this.#focusedId) : undefined;
    const isTypingInInput = focusedNode?.kind === "input" && (event.modifiers & (2 | 4 | 8)) === 0;
    if (!this.#imeComposing && !isTypingInInput) {
      const combo = formatShortcutCombo(event.key, event.modifiers);
      const shortcut = this.#shortcuts.get(combo);
      if (shortcut) {
        shortcut();
        return true;
      }
    }

    if (event.key === "Tab" && !this.#imeComposing) {
      return this.#cycleFocus(tree, (event.modifiers & 1) !== 0, hostInput);
    }

    if (this.#focusedId === null) return false;
    const node = focusedNode;
    if (!node) return false;

    if (event.key === "Escape") {
      this.#setFocus(tree, null, hostInput);
      return true;
    }

    if (node.kind === "button" && (event.key === "Enter" || event.key === " ")) {
      const laid = tree.findLayout(node.id);
      node.onClick?.({
        nodeId: node.id,
        x: laid ? laid.x + laid.width * 0.5 : 0,
        y: laid ? laid.y + laid.height * 0.5 : 0,
        button: 0,
        modifiers: event.modifiers,
      });
      return true;
    }

    if (node.kind !== "input" || this.#imeComposing) return false;
    const text = node.text ?? "";
    const pos = Math.min(Math.max(0, this.#caret), text.length);

    switch (event.key) {
      case "Backspace": {
        if (pos === 0) return true;
        const next = text.slice(0, pos - 1) + text.slice(pos);
        node.text = next;
        this.#caret = pos - 1;
        node.onChange?.(next);
        this.syncIme(tree, hostInput);
        return true;
      }
      case "Delete": {
        if (pos >= text.length) return true;
        const next = text.slice(0, pos) + text.slice(pos + 1);
        node.text = next;
        node.onChange?.(next);
        this.syncIme(tree, hostInput);
        return true;
      }
      case "ArrowLeft":
        this.#caret = Math.max(0, pos - 1);
        this.syncIme(tree, hostInput);
        return true;
      case "ArrowRight":
        this.#caret = Math.min(text.length, pos + 1);
        this.syncIme(tree, hostInput);
        return true;
      case "Home":
        this.#caret = 0;
        this.syncIme(tree, hostInput);
        return true;
      case "End":
        this.#caret = text.length;
        this.syncIme(tree, hostInput);
        return true;
      case "Enter":
        node.onSubmit?.(text);
        return true;
      default:
        return false;
    }
  }

  #insertText(tree: UiTree, inserted: string, hostInput?: HostInput): boolean {
    if (this.#focusedId === null || inserted.length === 0) return false;
    const node = tree.findNode(this.#focusedId);
    if (node?.kind !== "input") return false;
    const text = node.text ?? "";
    const pos = Math.min(Math.max(0, this.#caret), text.length);
    const next = text.slice(0, pos) + inserted + text.slice(pos);
    node.text = next;
    this.#caret = pos + inserted.length;
    node.onChange?.(next);
    this.syncIme(tree, hostInput);
    return true;
  }

  #handleText(tree: UiTree, text: string, hostInput?: HostInput): boolean {
    if (this.#imeComposing) return false;
    return this.#insertText(tree, text, hostInput);
  }

  #handleIme(
    tree: UiTree,
    event: Extract<HostInputEvent, { readonly kind: "ime" }>,
    hostInput?: HostInput,
  ): boolean {
    if (this.#focusedId === null) return false;
    const node = tree.findNode(this.#focusedId);
    if (node?.kind !== "input") return false;

    switch (event.phase) {
      case "start":
        this.#imeComposing = true;
        this.#imePreedit = event.text;
        this.#imeCursor = event.cursor ?? event.text.length;
        return true;
      case "update":
        this.#imeComposing = true;
        this.#imePreedit = event.text;
        this.#imeCursor = event.cursor ?? event.text.length;
        return true;
      case "commit":
        this.#imeComposing = false;
        this.#imePreedit = "";
        this.#imeCursor = 0;
        return this.#insertText(tree, event.text, hostInput);
      case "cancel":
        this.#imeComposing = false;
        this.#imePreedit = "";
        this.#imeCursor = 0;
        return true;
    }
  }
}
