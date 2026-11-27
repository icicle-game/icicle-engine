import type { Nullable, Optional } from "@icicle-engine/core/protocol-client";
import "../menu.css";
import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, createSignal, For, onSettled, Show } from "solid-js";

export interface QuickPickItem {
  readonly id: string;
  readonly label: string;
  /** Shown after the label, such as "Built-in". */
  readonly detail?: Optional<string>;
  /** A shortcut shown after the label, as data not to translate. */
  readonly keys?: Optional<string>;
  /** Shown greyed out; picking it does nothing. */
  readonly disabled?: Optional<boolean>;
}

/** What a Quick Pick lists and does with the item picked. */
export interface QuickPickSpec {
  /** The dialog's accessible name. */
  readonly label: string;
  readonly placeholder: string;
  /** Reactive; the items for what is typed, in the order shown. */
  readonly items: (query: string) => readonly QuickPickItem[];
  readonly onPick: (item: QuickPickItem, query: string) => void;
  /** Said when no item matches; nothing is said without it. */
  readonly empty?: Optional<string>;
}

const optionId = (i: number) => `icicle-palette-${i}`;

/**
 * A list to pick from as one types: ↑ and ↓ move, Enter picks; Esc closes it and so does the focus
 * leaving it. Picking first gives the focus back to where it was.
 */
export function QuickPick(props: QuickPickSpec & { onClose: () => void }): JSX.Element {
  let dialog!: HTMLDivElement;
  let input!: HTMLInputElement;
  let before: Optional<HTMLElement>;
  const [query, setQuery] = createSignal("");
  const [active, setActive] = createSignal(0);
  const found = createMemo(() => props.items(query()));
  const close = (back: boolean) => {
    props.onClose();
    if (back && before?.isConnected) before.focus();
  };
  const pick = (i: number) => {
    const item = found()[i];
    if (!item || item.disabled) return;
    const typed = query();
    close(true);
    props.onPick(item, typed);
  };
  createEffect(active, (i) => {
    dialog.querySelector(`#${optionId(i)}`)?.scrollIntoView?.({ block: "nearest" });
  });
  onSettled(() => {
    before = (input.ownerDocument.activeElement as Nullable<HTMLElement>) ?? undefined;
    input.focus();
  });
  return (
    <div
      ref={dialog}
      role="dialog"
      aria-modal="true"
      aria-label={props.label}
      class="icicle-palette"
      onFocusOut={(e) => {
        if (!dialog.contains(e.relatedTarget as Nullable<Node>)) close(false);
      }}
    >
      <input
        ref={input}
        class="icicle-input"
        role="combobox"
        aria-expanded="true"
        aria-controls="icicle-palette-list"
        aria-activedescendant={found().length > 0 ? optionId(active()) : undefined}
        aria-autocomplete="list"
        placeholder={props.placeholder}
        onInput={(e) => {
          setQuery(e.currentTarget.value);
          setActive(0);
        }}
        onKeyDown={(e) => {
          const n = found().length;
          if (e.key === "ArrowDown") setActive((active() + 1) % Math.max(n, 1));
          else if (e.key === "ArrowUp") setActive((active() - 1 + n) % Math.max(n, 1));
          else if (e.key === "Enter") pick(active());
          else if (e.key === "Escape") close(true);
          else return;
          e.preventDefault();
        }}
      />
      {/* A press on the list keeps the focus in the input. */}
      <div
        id="icicle-palette-list"
        role="listbox"
        aria-label={props.label}
        onMouseDown={(e) => e.preventDefault()}
      >
        {/* By id: the items are made anew as what they show changes. */}
        <For each={found()} keyed={(item) => item.id}>
          {(item, i) => (
            <button
              type="button"
              tabindex={-1}
              id={optionId(i())}
              role="option"
              class="icicle-palette-option"
              aria-selected={i() === active() ? "true" : "false"}
              aria-disabled={item().disabled ? "true" : undefined}
              onClick={() => pick(i())}
            >
              <span>{item().label}</span>
              <Show when={item().detail !== undefined}>
                <span class="icicle-menu-keys">{item().detail}</span>
              </Show>
              <span class="icicle-menu-keys" translate="no">
                {item().keys}
              </span>
            </button>
          )}
        </For>
      </div>
      <Show when={props.empty !== undefined && found().length === 0}>
        <p class="icicle-palette-empty">{props.empty}</p>
      </Show>
    </div>
  );
}
