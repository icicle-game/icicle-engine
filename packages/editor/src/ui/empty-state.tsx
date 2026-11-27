import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { Show } from "solid-js";
import "./empty-state.css";

/** What a Panel shows with nothing in it: centred icon, title, an optional hint and one action. */
export function EmptyState(props: {
  icon: JSX.Element;
  title: string;
  hint?: Optional<string>;
  /** At most one default Button. */
  children?: JSX.Element;
}): JSX.Element {
  return (
    <div class="icicle-empty">
      {props.icon}
      <p class="icicle-empty-title">{props.title}</p>
      <Show when={props.hint}>
        <p>{props.hint}</p>
      </Show>
      {props.children}
    </div>
  );
}

/** One muted line, for a list with nothing to show: no search results, no messages. */
export function EmptyLine(props: { children: JSX.Element }): JSX.Element {
  return <p class="icicle-empty-line">{props.children}</p>;
}
