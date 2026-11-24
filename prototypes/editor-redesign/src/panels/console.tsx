import { Bug, CircleX, Info, Trash2, TriangleAlert } from "@lucide/solid";
import type { JSX } from "@solidjs/web";
import { createEffect, For, Show } from "solid-js";
import { m } from "../i18n.ts";
import { type Level, logFilter, logs, setLogFilter, setLogs } from "../state.ts";
import { IconButton, Select } from "../ui.tsx";

const levelIcon: Record<Level, () => JSX.Element> = {
  error: () => <CircleX size={14} />,
  warn: () => <TriangleAlert size={14} />,
  info: () => <Info size={14} />,
  debug: () => <Bug size={14} />,
};
const time = new Intl.DateTimeFormat("en-US", { hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false });

export function ConsolePanel(): JSX.Element {
  const shown = () =>
    logs().filter((l) => logFilter() === "all" || l.level === "error" || (logFilter() === "warn" && l.level === "warn"));
  let list: HTMLElement | undefined;
  // Follow the tail: new messages scroll into view.
  createEffect(
    () => shown().length,
    () => {
      list?.closest(".panel-body")?.scrollTo({ top: list.scrollHeight });
    },
  );
  return (
    <Show when={shown().length} fallback={<div class="empty-line">{m().console.empty}</div>}>
      <div class="console" role="log" aria-label={m().console.logLabel} ref={(el: HTMLElement) => (list = el)}>
        <For each={shown()}>
          {(l) => (
            <div class={`log lv-${l.level}`}>
              <span class="log-icon">{levelIcon[l.level]()}</span>
              <span class="log-time">{time.format(l.at)}</span>
              <span class={`log-app ${l.app ? "" : "none"}`}>
                {l.app === "play" ? m().console.appPlay : l.app === "edit" ? m().console.appEdit : ""}
              </span>
              <span class="log-src" translate="no">
                {l.source}
              </span>
              <span class="log-msg" translate="no" title={l.message}>
                {l.message}
              </span>
            </div>
          )}
        </For>
      </div>
    </Show>
  );
}

export function ConsoleActions(): JSX.Element {
  return (
    <>
      <Select
        label={m().console.levelFilter}
        value={logFilter()}
        onChange={(v) => setLogFilter(v as "all" | "warn" | "error")}
        options={[
          { value: "all", label: m().console.levelAll },
          { value: "warn", label: m().console.levelWarn },
          { value: "error", label: m().console.levelError },
        ]}
      />
      <IconButton label={m().console.clear} onClick={() => setLogs([])}>
        <Trash2 size={16} />
      </IconButton>
    </>
  );
}
