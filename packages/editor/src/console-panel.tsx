import type { LogLevel, Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, createSignal, For, Show } from "solid-js";
import "./console-panel.css";
import type { ConsoleFrom, ConsoleLog, ConsoleView } from "./console-log.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { locale, m } from "./i18n/i18n.ts";
import { CommandButton, type CommandUi } from "./menu.tsx";
import {
  BrushCleaning,
  Bug,
  ChevronDown,
  ChevronRight,
  ChevronsDownUp,
  CircleX,
  Info,
  Trash2,
  TriangleAlert,
} from "./theme/icons.ts";
import { IconButton } from "./ui/button.tsx";
import { EmptyLine } from "./ui/empty-state.tsx";
import { SearchBox } from "./ui/search-box.tsx";
import { Select } from "./ui/select.tsx";

const icons: Readonly<Record<LogLevel, () => JSX.Element>> = {
  error: () => <CircleX />,
  warn: () => <TriangleAlert />,
  info: () => <Info />,
  debug: () => <Bug />,
};

const levels: readonly LogLevel[] = ["debug", "info", "warn", "error"];

const levelNames: Readonly<Record<LogLevel, (msg: Messages) => string>> = {
  debug: (msg) => msg.console.levelDebug,
  info: (msg) => msg.console.levelInfo,
  warn: (msg) => msg.console.levelWarn,
  error: (msg) => msg.console.levelError,
};

/** The rows of `log` its view lets through, oldest first; a new one scrolls into view. */
export function ConsolePanel(props: { log: ConsoleLog }): JSX.Element {
  const time = createMemo(
    () =>
      new Intl.DateTimeFormat(locale(), {
        hour: "2-digit",
        minute: "2-digit",
        second: "2-digit",
        hourCycle: "h23",
      }),
  );
  const rows = createMemo(() => props.log.rows());
  /** The rows showing their data, by their first entry's seq. */
  const [open, setOpen] = createSignal<ReadonlySet<number>>(new Set());
  const toggle = (seq: number) =>
    setOpen((was) => {
      const next = new Set(was);
      if (!next.delete(seq)) next.add(seq);
      return next;
    });
  let list: Optional<HTMLDivElement>;
  createEffect(
    () => rows().at(-1),
    () => {
      if (list) list.scrollTop = list.scrollHeight;
    },
  );
  return (
    <Show
      when={props.log.entries().length > 0}
      fallback={<EmptyLine>{m().console.empty}</EmptyLine>}
    >
      <Show when={rows().length > 0} fallback={<EmptyLine>{m().console.noMatch}</EmptyLine>}>
        <div class="icicle-console" role="log" aria-label={m().console.logLabel} ref={list}>
          <For each={rows()} keyed={(row) => row.first.seq}>
            {(row) => {
              const entry = () => row().last;
              const shown = () => open().has(row().first.seq);
              const frames = () => {
                const { first, last } = row();
                return first.frame === undefined || last.frame === undefined
                  ? undefined
                  : m().console.frames({ first: first.frame, last: last.frame });
              };
              return (
                <div data-level={entry().level}>
                  <span>
                    <Show when={entry().data !== undefined}>
                      <button
                        type="button"
                        class="icicle-console-data-toggle"
                        aria-expanded={shown() ? "true" : "false"}
                        aria-label={shown() ? m().console.hideData : m().console.showData}
                        title={shown() ? m().console.hideData : m().console.showData}
                        onClick={() => toggle(row().first.seq)}
                      >
                        {shown() ? <ChevronDown /> : <ChevronRight />}
                      </button>
                    </Show>
                  </span>
                  <span>{icons[entry().level]()}</span>
                  <time>{time().format(entry().at)}</time>
                  {/* Another client's App goes by its appId. */}
                  <Show
                    when={entry().app === "edit" || entry().app === "play"}
                    fallback={<span translate="no">{entry().app}</span>}
                  >
                    <span>
                      {entry().app === "edit" ? m().console.appEdit : m().console.appPlay}
                    </span>
                  </Show>
                  <span translate="no">{entry().source}</span>
                  <span translate="no" title={entry().message}>
                    {entry().message}
                  </span>
                  <span>
                    <Show when={row().count > 1}>
                      <span class="icicle-console-repeat" title={frames()}>
                        {m().console.repeated({ count: row().count })}
                      </span>
                    </Show>
                  </span>
                  <Show when={shown() && entry().data !== undefined}>
                    <pre translate="no">{JSON.stringify(entry().data, null, 2)}</pre>
                  </Show>
                </div>
              );
            }}
          </For>
        </div>
      </Show>
    </Show>
  );
}

