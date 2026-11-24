import "./menu.css";
import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, createSignal, For, onSettled, Show } from "solid-js";
import { filterCommands } from "./editor-commands.ts";
import { locale, m } from "./i18n/i18n.ts";
import { chordsOf, formatChord } from "./keymap.ts";
import type { CommandUi } from "./menu.tsx";

const optionId = (i: number) => `icicle-palette-${i}`;

/**
 * The Command Palette: every visible command whose menu, title or id holds each word typed, with
 * its shortcut, the disabled ones greyed out. ↑ and ↓ pick one, Enter runs it; Esc closes it and so
 * does the focus leaving it. Running a command first gives the focus back to where it was.
 */
export function CommandPalette(props: { ui: CommandUi; onClose: () => void }): JSX.Element {
  let dialog!: HTMLDivElement;
  let input!: HTMLInputElement;
  let before: HTMLElement | undefined;
  const [query, setQuery] = createSignal("");
  const [active, setActive] = createSignal(0);
  const found = createMemo(() => filterCommands(props.ui.commands.list, query(), m(), locale()));
  const close = (back: boolean) => {
    props.onClose();
    if (back && before?.isConnected) before.focus();
  };
  const run = (i: number) => {
    const command = found()[i]?.command;
    if (!command || !(command.enabled?.() ?? true)) return;
    close(true);
    props.ui.commands.execute(command.id);
  };
  createEffect(active, (i) => {
    dialog.querySelector(`#${optionId(i)}`)?.scrollIntoView?.({ block: "nearest" });
  });
  onSettled(() => {
    before = (input.ownerDocument.activeElement as HTMLElement | null) ?? undefined;
    input.focus();
  });
  return (
    <div
      ref={dialog}
      role="dialog"
      aria-modal="true"
      aria-label={m().shell.paletteLabel}
      class="icicle-palette"
      onFocusOut={(e) => {
        if (!dialog.contains(e.relatedTarget as Node | null)) close(false);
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
        placeholder={m().shell.palettePlaceholder}
        onInput={(e) => {
          setQuery(e.currentTarget.value);
          setActive(0);
        }}
        onKeyDown={(e) => {
          const n = found().length;
          if (e.key === "ArrowDown") setActive((active() + 1) % Math.max(n, 1));
          else if (e.key === "ArrowUp") setActive((active() - 1 + n) % Math.max(n, 1));
          else if (e.key === "Enter") run(active());
          else if (e.key === "Escape") close(true);
          else return;
          e.preventDefault();
        }}
      />
      {/* A press on the list keeps the focus in the input. */}
      <div
        id="icicle-palette-list"
        role="listbox"
        aria-label={m().shell.paletteLabel}
        onMouseDown={(e) => e.preventDefault()}
      >
        <For each={found()}>
          {(item, i) => {
            const chord = () => chordsOf(item.command, props.ui.mac)[0];
            return (
              <button
                type="button"
                tabindex={-1}
                id={optionId(i())}
                role="option"
                class="icicle-palette-option"
                aria-selected={i() === active() ? "true" : "false"}
                aria-disabled={(item.command.enabled?.() ?? true) ? undefined : "true"}
                onClick={() => run(i())}
              >
                <span>{item.label}</span>
                <span class="icicle-menu-keys" translate="no">
                  {chord() && formatChord(chord() as string, props.ui.mac, m())}
                </span>
              </button>
            );
          }}
        </For>
      </div>
      <Show when={found().length === 0}>
        <p class="icicle-palette-empty">{m().shell.paletteEmpty}</p>
      </Show>
    </div>
  );
}
