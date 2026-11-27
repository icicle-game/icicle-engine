import type { JsonObject, Nullable } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import {
  createEffect,
  createMemo,
  createSignal,
  createUniqueId,
  For,
  onSettled,
  Show,
} from "solid-js";
import { addChoices, type Choice } from "./add-component.ts";
import { m } from "./i18n/i18n.ts";
import { SearchBox } from "./ui/search-box.tsx";
import "./menu.css";
import "./add-component.css";

/**
 * The Add Component button, and under it the list of the Components `targets` can take, searched by
 * what is typed. ↑ and ↓ pick one, Enter adds it; Esc closes the list, giving the focus back to the
 * button, and so does the focus leaving it.
 */
export function AddComponent(props: {
  schemas: Readonly<Record<string, JsonObject>>;
  /** Each target Entity's Components' ids. */
  targets: readonly (readonly string[])[];
  onAdd: (id: string) => void;
}): JSX.Element {
  let button!: HTMLButtonElement;
  const [open, setOpen] = createSignal(false);
  return (
    <div class="icicle-add-component">
      <button
        ref={button}
        type="button"
        class="icicle-button"
        aria-haspopup="dialog"
        aria-expanded={open() ? "true" : "false"}
        onClick={() => setOpen(!open())}
      >
        {m().inspector.addComponent}
      </button>
      <Show when={open()}>
        <ChoiceList
          schemas={props.schemas}
          targets={props.targets}
          button={button}
          onClose={(back) => {
            setOpen(false);
            if (back) button.focus();
          }}
          onAdd={props.onAdd}
        />
      </Show>
    </div>
  );
}

function ChoiceList(props: {
  schemas: Readonly<Record<string, JsonObject>>;
  targets: readonly (readonly string[])[];
  button: HTMLButtonElement;
  onClose: (back: boolean) => void;
  onAdd: (id: string) => void;
}): JSX.Element {
  let popup!: HTMLDivElement;
  const id = createUniqueId();
  const optionId = (i: number) => `${id}-${i}`;
  const [query, setQuery] = createSignal("");
  const [active, setActive] = createSignal(0);
  const groups = createMemo(() => addChoices(props.schemas, props.targets, query()));
  const found = createMemo(() => groups().flatMap((g) => g.choices));
  const index = createMemo(() => new Map(found().map((c, i) => [c, i])));
  const add = (i: number) => {
    const choice = found()[i];
    if (!choice) return;
    props.onClose(true);
    props.onAdd(choice.id);
  };
  createEffect(active, (i) => {
    popup.querySelector(`#${CSS.escape(optionId(i))}`)?.scrollIntoView?.({ block: "nearest" });
  });
  onSettled(() => {
    popup.scrollIntoView?.({ block: "nearest" });
    popup.querySelector("input")?.focus();
  });
  const option = (choice: Choice) => (
    <button
      type="button"
      tabindex={-1}
      id={optionId(index().get(choice) ?? 0)}
      role="option"
      class="icicle-palette-option"
      data-choice={choice.id}
      aria-selected={index().get(choice) === active() ? "true" : "false"}
      onClick={() => add(index().get(choice) ?? -1)}
    >
      <span class="icicle-add-component-name">
        <span translate="no">{choice.short}</span>
        <span class="icicle-menu-keys" translate="no">
          {choice.id}
        </span>
      </span>
      <Show when={choice.alsoAdds.length > 0}>
        <span class="icicle-add-component-also">
          {m().inspector.alsoAdds({ components: choice.alsoAdds })}
        </span>
      </Show>
    </button>
  );
  return (
    <div
      ref={popup}
      role="dialog"
      aria-label={m().inspector.addComponentLabel}
      class="icicle-add-component-list"
      onFocusOut={(e) => {
        const to = e.relatedTarget as Nullable<Node>;
        // The button toggles the list itself.
        if (!popup.contains(to) && to !== props.button) props.onClose(false);
      }}
      onKeyDown={(e) => {
        const n = found().length;
        if (e.key === "ArrowDown") setActive((active() + 1) % Math.max(n, 1));
        else if (e.key === "ArrowUp") setActive((active() - 1 + n) % Math.max(n, 1));
        else if (e.key === "Enter") add(active());
        else if (e.key === "Escape") props.onClose(true);
        else return;
        e.preventDefault();
      }}
    >
      <SearchBox
        label={m().inspector.searchComponents}
        clearLabel={m().inspector.clearSearch}
        value={query()}
        onInput={(q) => {
          setQuery(q);
          setActive(0);
        }}
        listbox={{ id: `${id}-list`, active: found().length > 0 ? optionId(active()) : undefined }}
      />
      {/* A press on the list keeps the focus in the search box. */}
      <div
        id={`${id}-list`}
        role="listbox"
        aria-label={m().inspector.addComponentLabel}
        onMouseDown={(e) => e.preventDefault()}
      >
        <For each={groups()}>
          {(group) => {
            const plugin = group.plugin;
            if (plugin === undefined) return <For each={group.choices}>{option}</For>;
            const nameId = `${id}-${plugin}`;
            return (
              // biome-ignore lint/a11y/useSemanticElements: a listbox groups its options in role=group, never a fieldset
              <div role="group" aria-labelledby={nameId}>
                <div id={nameId} class="icicle-add-component-plugin" translate="no">
                  {plugin}
                </div>
                <For each={group.choices}>{option}</For>
              </div>
            );
          }}
        </For>
      </div>
      <Show when={found().length === 0}>
        <p class="icicle-palette-empty">{m().inspector.noMatchingComponents}</p>
      </Show>
    </div>
  );
}
