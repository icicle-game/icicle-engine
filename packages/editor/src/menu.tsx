/**
 * What the Editor Commands show as: the menu bar, context menus and buttons. Each runs its command
 * through `execute`, like a key chord or the Command Palette.
 */
import type { Nullable, Optional } from "@icicle-engine/core/protocol-client";
import "./menu.css";
import type { JSX } from "@solidjs/web";
import { createMemo, createSignal, For, onSettled, Show } from "solid-js";
import { type CommandId, type EditorCommands, type MenuItemId, menus } from "./editor-commands.ts";
import { m } from "./i18n/i18n.ts";
import { ariaChord, formatChord } from "./keymap.ts";
import { Check } from "./theme/icons.ts";

/** The commands, and whether chords show as on macOS. */
export interface CommandUi {
  readonly commands: EditorCommands;
  readonly mac: boolean;
}

/** An item of a context menu that runs something other than a command. */
export interface MenuAction {
  readonly label: string;
  /** True by default. A disabled action shows greyed out and does not run. */
  readonly enabled?: boolean;
  readonly run: () => void;
}

/** A command's id, `"-"` for a separator, or an action. */
type Item = MenuItemId | MenuAction;

/** The visible items of `items`, with a separator only ever between two of them. */
function shownItems(ui: CommandUi, items: readonly Item[]): Item[] {
  const out: Item[] = [];
  for (const id of items) {
    if (typeof id !== "string") out.push(id);
    else if (id !== "-") {
      if (ui.commands.get(id).visible?.() ?? true) out.push(id);
    } else if (out.length > 0 && out.at(-1) !== "-") out.push(id);
  }
  if (out.at(-1) === "-") out.pop();
  return out;
}

/** The command's first chord on the platform, as shown and as `aria-keyshortcuts` writes it. */
function shortcut(ui: CommandUi, id: CommandId): Optional<{ shown: string; aria: string }> {
  const chord = ui.commands.chords(id)[0];
  return chord === undefined
    ? undefined
    : { shown: formatChord(chord, ui.mac, m()), aria: ariaChord(chord, ui.mac) };
}

function MenuItem(props: {
  ui: CommandUi;
  id: CommandId;
  onRun: (id: CommandId) => void;
}): JSX.Element {
  const command = () => props.ui.commands.get(props.id);
  const enabled = () => command().enabled?.() ?? true;
  const checked = () => command().checked?.();
  const keys = () => shortcut(props.ui, props.id);
  return (
    // biome-ignore lint/a11y/useAriaPropsSupportedByRole: the role is menuitemcheckbox or menuitemradio whenever aria-checked is set
    <button
      type="button"
      role={
        checked() === undefined
          ? "menuitem"
          : command().radio
            ? "menuitemradio"
            : "menuitemcheckbox"
      }
      class="icicle-menu-item"
      tabindex={-1}
      data-command={props.id}
      aria-label={command().title(m())}
      title={(enabled() ? undefined : command().disabledReason?.(m())) ?? command().hint?.(m())}
      aria-checked={checked() === undefined ? undefined : checked() ? "true" : "false"}
      aria-disabled={enabled() ? undefined : "true"}
      aria-keyshortcuts={keys()?.aria}
      onClick={() => {
        if (enabled()) props.onRun(props.id);
      }}
    >
      <span class="icicle-menu-check">
        <Show when={checked()}>
          <Check />
        </Show>
      </span>
      <span class="icicle-menu-title">{command().title(m())}</span>
      <span class="icicle-menu-keys" translate="no">
        {keys()?.shown}
      </span>
    </button>
  );
}

function ActionItem(props: { action: MenuAction; onRun: (item: Item) => void }): JSX.Element {
  return (
    <button
      type="button"
      role="menuitem"
      class="icicle-menu-item"
      tabindex={-1}
      aria-disabled={props.action.enabled === false ? "true" : undefined}
      onClick={() => props.onRun(props.action)}
    >
      <span class="icicle-menu-check" />
      <span class="icicle-menu-title">{props.action.label}</span>
    </button>
  );
}

/**
 * A menu of commands at a point of the window, with the focus on its first item: ↑ and ↓ move
 * between items, Enter or Space runs one, Esc closes it to give the focus back, and it closes
 * when the focus leaves it. ← and → go to the menu beside it, if it has one.
 */