/** The Console's group header: level toggles, search, From, folding, Clear on Play and Clear. */
export function ConsoleActions(props: { log: ConsoleLog; ui: CommandUi }): JSX.Element {
  const view = () => props.log.view.get();
  const change = (to: Partial<ConsoleView>) => props.log.view.set({ ...view(), ...to });
  const origins = () => props.log.origins();
  return (
    <>
      <For each={levels}>
        {(level) => {
          const count = () => props.log.counts()[level];
          const name = () =>
            m().console.levelToggle({ level: levelNames[level](m()), count: count() });
          return (
            <button
              type="button"
              class="icicle-button icicle-console-level"
              data-variant="ghost"
              data-level={level}
              aria-pressed={view().levels[level] ? "true" : "false"}
              aria-label={name()}
              title={name()}
              onClick={() =>
                change({ levels: { ...view().levels, [level]: !view().levels[level] } })
              }
            >
              {icons[level]()}
              {count() > 999 ? m().console.countCapped : m().console.count({ count: count() })}
            </button>
          );
        }}
      </For>
      <SearchBox
        label={m().console.searchLabel}
        clearLabel={m().console.clearSearch}
        placeholder={m().console.searchPlaceholder}
        value={view().search}
        onInput={(search) => change({ search })}
      />
      <Select
        label={m().console.fromLabel}
        value={view().from}
        onChange={(from) => change({ from: from as ConsoleFrom })}
      >
        <option value="all">{m().console.fromAll}</option>
        <Show when={origins().apps.length > 0}>
          <optgroup label={m().console.fromApps}>
            <For each={origins().apps}>
              {(app) => (
                <option
                  value={`app:${app}`}
                  translate={app === "edit" || app === "play" ? undefined : "no"}
                >
                  {app === "edit"
                    ? m().console.appEdit
                    : app === "play"
                      ? m().console.appPlay
                      : app}
                </option>
              )}
            </For>
          </optgroup>
        </Show>
        <Show when={origins().sources.length > 0}>
          <optgroup label={m().console.fromSources}>
            <For each={origins().sources}>
              {(source) => (
                <option value={`source:${source}`} translate="no">
                  {source}
                </option>
              )}
            </For>
          </optgroup>
        </Show>
      </Select>
      <IconButton
        label={m().console.collapse}
        pressed={view().collapse}
        onClick={() => change({ collapse: !view().collapse })}
      >
        <ChevronsDownUp />
      </IconButton>
      <CommandButton ui={props.ui} id="console.clearOnPlay">
        <BrushCleaning />
      </CommandButton>
      <IconButton label={m().console.clear} onClick={() => props.log.clear()}>
        <Trash2 />
      </IconButton>
    </>
  );
}

/** The status bar's button with the counts of errors and warnings in the Console, which opens it. */
export function ConsoleCounts(props: { log: ConsoleLog; onOpen: () => void }): JSX.Element {
  const counts = () => props.log.counts();
  return (
    <Show when={counts().error > 0 || counts().warn > 0}>
      <button
        type="button"
        class="icicle-console-counts"
        aria-label={m().console.counts({ errors: counts().error, warnings: counts().warn })}
        onClick={props.onOpen}
      >
        <Show when={counts().error > 0}>
          <span data-level="error">
            <CircleX />
            {m().console.count({ count: counts().error })}
          </span>
        </Show>
        <Show when={counts().warn > 0}>
          <span data-level="warn">
            <TriangleAlert />
            {m().console.count({ count: counts().warn })}
          </span>
        </Show>
      </button>
    </Show>
  );
}
