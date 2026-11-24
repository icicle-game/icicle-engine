import { Box, Camera, ChevronDown, ChevronRight, EyeOff, Minus, Plus, Sun } from "@lucide/solid";
import type { JSX } from "@solidjs/web";
import { createSignal, For, Show } from "solid-js";
import { m } from "../i18n.ts";
import { type EntityNode, entities, expanded, selection, setExpanded, setSelection } from "../state.ts";
import { IconButton, SearchBox } from "../ui.tsx";

const iconFor = (e: EntityNode) =>
  e.name === "Main Camera" ? <Camera size={16} /> : e.name === "Sun" ? <Sun size={16} /> : <Box size={16} />;

function filterTree(list: readonly EntityNode[], q: string): EntityNode[] {
  if (!q) return [...list];
  const out: EntityNode[] = [];
  for (const e of list) {
    const kids = e.children ? filterTree(e.children, q) : [];
    if (e.name.toLowerCase().includes(q) || kids.length) out.push({ ...e, children: kids.length ? kids : e.children });
  }
  return out;
}

function Row(props: { e: EntityNode; depth: number; q: string }): JSX.Element {
  const open = () => props.q !== "" || expanded().has(props.e.id);
  const toggle = () =>
    setExpanded((s) => {
      const n = new Set(s);
      if (n.has(props.e.id)) n.delete(props.e.id);
      else n.add(props.e.id);
      return n;
    });
  return (
    <>
      <div
        role="treeitem"
        class="row"
        aria-level={props.depth + 1}
        aria-expanded={props.e.children ? (String(open()) as "true") : undefined}
        aria-selected={String(selection() === props.e.id) as "true"}
        tabindex={selection() === props.e.id ? 0 : -1}
        style={{ "--depth": String(props.depth) }}
        onClick={() => setSelection(props.e.id)}
        onDblClick={() => props.e.children && toggle()}
      >
        <For each={Array.from({ length: props.depth })}>{(_, i) => <span class="guide" style={{ "--i": String(i()) }} />}</For>
        <span
          class="twisty"
          onClick={(ev) => {
            ev.stopPropagation();
            if (props.e.children) toggle();
          }}
        >
          <Show when={props.e.children}>{open() ? <ChevronDown size={14} /> : <ChevronRight size={14} />}</Show>
        </span>
        <span class="row-icon">{iconFor(props.e)}</span>
        <span class={`row-name ${props.e.hidden ? "dim" : ""}`} translate="no" title={props.e.name}>
          {props.e.name}
        </span>
        <Show when={props.e.hidden}>
          <span class="row-end" title={m().tree.hidden} aria-label={m().tree.hidden}>
            <EyeOff size={14} />
          </span>
        </Show>
      </div>
      <Show when={props.e.children && open()}>
        <For each={props.e.children}>{(c) => <Row e={c} depth={props.depth + 1} q={props.q} />}</For>
      </Show>
    </>
  );
}

export function TreePanel(): JSX.Element {
  const [q, setQ] = createSignal("");
  return (
    <div class="tree-panel">
      <div class="panel-pad">
        <SearchBox placeholder={m().tree.searchPlaceholder} value={q()} onInput={setQ} />
      </div>
      <div role="tree" class="tree" aria-label={m().tree.treeLabel}>
        <For each={filterTree(entities, q().toLowerCase())}>{(e) => <Row e={e} depth={0} q={q()} />}</For>
      </div>
    </div>
  );
}

export function TreeActions(): JSX.Element {
  return (
    <>
      <IconButton label={m().commands.entitySpawn}>
        <Plus size={16} />
      </IconButton>
      <IconButton label={m().commands.entityDespawn} disabled={!selection()}>
        <Minus size={16} />
      </IconButton>
    </>
  );
}
