import type { HostInput, HostInputEvent, Nullable, Optional } from "@icicle-engine/core";
import { isUiFocusable, type LaidOutUiNode, type UiNode, type UiTree } from "./ui-tree.ts";

export interface UiInputState {
  readonly hoveredId: Nullable<string>;
  readonly activeId: Nullable<string>;
  readonly focusedId: Nullable<string>;
  readonly caret: number;
  readonly imeComposing: boolean;
  readonly imePreedit: string;
  readonly imeCursor: number;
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
  #activeId: Nullable<string> = null;
  #focusedId: Nullable<string> = null;
  #caret = 0;
  #imeComposing = false;
  #imePreedit = "";
  #imeCursor = 0;
  #lastCursor = "";

  constructor(windowId = "main") {
    this.windowId = windowId;
  }

  get state(): UiInputState {
    return {
      hoveredId: this.#hoveredId,
      activeId: this.#activeId,
      focusedId: this.#focusedId,
      caret: this.#caret,
      imeComposing: this.#imeComposing,
      imePreedit: this.#imePreedit,
      imeCursor: this.#imeCursor,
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
  syncIme(tree: UiTree, hostInput?: Optional<HostInput>): void {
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
    hostInput.setImeState(this.windowId, {
      rect: [laid.x, laid.y, laid.width, laid.height],
      text,
      selection: [pos, pos],
    });
  }

  processEvents(
    tree: UiTree,
    events: readonly HostInputEvent[],
    hostInput?: Optional<HostInput>,
  ): void {
    for (const event of events) {
      if (event.window !== this.windowId) continue;
      this.dispatchEvent(tree, event, hostInput);
    }
  }

  dispatchEvent(tree: UiTree, event: HostInputEvent, hostInput?: Optional<HostInput>): boolean {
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
          this.#setFocus(tree, null, hostInput);
        }
        return false;
    }
  }

  #setCursor(cursor: string, hostInput?: Optional<HostInput>): void {
    if (cursor === this.#lastCursor) return;
    this.#lastCursor = cursor;
    hostInput?.setCursor?.(this.windowId, cursor);
  }

  #setFocus(tree: UiTree, next: Nullable<LaidOutUiNode>, hostInput?: Optional<HostInput>): void {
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
    hostInput?: Optional<HostInput>,
  ): boolean {
    const hit = tree.hitTest(event.x, event.y);
    this.#hoveredId = hit?.node.id ?? null;
    this.#setCursor(defaultCursorFor(hit?.node), hostInput);

    if (event.phase === "down") {
      this.#activeId = hit?.node.id ?? null;
      if (hit && isUiFocusable(hit.node)) {
        this.#setFocus(tree, hit, hostInput);
      } else {
        this.#setFocus(tree, null, hostInput);
      }
      return hit !== undefined;
    }

    if (event.phase === "up") {
      const wasActive = this.#activeId;
      this.#activeId = null;
      if (hit && wasActive === hit.node.id) {
        hit.node.onClick?.({
          nodeId: hit.node.id,
          x: event.x,
          y: event.y,
          button: event.button,
          modifiers: event.modifiers,
        });
        return true;
      }
      return false;
    }

    if (event.phase === "cancel") {
      this.#activeId = null;
      this.#hoveredId = null;
      this.#setCursor("default", hostInput);
    }

    return hit !== undefined;
  }

  #handleWheel(tree: UiTree, event: Extract<HostInputEvent, { readonly kind: "wheel" }>): boolean {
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

  #handleKey(
    tree: UiTree,
    event: Extract<HostInputEvent, { readonly kind: "key" }>,
    hostInput?: Optional<HostInput>,
  ): boolean {
    if (event.phase !== "down" || this.#focusedId === null) return false;
    const node = tree.findNode(this.#focusedId);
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

  #insertText(tree: UiTree, inserted: string, hostInput?: Optional<HostInput>): boolean {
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

  #handleText(tree: UiTree, text: string, hostInput?: Optional<HostInput>): boolean {
    if (this.#imeComposing) return false;
    return this.#insertText(tree, text, hostInput);
  }

  #handleIme(
    tree: UiTree,
    event: Extract<HostInputEvent, { readonly kind: "ime" }>,
    hostInput?: Optional<HostInput>,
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
