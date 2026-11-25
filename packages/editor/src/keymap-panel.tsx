import type { JSX } from "@solidjs/web";
import { createMemo, createSignal, For, onSettled, Show } from "solid-js";
import "./keymap-panel.css";
import { type CommandId, type EditorCommand, menus } from "./editor-commands.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { locale, m } from "./i18n/i18n.ts";
import {
  bindable,
  chordOf,
  clashes,
  formatChord,
  type KeyScope,
  type UserKeymap,
} from "./keymap.ts";
import { panelShowTitles } from "./layout.ts";
import type { CommandUi } from "./menu.tsx";
import type { State } from "./state.ts";
import { Plus, X } from "./theme/icons.ts";
import { Banner } from "./ui/banner.tsx";
import { Button, IconButton } from "./ui/button.tsx";
import { SearchBox } from "./ui/search-box.tsx";

const scopeText = (scope: KeyScope, msg: Messages) =>
  scope === "global"
    ? msg.keymap.scopeGlobal
    : scope === "editor"
      ? msg.keymap.scopeEditor
      : msg.keymap.scopePanels({ panels: scope.map((p) => panelShowTitles[p](msg)) });

/** The Keyboard Shortcuts group header: Reset All, which asks in the panel first. */
export function KeymapActions(props: { confirming: State<boolean> }): JSX.Element {
  return (
    <Button variant="ghost" onClick={() => props.confirming.set(true)}>
      {m().keymap.resetAll}
    </Button>
  );
}

/**
 * The Keyboard Shortcuts panel: every visible command with its chords, which the user removes,
 * records more of, or resets, each change written to keymap.toml. A chord bound in an overlapping
 * scope asks first; a command that works anywhere refuses a chord that would type text.
 */
