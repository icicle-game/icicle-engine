import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { Show } from "solid-js";
import { CircleCheck, CircleX, TriangleAlert } from "../theme/icons.ts";
import "./banner.css";

const icons = { error: CircleX, warning: TriangleAlert, success: CircleCheck };

/**
 * A message across a Panel or the window, with its icon and its actions: an error is an alert, a
 * question waiting on the user an alert dialog.
 */
export function Banner(props: {
  tone: "error" | "warning" | "success";
  children: JSX.Element;
  actions?: JSX.Element;
  role?: Optional<"alert" | "alertdialog" | "status">;
}): JSX.Element {
  const Icon = icons[props.tone];
  return (
    <div
      class="icicle-banner"
      data-tone={props.tone}
      role={props.role ?? (props.tone === "error" ? "alert" : "status")}
    >
      <Icon />
      <div class="icicle-banner-text">{props.children}</div>
      <Show when={props.actions}>
        <div class="icicle-banner-actions">{props.actions}</div>
      </Show>
    </div>
  );
}
