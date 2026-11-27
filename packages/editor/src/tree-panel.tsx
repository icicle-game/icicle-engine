import type { EntityRef, Nullable, Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import {
  type Accessor,
  createEffect,
  createMemo,
  createSignal,
  createUniqueId,
  For,
  onSettled,
  Show,
} from "solid-js";
import type { Session } from "./app-sessions.ts";
import { dropAsset } from "./asset-drop.ts";
import { dragged } from "./drag.ts";
import { treeBackgroundMenu, treeRowMenu } from "./editor-commands.ts";
import { type EntityKind, entityKinds, kindOf } from "./entity-kind.ts";
import {
  entityName,
  entityRef,
  runtimeHidden,
  selfAndAncestors,
  type TreeEntity,
  topmost,
} from "./entity-tree.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { m } from "./i18n/i18n.ts";
import { CommandButton, type CommandUi, ContextMenu, type MenuAt } from "./menu.tsx";
import type { RenderHiding } from "./render-hiding.ts";
import { keptWith, type State, state } from "./state.ts";
import {
  Bone,
  Box,
  ChevronDown,
  ChevronRight,
  Circle,
  CircleDot,
  Clapperboard,
  Eye,
  EyeOff,
  Image,
  ListFilter,
  Package,
  PersonStanding,
  ScanEye,
  SquareDashed,
  Video,
  Weight,
} from "./theme/icons.ts";
import { byOrder, type DropAt, dropAt, reparentOps, takesChildren } from "./tree-drop.ts";
import { matches, parseFilter, toggleWord } from "./tree-filter.ts";
import { EmptyLine } from "./ui/empty-state.tsx";
import { SearchBox } from "./ui/search-box.tsx";
import type { UndoStack } from "./undo-stack.ts";
import "./tree-panel.css";

/** How a row shows each kind of Entity: its icon and its name. */
const kinds: Readonly<
  Record<EntityKind, { icon: () => JSX.Element; name: (msg: Messages) => string }>
> = {
  scene: { icon: () => <Package />, name: (msg) => msg.tree.kindScene },
  camera: { icon: () => <Video />, name: (msg) => msg.tree.kindCamera },
  vrm: { icon: () => <PersonStanding />, name: (msg) => msg.tree.kindVrm },
  skeleton: { icon: () => <Bone />, name: (msg) => msg.tree.kindSkeleton },
  joint: { icon: () => <CircleDot />, name: (msg) => msg.tree.kindJoint },
  mesh: { icon: () => <Box />, name: (msg) => msg.tree.kindMesh },
  sprite: { icon: () => <Image />, name: (msg) => msg.tree.kindSprite },
  animation: { icon: () => <Clapperboard />, name: (msg) => msg.tree.kindAnimation },
  body: { icon: () => <Weight />, name: (msg) => msg.tree.kindBody },
  collider: { icon: () => <SquareDashed />, name: (msg) => msg.tree.kindCollider },
  entity: { icon: () => <Circle />, name: (msg) => msg.tree.kindEntity },
};

/** A row of a list, kept for as long as its Entity is. */
const byEntity = (e: TreeEntity) => e.entity;

/** How the panel shows the tree: the rows closed, by Scene Id where they have one, the filter, and how far scrolled. */
interface View {
  readonly closed: State<ReadonlySet<EntityRef>>;
  readonly query: State<string>;
  scroll: number;
}

// Kept with the App's Undo stack, which lasts through its rebuilds, so the panel made again for
// the new build shows the tree as it left it.
const viewOf = keptWith<UndoStack, View>(() => ({
  closed: state<ReadonlySet<EntityRef>>(new Set()),
  query: state(""),
  scroll: 0,
}));

/**
 * The Entities of the App shown, each under its parent. ↑ ↓ Home End move the focus along the
 * rows, → opens a row then goes into it, ← closes it then goes up to its parent, Enter selects.
 * Rows the Game hides are dimmed; with `hiding`, each row has an eye that hides it in the viewport.
 */
export function TreePanel(props: {
  session: Session;
  ui: CommandUi;
  hiding?: Optional<RenderHiding>;
}): JSX.Element {
  const { undo, tree, inspect, report } = props.session;
  const view = viewOf(undo);
  const children = createMemo(() => {
    const entities = tree.entities();
    const children = new Map<Optional<number>, TreeEntity[]>();
    for (const e of entities.values()) {
      const parent = e.parent !== undefined && entities.has(e.parent) ? e.parent : undefined;
      const siblings = children.get(parent) ?? [];
      siblings.push(e);
      children.set(parent, siblings);
    }
    const sorted = byOrder(tree.order());
    for (const siblings of children.values()) siblings.sort(sorted);
    return children;
  });
  const filter = createMemo(() => parseFilter(view.query.get()));
  /** With a filter, the Entities that hold to it and their ancestors. */
  const kept = createMemo(() => {
    const f = filter();
    if (f === undefined) return undefined;
    const entities = tree.entities();
    const kept = new Set<number>();
    for (const e of entities.values()) {
      if (!matches(f, { name: entityName(e), components: e.components })) continue;
      for (const at of selfAndAncestors(e, entities)) {
        if (kept.has(at.entity)) break;
        kept.add(at.entity);
      }
    }
    return kept;
  });
  /** The children of `entity`, or the roots, that the filter keeps; none for an empty list. */
  const kidsOf = (entity: Optional<number>) => {
    const list = children()
      .get(entity)
      ?.filter((e) => kept()?.has(e.entity) ?? true);
    return list?.length ? list : undefined;
  };
  // Filtered, every row is open, so each match shows.
  const isOpen = (e: TreeEntity) => kept() !== undefined || !view.closed.get().has(entityRef(e));
  const setOpen = (e: TreeEntity, open: boolean) => {
    const closed = new Set(view.closed.get());
    if (open) closed.delete(entityRef(e));
    else closed.add(entityRef(e));
    view.closed.set(closed);
  };
  /** The Entities with a row shown, top to bottom. */
  const shown = createMemo(() => {
    const out: TreeEntity[] = [];
    const walk = (list: readonly TreeEntity[] = []) => {
      for (const e of list) {
        out.push(e);
        if (isOpen(e)) walk(kidsOf(e.entity));
      }
    };
    walk(kidsOf(undefined));
    return out;
  });

  /** The row last focused, which takes the Tab while it is shown. */
  const [active, setActive] = createSignal<number>();
  const tabStop = createMemo(() => {
    const rows = shown();
    const at = (entity: Optional<number>) => rows.find((e) => e.entity === entity);
    return (at(active()) ?? at(inspect.selected()?.entity) ?? rows[0])?.entity;
  });
  let scroller!: HTMLDivElement;
  onSettled(() => {
    scroller.scrollTop = view.scroll;
  });
  // The Selection, wherever it was made, shows: the rows above it open, its row scrolled to.
  createEffect(() => inspect.selected()?.entity, {
    effect: (selected) => {
      const entities = tree.entities();
      const closed = new Set(view.closed.get());
      const seen = new Set<number>();
      let up = selected === undefined ? undefined : entities.get(selected)?.parent;
      while (up !== undefined && !seen.has(up)) {
        seen.add(up);
        const parent = entities.get(up);
        if (parent) closed.delete(entityRef(parent));
        up = parent?.parent;
      }
      if (closed.size !== view.closed.get().size) view.closed.set(closed);
      // Once the opened rows are in the page.
      scroller.ownerDocument.defaultView?.requestAnimationFrame(() =>
        scroller
          .querySelector(`[data-entity="${selected}"] > [role=treeitem]`)
          ?.scrollIntoView({ block: "nearest" }),
      );
    },
    error: (e) => report(e as Error),
  });
  const focus = (e: Optional<TreeEntity>) =>
    e &&
    scroller.querySelector<HTMLElement>(`[data-entity="${e.entity}"] > [role=treeitem]`)?.focus();
  /** The row with the focus: taken out of the page, as a move to another parent makes it again, its new row takes the focus back. */
  let focused: Optional<{ e: TreeEntity; row: HTMLElement }>;
  createEffect(shown, {
    effect: () => {
      const doc = scroller.ownerDocument;
      // Once the rows made again are in the page.
      doc.defaultView?.requestAnimationFrame(() => {
        if (focused && !focused.row.isConnected && doc.activeElement === doc.body) focus(focused.e);
      });
    },
    error: (e) => report(e as Error),
  });

  const [menu, setMenu] = createSignal<MenuAt>();
  const [typeMenu, setTypeMenu] = createSignal<MenuAt>();
  /** The rows of `entityKinds` some Entity of the tree is of, in its order. */
  const kindsShown = createMemo(() => {
    const all = [...tree.entities().values()];
    return entityKinds.filter((k) =>
      all.some((e) => k.components.some((c) => e.components.includes(c))),
    );
  });
  const selectedSet = createMemo(() => new Set(inspect.selection().map((s) => s.entity)));
  /** The Selection the last range made; while it stands, the next range starts where that one did. */
  let ranged: Optional<{ selection: unknown; anchor: number }>;
  /**
   * Selects `e` alone, toggles it in the Selection, or selects the rows shown from the anchor to
   * it: the Active Entity before the first of the ranges made in a row.
   */
  const selectRow = async (e: TreeEntity, how: "only" | "toggle" | "range") => {
    if (how === "only") return inspect.select(e.entity);
    const was = inspect.selection().map((s) => s.entity);
    if (how === "toggle")
      return inspect.select(
        was.includes(e.entity) ? was.filter((s) => s !== e.entity) : [...was, e.entity],
      );
    const anchor =
      ranged?.selection === inspect.selection() ? ranged.anchor : inspect.selected()?.entity;
    const rows = shown().map((r) => r.entity);
    const [from, to] = [rows.indexOf(anchor as number), rows.indexOf(e.entity)];
    const range =
      from < 0
        ? [e.entity]
        : from <= to
          ? rows.slice(from, to + 1)
          : rows.slice(to, from + 1).reverse();
    await inspect.select(range);
    ranged = { selection: inspect.selection(), anchor: range[0] as number };
  };
  /** How a click with these modifiers selects. */
  const how = (event: MouseEvent) =>
    event.shiftKey ? "range" : (props.ui.mac ? event.metaKey : event.ctrlKey) ? "toggle" : "only";
  /** Opens the row's context menu on the Selection, made its Entity alone first if it is not in it. */
  const rowMenu = async (e: TreeEntity, x: number, y: number, back: HTMLElement) => {
    if (!selectedSet().has(e.entity)) await inspect.select(e.entity);
    setMenu({ items: treeRowMenu, x, y, back });
  };
  /** Where a drop on `row`, or on none past the rows, lands. */
  const landing = (row: Optional<TreeEntity>, event: DragEvent): DropAt => {
    if (!row) return { parent: undefined, before: undefined };
    const entities = tree.entities();
    const box = (event.currentTarget as HTMLElement).getBoundingClientRect();
    const kids = kidsOf(row.entity);
    const parent = row.parent !== undefined && entities.has(row.parent) ? row.parent : undefined;
    const siblings = kidsOf(parent) ?? [];
    const next = siblings[siblings.indexOf(row) + 1]?.entity;
    return dropAt(row, event.clientY - box.top, box.height, {
      open: isOpen(row) && kids !== undefined,
      ...(kids?.[0] && { firstChild: kids[0].entity }),
      ...(next !== undefined && { next }),
      takesChildren: takesChildren(row, entities),
    });
  };
  /** The ops a drop at `at` makes of the rows dragged; none for another drag, or one not allowed. */
  const moving = (at: DropAt) => {
    const drag = dragged.get();
    return drag?.kind === "entities"
      ? reparentOps(
          drag.entities.map((entity) => ({ entity })),
          at,
          tree.entities(),
          tree.order(),
        )
      : undefined;
  };
  /** Where the drag under way would land: into a row, or at a line, by its top and level. */
  const [mark, setMark] = createSignal<{ into: number } | { top: number; level: number }>();
  // A drag ended anywhere, or cancelled with Esc, takes its mark with it.
  const marked = () => (dragged.get() ? mark() : undefined);
  const dropInto = () => {
    const at = marked();
    return at && "into" in at ? at.into : undefined;
  };
  const line = () => {
    const at = marked();
    return at && "top" in at ? at : undefined;
  };
  /** The row a drag rests on the middle of, which opens if it is still there after 600 ms. */
  let opening: Optional<{ entity: number; timer: ReturnType<typeof setTimeout> }>;
  const openLater = (row: Optional<TreeEntity>) => {
    if (opening?.entity === row?.entity) return;
    clearTimeout(opening?.timer);
    opening = row && {
      entity: row.entity,
      timer: setTimeout(() => {
        opening = undefined;
        setOpen(row, true);
      }, 600),
    };
  };
  const unmark = () => {
    setMark(undefined);
    openLater(undefined);
  };
  /** Shows where a drag over `row`, or past the rows, lands, and lets it drop there if it may. */
  const dragOver = (row?: TreeEntity) => (event: DragEvent) => {
    event.stopPropagation();
    const at = landing(row, event);
    if (dragged.get()?.kind !== "asset" && !moving(at)) return unmark();
    event.preventDefault();
    if ("into" in at) {
      setMark(at);
      openLater(kidsOf(at.into) && !isOpen(row as TreeEntity) ? row : undefined);
      return;
    }
    openLater(undefined);
    const box = event.currentTarget as HTMLElement;
    if (!row) {
      // Last among the roots: under the whole tree.
      const list = box.querySelector<HTMLElement>("[role=tree]");
      return setMark({ top: list ? list.offsetTop + list.offsetHeight : 0, level: 1 });
    }
    const level = Number(box.getAttribute("aria-level"));
    setMark(
      at.before === row.entity
        ? { top: box.offsetTop, level }
        : {
            top: box.offsetTop + box.offsetHeight,
            level: at.parent === row.entity ? level + 1 : level,
          },
    );
  };
  const drop = (row?: TreeEntity) => (event: DragEvent) => {
    event.preventDefault();
    event.stopPropagation();
    unmark();
    const at = landing(row, event);
    const drag = dragged.get();
    if (drag?.kind === "asset") {
      const target = "into" in at ? { on: at.into, place: { parent: at.into } } : { place: at };
      drag.asset.then((asset) => asset && dropAsset(props.session, asset, target)).catch(report);
      return;
    }
    const ops = moving(at);
    if (ops) undo.apply(ops).catch(report);
  };
  /** Drags the topmost of the Selection where `e` is in it, else `e` alone, selected first. */
  const dragStart = (e: TreeEntity, event: DragEvent) => {
    const entities = selectedSet().has(e.entity)
      ? topmost(inspect.selection(), tree.entities()).map((s) => s.entity)
      : [e.entity];
    if (!selectedSet().has(e.entity)) inspect.select(e.entity).catch(report);
    dragged.set({ kind: "entities", entities });
    event.dataTransfer?.setData("text/plain", entities.join(","));
    if (event.dataTransfer) event.dataTransfer.effectAllowed = "move";
  };
  const dragEnd = () => {
    dragged.set(undefined);
    unmark();
  };

  /** Handles a key on the row `row` of `e`; false for a key it leaves to others. */
  const onKey = (e: TreeEntity, row: HTMLElement, event: KeyboardEvent): boolean => {
    // Alt with an arrow moves the Selection: the keymap's.
    if (event.altKey) return false;
    const rows = shown();
    const i = rows.findIndex((r) => r.entity === e.entity);
    const kids = kidsOf(e.entity);
    if (event.shiftKey && (event.key === "ArrowDown" || event.key === "ArrowUp")) {
      const to = rows[event.key === "ArrowDown" ? i + 1 : i - 1];
      if (to) {
        focus(to);
        selectRow(to, "range").catch(report);
      }
      return true;
    }
    switch (event.key) {
      case "ArrowDown":
        focus(rows[i + 1]);
        return true;
      case "ArrowUp":
        focus(rows[i - 1]);
        return true;
      case "Home":
        focus(rows[0]);
        return true;
      case "End":
        focus(rows.at(-1));
        return true;
      case "ArrowRight":
        if (kids && !isOpen(e)) setOpen(e, true);
        else if (kids) focus(rows[i + 1]);
        return true;
      case "ArrowLeft":
        if (kids && isOpen(e)) setOpen(e, false);
        else focus(e.parent === undefined ? undefined : tree.entities().get(e.parent));
        return true;
      case "Enter":
        inspect.select(e.entity).catch(report);
        return true;
    }
    if (event.key === "ContextMenu" || (event.key === "F10" && event.shiftKey)) {
      const box = row.getBoundingClientRect();
      rowMenu(e, box.left, box.bottom, row).catch(report);
      return true;
    }
    return false;
  };

  const node = (e: Accessor<TreeEntity>, level: number) => {
    const kids = () => kidsOf(e().entity);
    const open = () => isOpen(e());
    const kind = createMemo(() => kinds[kindOf(e().components)]);
    const nameId = createUniqueId();
    return (
      <li data-entity={e().entity}>
        {/* biome-ignore lint/a11y/useFocusableInteractive: each row has a tabindex, 0 on the one that takes the Tab */}
        <div
          role="treeitem"
          class="icicle-tree-row"
          style={{ "--level": level - 1 }}
          aria-level={level}
          aria-labelledby={nameId}
          aria-description={kind().name(m())}
          data-runtime-hidden={runtimeHidden(e(), tree.entities()) ? "" : undefined}
          aria-expanded={kids() ? (open() ? "true" : "false") : undefined}
          aria-selected={selectedSet().has(e().entity) ? "true" : "false"}
          aria-current={e().entity === inspect.selected()?.entity ? "true" : undefined}
          tabindex={e().entity === tabStop() ? 0 : -1}
          draggable="true"
          onFocus={(event) => {
            setActive(e().entity);
            focused = { e: e(), row: event.currentTarget };
          }}
          onBlur={(event) => {
            if (event.relatedTarget) focused = undefined;
          }}
          onClick={(event) => selectRow(e(), how(event)).catch(report)}
          onContextMenu={(event) => {
            event.preventDefault();
            event.stopPropagation();
            rowMenu(e(), event.clientX, event.clientY, event.currentTarget).catch(report);
          }}
          onKeyDown={(event) => {
            if (onKey(e(), event.currentTarget, event)) event.preventDefault();
          }}
          data-drop={dropInto() === e().entity ? "into" : undefined}
          onDragStart={(event) => dragStart(e(), event)}
          onDragEnd={dragEnd}
          onDragOver={(event) => dragOver(e())(event)}
          onDrop={(event) => drop(e())(event)}
        >
          <span class="icicle-tree-twisty">
            <Show when={kids()}>{open() ? <ChevronDown /> : <ChevronRight />}</Show>
          </span>
          <span class="icicle-tree-kind" aria-hidden="true" title={kind().name(m())}>
            {kind().icon()}
          </span>
          <span id={nameId} class="icicle-tree-name" translate="no">
            {entityName(e())}
          </span>
          <Show when={props.hiding}>
            {(hiding) => {
              const by = () => hiding().hiddenBy(e(), tree.entities());
              return (
                <button
                  type="button"
                  class="icicle-tree-eye"
                  tabindex={-1}
                  data-hidden={by()}
                  aria-label={by() === "self" ? m().tree.showInViewport : m().tree.hideInViewport}
                  onClick={(event) => {
                    // The row's click would select it.
                    event.stopPropagation();
                    hiding().toggle(entityRef(e()));
                  }}
                >
                  {by() ? <EyeOff /> : <Eye />}
                </button>
              );
            }}
          </Show>
        </div>
        <Show when={open() && kids()}>
          {(kids) => (
            // biome-ignore lint/a11y/useSemanticElements: the tree's rows nest as list items, as its markup has them
            <ul role="group">
              <For each={kids()} keyed={byEntity}>
                {(kid) => node(kid, level + 1)}
              </For>
            </ul>
          )}
        </Show>
      </li>
    );
  };

  return (
    <div class="icicle-tree-panel">
      <div class="icicle-tree-head">
        <SearchBox
          label={m().tree.filterLabel}
          clearLabel={m().tree.clearFilter}
          placeholder={m().tree.filterPlaceholder}
          value={view.query.get()}
          onInput={(q) => view.query.set(q)}
          onLeave={() =>
            scroller.querySelector<HTMLElement>("[role=treeitem][tabindex='0']")?.focus()
          }
        />
        <button
          type="button"
          class="icicle-button"
          data-variant="ghost"
          data-icon
          aria-label={m().tree.filterByType}
          title={m().tree.filterByType}
          aria-haspopup="menu"
          aria-expanded={typeMenu() ? "true" : "false"}
          disabled={kindsShown().length === 0}
          onClick={(event) => {
            const button = event.currentTarget;
            const box = button.getBoundingClientRect();
            const items = kindsShown().map(({ kind, word }) => ({
              label: kinds[kind].name(m()),
              run: () => view.query.set(toggleWord(view.query.get(), word)),
            }));
            setTypeMenu({ items, x: box.left, y: box.bottom, back: button });
          }}
        >
          <ListFilter />
        </button>
        <CommandButton ui={props.ui} id="view.toggleIsolate">
          <ScanEye />
        </CommandButton>
      </div>
      {/* Dropping outside every row makes the rows dragged the last roots. */}
      {/* biome-ignore lint/a11y/noStaticElementInteractions: what a pointer does past the rows; keys act on the rows */}
      <div
        ref={scroller}
        class="icicle-tree"
        onScroll={() => {
          view.scroll = scroller.scrollTop;
        }}
        onDragOver={dragOver()}
        onDrop={drop()}
        onDragLeave={(event) => {
          if (!scroller.contains(event.relatedTarget as Nullable<Node>)) unmark();
        }}
        onContextMenu={(event) => {
          event.preventDefault();
          setMenu({ items: treeBackgroundMenu, x: event.clientX, y: event.clientY });
        }}
      >
        <Show
          when={kidsOf(undefined)}
          fallback={
            <EmptyLine>{tree.entities().size > 0 ? m().tree.noMatch : m().tree.empty}</EmptyLine>
          }
        >
          {(roots) => (
            // biome-ignore lint/a11y/noNoninteractiveElementToInteractiveRole: the tree's rows nest as list items, as its markup has them
            <ul role="tree" aria-label={m().tree.title} aria-multiselectable="true">
              <For each={roots()} keyed={byEntity}>
                {(e) => node(e, 1)}
              </For>
            </ul>
          )}
        </Show>
        <Show when={line()}>
          {(at) => (
            <div
              class="icicle-tree-drop-line"
              style={{ top: `${at().top - 1}px`, "--level": at().level - 1 }}
            />
          )}
        </Show>
      </div>
      <ContextMenu
        ui={props.ui}
        label={m().tree.actionsLabel}
        at={menu()}
        onClose={() => setMenu(undefined)}
      />
      <ContextMenu
        ui={props.ui}
        label={m().tree.filterByType}
        at={typeMenu()}
        onClose={() => setTypeMenu(undefined)}
      />
    </div>
  );
}