export function KeymapPanel(props: {
  ui: CommandUi;
  keymap: UserKeymap;
  /** Whether Reset All waits on the user's answer. */
  confirming: State<boolean>;
}): JSX.Element {
  const [query, setQuery] = createSignal("");
  const [recording, setRecording] = createSignal<CommandId>();
  /** The command that refused the chord last recorded for it. */
  const [refused, setRefused] = createSignal<CommandId>();
  const [clash, setClash] = createSignal<{
    id: CommandId;
    chord: string;
    others: EditorCommand[];
  }>();
  const chords = (id: CommandId) => props.ui.commands.chords(id);
  const shown = (chord: string) => formatChord(chord, props.ui.mac, m());
  const shownCommands = createMemo(() => {
    const msg = m();
    const lower = (text: string) => text.toLocaleLowerCase(locale());
    const words = lower(query()).split(/\s+/).filter(Boolean);
    return props.ui.commands.list.filter((c) => {
      if (!(c.visible?.() ?? true)) return false;
      const menu = menus.find((menu) => menu.items.includes(c.id))?.title(msg) ?? "";
      const keys = chords(c.id);
      const text = lower([menu, c.title(msg), c.id, ...keys, ...keys.map(shown)].join(" "));
      return words.every((w) => text.includes(w));
    });
  });
  /** Adds `chord` to the command, and takes it from `others`. */
  const bind = (id: CommandId, chord: string, others: readonly EditorCommand[] = []) => {
    setClash(undefined);
    void props.keymap.set({
      [id]: [...chords(id), chord],
      ...Object.fromEntries(others.map((o) => [o.id, chords(o.id).filter((k) => k !== chord)])),
    });
  };
  const recorded = (c: EditorCommand, chord: string) => {
    if (!bindable(chord, c.scope ?? "editor")) {
      setRefused(c.id);
      return;
    }
    setRecording(undefined);
    if (chords(c.id).includes(chord)) return;
    const others = clashes(
      props.ui.commands.list,
      props.ui.mac,
      props.keymap.overrides.get(),
      c.id,
      chord,
    );
    if (others.length > 0) setClash({ id: c.id, chord, others });
    else bind(c.id, chord);
  };
  return (
    <div class="icicle-keymap">
      <Show when={props.confirming.get()}>
        <Banner
          tone="warning"
          role="alertdialog"
          actions={
            <>
              <Button
                variant="danger"
                onClick={() => {
                  props.confirming.set(false);
                  void props.keymap.resetAll();
                }}
              >
                {m().keymap.reset}
              </Button>
              <Button onClick={() => props.confirming.set(false)}>{m().keymap.cancel}</Button>
            </>
          }
        >
          {m().keymap.resetAllConfirm}
        </Banner>
      </Show>
      <SearchBox
        label={m().keymap.search}
        clearLabel={m().keymap.clearSearch}
        placeholder={m().keymap.search}
        value={query()}
        onInput={setQuery}
      />
      <ul>
        <For each={shownCommands()}>
          {(c) => {
            const id = c.id;
            let row!: HTMLLIElement;
            const focusAdd = () =>
              row.querySelector<HTMLElement>(":scope > .icicle-button[data-icon]")?.focus();
            const title = () => c.title(m());
            const changed = () => props.keymap.overrides.get()[id] !== undefined;
            const stop = () => {
              setRecording(undefined);
              focusAdd();
            };
            return (
              <li ref={row} data-command={id}>
                <div class="icicle-keymap-title">
                  <span>{title()}</span>
                  <span class="icicle-keymap-scope">{scopeText(c.scope ?? "editor", m())}</span>
                  <Show when={id === "edit.undo" || id === "edit.redo"}>
                    <span class="icicle-keymap-scope">{m().keymap.followsFocus}</span>
                  </Show>
                </div>
                <Show
                  when={recording() === id}
                  fallback={
                    <div class="icicle-keymap-chips">
                      <For each={chords(id)} fallback={<span>{m().keymap.none}</span>}>
                        {(chord) => (
                          <span class="icicle-keymap-chip">
                            <kbd translate="no">{shown(chord)}</kbd>
                            <IconButton
                              label={m().keymap.remove({ chord: shown(chord) })}
                              onClick={() =>
                                void props.keymap.set({
                                  [id]: chords(id).filter((k) => k !== chord),
                                })
                              }
                            >
                              <X />
                            </IconButton>
                          </span>
                        )}
                      </For>
                    </div>
                  }
                >
                  <Recorder
                    onChord={(e) => {
                      if (e.key === "Escape") return stop();
                      const chord = chordOf(e, props.ui.mac);
                      if (chord === undefined) return;
                      recorded(c, chord);
                      if (recording() !== id) focusAdd();
                    }}
                    onLeave={() => setRecording(undefined)}
                  />
                </Show>
                <IconButton
                  label={m().keymap.add({ title: title() })}
                  onClick={() => {
                    setClash(undefined);
                    setRefused(undefined);
                    setRecording(id);
                  }}
                >
                  <Plus />
                </IconButton>
                <span class="icicle-keymap-reset">
                  <Show when={changed()}>
                    <span class="icicle-keymap-modified">{m().keymap.modified}</span>
                    <Button
                      variant="ghost"
                      onClick={() => void props.keymap.set({ [id]: undefined })}
                    >
                      {m().keymap.reset}
                    </Button>
                  </Show>
                </span>
                <Show when={refused() === id && recording() === id}>
                  <p class="icicle-keymap-note" role="alert">
                    {m().keymap.needsModifier}
                  </p>
                </Show>
                <Show when={clash()?.id === id && clash()}>
                  {(found) => (
                    <Banner
                      tone="warning"
                      role="alertdialog"
                      actions={
                        <>
                          <Button onClick={() => bind(id, found().chord)}>
                            {m().keymap.bindAnyway}
                          </Button>
                          <Button onClick={() => bind(id, found().chord, found().others)}>
                            {m().keymap.rebind}
                          </Button>
                          <Button variant="ghost" onClick={() => setClash(undefined)}>
                            {m().keymap.cancel}
                          </Button>
                        </>
                      }
                    >
                      <div>
                        {m().keymap.conflict({
                          chord: shown(found().chord),
                          titles: found().others.map((o) =>
                            m().keymap.clashWith({
                              title: o.title(m()),
                              scope: scopeText(o.scope ?? "editor", m()),
                            }),
                          ),
                        })}
                      </div>
                      <div>{m().keymap.shadowed}</div>
                    </Banner>
                  )}
                </Show>
              </li>
            );
          }}
        </For>
      </ul>
    </div>
  );
}

/**
 * Where a chord is recorded: it takes the focus as it shows, and each key pressed there, which
 * runs no command. Leaving it cancels.
 */
function Recorder(props: { onChord: (e: KeyboardEvent) => void; onLeave: () => void }) {
  let box!: HTMLDivElement;
  onSettled(() => {
    // Ahead of the Editor's keymap on the document, which skips a key press handled already.
    box.addEventListener("keydown", (e) => {
      e.preventDefault();
      e.stopPropagation();
      props.onChord(e);
    });
    box.focus();
  });
  return (
    <div ref={box} class="icicle-keymap-recorder" tabindex="0" onFocusOut={props.onLeave}>
      {m().keymap.recording}
    </div>
  );
}
