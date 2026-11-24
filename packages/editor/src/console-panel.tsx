import type { LogLevel } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, For, Show } from "solid-js";
import "./console-panel.css";
import type { ConsoleLog, LevelFilter } from "./console-log.ts";
import { locale, m } from "./i18n/i18n.ts";
import { CircleX, Info, Trash2, TriangleAlert } from "./theme/icons.ts";
import { IconButton } from "./ui/button.tsx";
import { EmptyLine } from "./ui/empty-state.tsx";
import { Select } from "./ui/select.tsx";

const icons: Readonly<Record<LogLevel, () => JSX.Element>> = {
  error: () => <CircleX />,
  warn: () => <TriangleAlert />,
  info: () => <Info />,
  debug: () => undefined,
};

/** The messages of `log` the level filter lets through, oldest first; a new one scrolls into view. */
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
  let list: HTMLDivElement | undefined;
  createEffect(
    () => props.log.shown().at(-1),
    () => {
      if (list) list.scrollTop = list.scrollHeight;
    },
  );
  return (
    <Show when={props.log.shown().length > 0} fallback={<EmptyLine>{m().console.empty}</EmptyLine>}>
      <div class="icicle-console" role="log" aria-label={m().console.logLabel} ref={list}>
        <For each={props.log.shown()}>
          {(entry) => (
            <div data-level={entry.level}>
              <span>{icons[entry.level]()}</span>
              <time>{time().format(entry.at)}</time>
              {/* Another client's App goes by its appId. */}
              <Show
                when={entry.app === "edit" || entry.app === "play"}
                fallback={<span translate="no">{entry.app}</span>}
              >
                <span>{entry.app === "edit" ? m().console.appEdit : m().console.appPlay}</span>
              </Show>
              <span translate="no">{entry.source}</span>
              <span translate="no" title={entry.message}>
                {entry.message}
              </span>
            </div>
          )}
        </For>
      </div>
    </Show>
  );
}

/** The Console's group header: the level filter and Clear. */
export function ConsoleActions(props: { log: ConsoleLog }): JSX.Element {
  return (
    <>
      <Select
        label={m().console.levelFilterLabel}
        value={props.log.filter.get()}
        onChange={(value) => props.log.filter.set(value as LevelFilter)}
      >
        <option value="all">{m().console.levelAll}</option>
        <option value="warn">{m().console.levelWarn}</option>
        <option value="error">{m().console.levelError}</option>
      </Select>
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
