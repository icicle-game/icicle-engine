import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createEffect, Show } from "solid-js";
import { Search, X } from "../theme/icons.ts";
import "./field.css";
import "./search-box.css";

/** A filter typed into: reported at each keystroke; Esc clears it, then hands focus back. */
export function SearchBox(props: {
  label: string;
  clearLabel: string;
  value: string;
  onInput: (query: string) => void;
  placeholder?: Optional<string>;
  /** Esc on an empty box: give focus back to what the box filters. */
  onLeave?: Optional<() => void>;
  /** The box picks from this listbox, its option `active` the one picked. */
  listbox?: Optional<{ readonly id: string; readonly active: Optional<string> }>;
}): JSX.Element {
  let input!: HTMLInputElement;
  // Written only when the query changes, never over what is being typed.
  createEffect(
    () => props.value,
    (value) => {
      if (input.value !== value) input.value = value;
    },
  );
  return (
    <span class="icicle-search">
      <Search />
      {/* biome-ignore lint/a11y/useAriaPropsSupportedByRole: the role is combobox whenever aria-expanded is set */}
      <input
        ref={input}
        class="icicle-input"
        type="search"
        aria-label={props.label}
        role={props.listbox && "combobox"}
        aria-expanded={props.listbox && "true"}
        aria-controls={props.listbox?.id}
        aria-activedescendant={props.listbox?.active}
        aria-autocomplete={props.listbox && "list"}
        placeholder={props.placeholder}
        onInput={(event) => props.onInput(event.currentTarget.value)}
        onKeyDown={(event) => {
          if (event.key !== "Escape") return;
          if (props.value === "") props.onLeave?.();
          else props.onInput("");
        }}
      />
      <Show when={props.value !== ""}>
        <button
          type="button"
          aria-label={props.clearLabel}
          title={props.clearLabel}
          onClick={() => {
            props.onInput("");
            input.focus();
          }}
        >
          <X />
        </button>
      </Show>
    </span>
  );
}
