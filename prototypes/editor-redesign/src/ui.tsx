// PROTOTYPE: the decided controls, native elements where possible.
import { Check, ChevronDown, Search, X } from "@lucide/solid";
import type { JSX } from "@solidjs/web";
import { createSignal, For, Show } from "solid-js";

export function IconButton(props: {
  label: string;
  onClick?: () => void;
  pressed?: boolean;
  disabled?: boolean;
  size?: "md" | "lg";
  class?: string;
  children: JSX.Element;
}): JSX.Element {
  return (
    <button
      type="button"
      class={`icon-btn ${props.size === "lg" ? "lg" : ""} ${props.class ?? ""}`}
      aria-label={props.label}
      title={props.label}
      aria-pressed={props.pressed === undefined ? undefined : (String(props.pressed) as "true")}
      aria-disabled={props.disabled ? "true" : undefined}
      onClick={() => !props.disabled && props.onClick?.()}
    >
      {props.children}
    </button>
  );
}

const fmt = (n: number) => String(Math.round(n * 1000) / 1000);

/** Number field: drag the label (or the axis letter) to scrub, click to type. */
export function NumberField(props: {
  value: number;
  onChange: (v: number) => void;
  step?: number;
  axis?: "x" | "y" | "z" | "w";
  id?: string;
  label?: string;
}): JSX.Element {
  const [editing, setEditing] = createSignal(false);
  return (
    <div class={`num ${props.axis ? "has-axis" : ""}`}>
      <Show when={props.axis}>
        <span
          class={`axis axis-${props.axis}`}
          translate="no"
          onPointerDown={(e) => scrub(e, props.value, props.step ?? 0.1, props.onChange)}
        >
          {props.axis?.toUpperCase()}
        </span>
      </Show>
      <input
        id={props.id}
        type="text"
        inputmode="decimal"
        spellcheck={false}
        translate="no"
        aria-label={props.label}
        value={editing() ? String(props.value) : fmt(props.value)}
        onFocus={(e) => {
          setEditing(true);
          e.currentTarget.select();
        }}
        onBlur={(e) => {
          setEditing(false);
          const n = Number(e.currentTarget.value.trim());
          if (e.currentTarget.value.trim() !== "" && Number.isFinite(n)) props.onChange(n);
        }}
        onKeyDown={(e) => {
          if (e.key === "Enter") e.currentTarget.blur();
        }}
      />
    </div>
  );
}

/** Pointer-drag scrubbing: 3px dead zone, Shift for x0.1, Ctrl snaps to the step. */
export function scrub(e: PointerEvent, start: number, step: number, set: (v: number) => void): void {
  const x0 = e.clientX;
  let dragging = false;
  const move = (ev: PointerEvent) => {
    const dx = ev.clientX - x0;
    if (!dragging && Math.abs(dx) < 3) return;
    dragging = true;
    document.body.classList.add("scrubbing");
    let v = start + dx * step * (ev.shiftKey ? 0.1 : 1);
    if (ev.ctrlKey || ev.metaKey) v = Math.round(v / step) * step;
    set(Math.round(v * 1000) / 1000);
  };
  const up = () => {
    document.body.classList.remove("scrubbing");
    window.removeEventListener("pointermove", move);
    window.removeEventListener("pointerup", up);
  };
  window.addEventListener("pointermove", move);
  window.addEventListener("pointerup", up);
}

export function Checkbox(props: { checked: boolean; onChange: (v: boolean) => void; id?: string }): JSX.Element {
  return (
    <span class="check-wrap">
      <input
        id={props.id}
        type="checkbox"
        class="check"
        checked={props.checked}
        onChange={(e) => props.onChange(e.currentTarget.checked)}
      />
      <Check class="check-mark" size={12} strokeWidth={3} />
    </span>
  );
}

export function Select(props: {
  value: string;
  options: readonly { value: string; label: string; data?: boolean }[];
  onChange: (v: string) => void;
  id?: string;
  label?: string;
}): JSX.Element {
  return (
    <span class="select-wrap">
      <select
        id={props.id}
        class="select"
        aria-label={props.label}
        onChange={(e) => props.onChange(e.currentTarget.value)}
      >
        <For each={props.options}>
          {(o) => (
            <option value={o.value} selected={o.value === props.value} translate={o.data ? "no" : undefined}>
              {o.label}
            </option>
          )}
        </For>
      </select>
      <ChevronDown class="select-chevron" size={14} />
    </span>
  );
}

export function SearchBox(props: { placeholder: string; value: string; onInput: (v: string) => void }): JSX.Element {
  return (
    <div class="search">
      <Search size={14} class="search-icon" />
      <input
        type="search"
        placeholder={props.placeholder}
        aria-label={props.placeholder}
        value={props.value}
        onInput={(e) => props.onInput(e.currentTarget.value)}
        onKeyDown={(e) => e.key === "Escape" && props.onInput("")}
      />
      <Show when={props.value}>
        <button type="button" class="search-clear" aria-label={props.placeholder} onClick={() => props.onInput("")}>
          <X size={14} />
        </button>
      </Show>
    </div>
  );
}

export function EmptyState(props: { icon: JSX.Element; title: string; hint?: string }): JSX.Element {
  return (
    <div class="empty">
      <div class="empty-icon">{props.icon}</div>
      <div class="empty-title">{props.title}</div>
      <Show when={props.hint}>
        <div class="empty-hint">{props.hint}</div>
      </Show>
    </div>
  );
}