function MenuList(props: {
  ui: CommandUi;
  items: readonly Item[];
  label: string;
  at: { readonly x: number; readonly y: number };
  onRun: (item: Item) => void;
  /** With `back`, the focus goes back to where it was before the menu opened. */
  onClose: (back: boolean) => void;
  onSide?: Optional<(step: 1 | -1) => void>;
}): JSX.Element {
  let menu!: HTMLDivElement;
  const entries = () => [...menu.querySelectorAll<HTMLElement>("[role^=menuitem]")];
  const run = (item: Item) => {
    if (
      typeof item === "string"
        ? (props.ui.commands.get(item as CommandId).enabled?.() ?? true)
        : item.enabled !== false
    )
      props.onRun(item);
  };
  onSettled(() => {
    // Kept inside the window, flipped above its point where there is no room below it.
    const box = menu.getBoundingClientRect();
    const { clientWidth, clientHeight } = menu.ownerDocument.documentElement;
    if (box.right > clientWidth) menu.style.left = `${Math.max(0, clientWidth - box.width)}px`;
    if (box.bottom > clientHeight) menu.style.top = `${Math.max(0, box.top - box.height)}px`;
    entries()[0]?.focus();
  });
  return (
    <div
      ref={menu}
      role="menu"
      class="icicle-menu"
      aria-label={props.label}
      style={{ left: `${props.at.x}px`, top: `${props.at.y}px` }}
      onKeyDown={(e) => {
        const all = entries();
        const i = all.indexOf(e.target as HTMLElement);
        const to = (j: number) => all[(j + all.length) % all.length]?.focus();
        const item = shownItems(props.ui, props.items).filter((it) => it !== "-")[i];
        if (e.key === "ArrowDown") to(i + 1);
        else if (e.key === "ArrowUp") to(i - 1);
        else if (e.key === "Home") to(0);
        else if (e.key === "End") to(-1);
        else if ((e.key === "Enter" || e.key === " ") && item !== undefined) run(item);
        else if (e.key === "Escape") props.onClose(true);
        else if ((e.key === "ArrowLeft" || e.key === "ArrowRight") && props.onSide)
          props.onSide(e.key === "ArrowRight" ? 1 : -1);
        else return;
        e.preventDefault();
      }}
      onFocusOut={(e) => {
        if (!menu.contains(e.relatedTarget as Nullable<Node>)) props.onClose(false);
      }}
    >
      <For each={shownItems(props.ui, props.items)} keyed={false}>
        {(item) => (
          <Show when={item() !== "-"} fallback={<hr class="icicle-menu-separator" />}>
            {typeof item() === "string" ? (
              <MenuItem ui={props.ui} id={item() as CommandId} onRun={run} />
            ) : (
              <ActionItem action={item() as MenuAction} onRun={run} />
            )}
          </Show>
        )}
      </For>
    </div>
  );
}

/**
 * The menu bar: File, Edit, View, Run and Help, each left out while it has no visible command.
 * ← and → move between menus, ↓, Enter or Space opens one. Running an item, or Esc on the bar,
 * gives the focus back to where it was before the menu bar, so a panel's command acts on that panel.
 */
