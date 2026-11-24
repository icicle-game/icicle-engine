import type { JSX } from "@solidjs/web";
import "./button.css";

interface Common {
  /** Still focusable, so a tooltip can say why; a click does nothing. */
  disabled?: boolean | undefined;
  /** `lg` only in the toolbar. */
  size?: "lg" | undefined;
  onClick?: (() => void) | undefined;
}

export function Button(
  props: Common & {
    variant?: "default" | "primary" | "ghost" | "danger" | undefined;
    title?: string | undefined;
    children: JSX.Element;
  },
): JSX.Element {
  return (
    <button
      type="button"
      class="icicle-button"
      data-variant={props.variant ?? "default"}
      data-size={props.size}
      title={props.title}
      aria-disabled={props.disabled ? "true" : undefined}
      onClick={() => {
        if (!props.disabled) props.onClick?.();
      }}
    >
      {props.children}
    </button>
  );
}

/** A button showing an icon alone; `label` names it and is its tooltip. */
export function IconButton(
  props: Common & {
    label: string;
    /** For a toggle: whether it is on. */
    pressed?: boolean | undefined;
    children: JSX.Element;
  },
): JSX.Element {
  return (
    <button
      type="button"
      class="icicle-button"
      data-variant="ghost"
      data-icon
      data-size={props.size}
      aria-label={props.label}
      title={props.label}
      aria-pressed={props.pressed === undefined ? undefined : props.pressed ? "true" : "false"}
      aria-disabled={props.disabled ? "true" : undefined}
      onClick={() => {
        if (!props.disabled) props.onClick?.();
      }}
    >
      {props.children}
    </button>
  );
}