export function MenuBar(props: { ui: CommandUi }): JSX.Element {
  let bar!: HTMLDivElement;
  let before: Optional<HTMLElement>;
  const [open, setOpen] = createSignal<string>();
  const shown = createMemo(() =>
    menus.filter((menu) => shownItems(props.ui, menu.items).length > 0),
  );
  const tops = () => [...bar.querySelectorAll<HTMLElement>(":scope > [aria-haspopup]")];
  /** The top item `step` along from the menu `id`'s, round the ends. */
  const beside = (id: string, step: number) => {
    const list = shown();
    const i = list.findIndex((menu) => menu.id === id);
    const n = list.length;
    return { menu: list[(i + step + n) % n], top: tops()[(i + step + n) % n] };
  };
  const giveBack = () => {
    if (before?.isConnected) before.focus();
    else (bar.ownerDocument.activeElement as Nullable<HTMLElement>)?.blur();
    before = undefined;
  };
  return (
    <div
      ref={bar}
      role="menubar"
      class="icicle-menubar"
      aria-label={m().shell.menuBarLabel}
      onFocusIn={(e) => {
        const from = e.relatedTarget as Nullable<HTMLElement>;
        if (!bar.contains(from)) before = from ?? undefined;
      }}
    >
      <For each={shown()}>
        {(menu, index) => {
          let top!: HTMLButtonElement;
          const id = () => menu.id;
          const below = () => {
            const box = top.getBoundingClientRect();
            return { x: box.left, y: box.bottom };
          };
          return (
            <>
              <button
                ref={top}
                type="button"
                role="menuitem"
                class="icicle-menubar-item"
                aria-haspopup="menu"
                aria-expanded={open() === id() ? "true" : "false"}
                tabindex={index() === 0 ? 0 : -1}
                // The focus stays in an open menu, which the click then closes.
                onMouseDown={(e) => e.preventDefault()}
                onClick={() => setOpen(open() === id() ? undefined : id())}
                onPointerEnter={() => {
                  if (open() !== undefined) setOpen(id());
                }}
                onKeyDown={(e) => {
                  if (e.key === "ArrowRight" || e.key === "ArrowLeft")
                    beside(id(), e.key === "ArrowRight" ? 1 : -1).top?.focus();
                  else if (e.key === "ArrowDown") setOpen(id());
                  else if (e.key === "Escape") giveBack();
                  else return;
                  e.preventDefault();
                }}
              >
                {menu.title(m())}
              </button>
              <Show when={open() === id()}>
                <MenuList
                  ui={props.ui}
                  items={menu.items}
                  label={menu.title(m())}
                  at={below()}
                  onRun={(command) => {
                    setOpen(undefined);
                    giveBack();
                    props.ui.commands.execute(command as CommandId);
                  }}
                  onClose={(back) => {
                    setOpen(undefined);
                    if (back) top.focus();
                  }}
                  onSide={(step) => {
                    const next = beside(id(), step);
                    // Leaving this menu closes it; the next one opens after.
                    next.top?.focus();
                    setOpen(next.menu?.id);
                  }}
                />
              </Show>
            </>
          );
        }}
      </For>
    </div>
  );
}

/** Where a context menu opens, its items, and what has the focus once it closes. */
export interface MenuAt {
  readonly items: readonly Item[];
  readonly x: number;
  readonly y: number;
  readonly back?: Optional<HTMLElement>;
}

/** A context menu while `at` says where; `onClose` must clear `at`. */
export function ContextMenu(props: {
  ui: CommandUi;
  label: string;
  at: Optional<MenuAt>;
  onClose: () => void;
}): JSX.Element {
  return (
    <Show when={props.at}>
      {(at) => (
        <MenuList
          ui={props.ui}
          items={at().items}
          label={props.label}
          at={at()}
          onRun={(item) => {
            const back = at().back;
            props.onClose();
            back?.focus();
            if (typeof item === "string") props.ui.commands.execute(item as CommandId);
            else item.run();
          }}
          onClose={(giveBack) => {
            const back = at().back;
            props.onClose();
            if (giveBack) back?.focus();
          }}
        />
      )}
    </Show>
  );
}

/**
 * A button running a command, shown while it is visible: named by its title, its tooltip with
 * its shortcut, pressed while it is checked and busy while what it started is under way.
 */
export function CommandButton(props: {
  ui: CommandUi;
  id: CommandId;
  children: JSX.Element;
}): JSX.Element {
  const command = () => props.ui.commands.get(props.id);
  const enabled = () => command().enabled?.() ?? true;
  const checked = () => command().checked?.();
  const keys = () => shortcut(props.ui, props.id);
  const title = () => command().title(m());
  const hint = () => {
    const shown = keys()?.shown;
    const hint = shown ? m().shell.commandHint({ title: title(), keys: shown }) : title();
    const reason = enabled() ? undefined : command().disabledReason?.(m());
    return reason ? m().shell.disabledHint({ hint, reason }) : hint;
  };
  return (
    <Show when={command().visible?.() ?? true}>
      <button
        type="button"
        class="icicle-button"
        data-variant="ghost"
        data-icon
        data-command={props.id}
        aria-label={title()}
        title={hint()}
        aria-keyshortcuts={keys()?.aria}
        aria-pressed={checked() === undefined ? undefined : checked() ? "true" : "false"}
        aria-busy={command().busy?.() ? "true" : undefined}
        aria-disabled={enabled() ? undefined : "true"}
        onClick={() => props.ui.commands.execute(props.id)}
      >
        {props.children}
      </button>
    </Show>
  );
}
