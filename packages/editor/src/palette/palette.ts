import { isAssetId, type Nullable, type Optional } from "@icicle-engine/core";
import {
  type DesignTokens,
  elevationStyle,
  fuzzyMatch,
  type IconName,
  icon,
  type UiColor,
  type UiNode,
  virtualList,
} from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import { holds } from "../commands/keymap.ts";
import {
  type CommandRegistry,
  commandCategory,
  type EditorCommand,
  type InputBoxSpec,
  type QuickPickItem,
  type QuickPickSpec,
} from "../commands/registry.ts";
import type { ContextKeys } from "../commands/when.ts";
import { textStyle } from "../controls/controls.ts";
import { enUS, type Messages } from "../i18n/en-US/index.ts";
import { fileOf, refPath } from "../paths.ts";
import { rankCommands } from "./rank.ts";

/** What the Palette reads and does outside itself. */
export interface PaletteHost {
  readonly registry: CommandRegistry;
  /** A command's Shortcuts in effect, the user's or its defaults. */
  keysOf(command: EditorCommand<never>): readonly string[];
  /** The ids last run from the Palette, newest first. */
  recent(): readonly string[];
  /** Runs a command picked in the Palette. */
  run(id: string): void;
  rebuild(): void;
  /** Scrolls the list so its row `index` shows. */
  reveal(index: number): void;
  /** The laid-out width of the node `id`, nothing when it is not laid out. */
  widthOf(id: string): Optional<number>;
  /** Focuses the node `id` if it is laid out. */
  focus(id: string): void;
  /** What the Palette lists after a prefix, `#` the Assets and `@` the Entities; a pick runs it. */
  prefixed(prefix: Prefix): readonly QuickPickItem<() => void>[];
}

/** The Palette's prefixes, which `?` lists: what it lists after each instead of the commands. */
export type Prefix = "#" | "@";
const PREFIXES: readonly { readonly prefix: Prefix; readonly title: (m: Messages) => string }[] = [
  { prefix: "#", title: (m) => m.palette.goToAsset },
  { prefix: "@", title: (m) => m.palette.goToEntity },
];

type Open =
  | { readonly kind: "palette" }
  | {
      readonly kind: "quick-pick";
      readonly spec: QuickPickSpec<unknown>;
      readonly answer: (value: Optional<unknown>) => void;
    }
  | {
      readonly kind: "input";
      readonly spec: InputBoxSpec;
      readonly answer: (value: Optional<string>) => void;
    };

/** A row of the list: a group title, or an item to highlight and pick. */
type Row =
  | { readonly kind: "group"; readonly title: string }
  | { readonly kind: "separator" }
  | {
      readonly kind: "item";
      readonly id: string;
      readonly label: string;
      /** Its accessible name. */
      readonly name: string;
      readonly positions: readonly number[];
      readonly icon?: Optional<IconName>;
      readonly keys?: Optional<string>;
      readonly disabled?: Optional<string>;
      readonly tooltip?: Optional<string>;
      readonly value: unknown;
    };
type Item = Extract<Row, { kind: "item" }>;

/** The rows a list scrolls past at most before it scrolls, and a page of PageUp / PageDown. */
const MAX_ROWS = 12;
const PAGE = 11;
/** The least width of a Quick Pick opened below a control. */
const ANCHORED_MIN = 320;
/** The Palette's list, whose rows `reveal` scrolls to. */
export const PALETTE_LIST = "shell/palette/box/list";
const PALETTE_INPUT = "shell/palette/box/input/field";

/** The Command Palette and the Quick Pick and input box that share its overlay. */
export interface Palette {
  /** Opens the Palette on the commands whose When Clause holds for `keys`, with `query` typed. */
  open(query: string, keys: ContextKeys): undefined;
  quickPick<T>(spec: QuickPickSpec<T>): Promise<Optional<T>>;
  inputBox(spec: InputBoxSpec): Promise<Optional<string>>;
  /** What is open, as `editor.state.focus.popup` gives it. */
  readonly popup: Nullable<"palette" | "quick-pick">;
  /** The Context Keys as they were when the Palette opened. */
  readonly keys: Optional<ContextKeys>;
  /** Its overlay, nothing while it is closed. */
  node(ctx: BuildContext): Optional<UiNode>;
}

const text = (
  token: DesignTokens["type"]["body"],
  content: string,
  color: UiColor,
): Pick<UiNode, "text" | "style"> => ({
  text: { content, style: textStyle(token) },
  style: { color, flexShrink: 0 },
});

/** The label in runs: matched characters strong and primary, the rest secondary. */
function labelRuns(t: DesignTokens, item: Item, disabled: boolean): UiNode[] {
  const runs: UiNode[] = [];
  let at = 0;
  const hit = new Set(item.positions);
  const { label } = item;
  while (at < label.length) {
    // A space is never matched: a run takes the look of its first other character.
    let first = at;
    while (first < label.length - 1 && label[first] === " ") first++;
    const strong = hit.has(first);
    let end = first + 1;
    while (end < label.length && hit.has(end) === strong) end++;
    // Layout drops a run's trailing spaces, so they start the next run instead.
    while (end < label.length && end > first + 1 && label[end - 1] === " ") end--;
    const color = disabled
      ? t.color.text.disabled
      : strong
        ? t.color.text.primary
        : t.color.text.secondary;
    runs.push({
      key: runs.length,
      ...text(strong ? t.type.bodyStrong : t.type.body, item.label.slice(at, end), color),
    });
    at = end;
  }
  return runs;
}

export function createPalette(host: PaletteHost): Palette {
  let open: Optional<Open>;
  let keys: Optional<ContextKeys>;
  let query = "";
  let highlight: Optional<string>;
  let error: Optional<(msg: Messages) => string>;
  /** The item a Quick Pick resolved the query to. */
  let resolved: Optional<QuickPickItem<unknown>>;
  /** The rows of the last build, which the keyboard moves through. */
  let shown: readonly Row[] = [];

  /** Closes what is open as if cancelled: its preview undone, its promise answered with nothing. */
  const cancel = () => {
    const was = open;
    open = undefined;
    if (was?.kind === "quick-pick") was.spec.onCancel?.();
    if (was && was.kind !== "palette") was.answer(undefined);
  };
  const show = (next: Open, typed: string) => {
    cancel();
    open = next;
    query = typed;
    highlight = undefined;
    error = undefined;
    resolved = undefined;
    // An input still shown from what was open keeps its node, so it takes no autoFocus again.
    host.focus(PALETTE_INPUT);
    host.rebuild();
  };
  const close = () => {
    open = undefined;
    keys = undefined;
    host.rebuild();
  };

  const items = (): Item[] => shown.filter((r): r is Item => r.kind === "item");
  /** Moves the highlight to `item`, previewing it in a Quick Pick that asks for previews. */
  const highlightItem = (item: Item, reveal: boolean) => {
    if (item.id === highlight) return;
    highlight = item.id;
    if (open?.kind === "quick-pick" && item.disabled === undefined)
      open.spec.onActive?.(item.value);
    if (reveal) host.reveal(shown.indexOf(item));
    host.rebuild();
  };
  const move = (by: number, wrap: boolean) => {
    const list = items();
    if (list.length === 0) return;
    const at = list.findIndex((i) => i.id === highlight);
    let next = at + by;
    if (wrap) next = (next + list.length) % list.length;
    else next = Math.max(0, Math.min(list.length - 1, next));
    highlightItem(list[next] as Item, true);
  };
  const pick = (item: Item) => {
    if (item.disabled !== undefined || !open) return;
    const was = open;
    if (was.kind === "palette" && typeof item.value === "object" && item.value !== null) {
      // A row of `?`: types its prefix.
      query = (item.value as { prefix: Prefix }).prefix;
      highlight = undefined;
      host.rebuild();
      return;
    }
    close();
    if (was.kind === "quick-pick") was.answer(item.value);
    else if (typeof item.value === "function") (item.value as () => void)();
    else host.run(item.id);
  };
  const submit = (typed: string) => {
    if (open?.kind === "input") {
      const why = open.spec.validate?.(typed);
      if (why) {
        error = why;
        host.rebuild();
        return;
      }
      const { answer } = open;
      close();
      answer(typed);
      return;
    }
    const item = items().find((i) => i.id === highlight);
    if (item) pick(item);
  };

  /** The rows of Quick Pick `items` that match `typed`: by score, else in groups as given. */
  const pickRows = (
    items: readonly QuickPickItem<unknown>[],
    typed: string,
    msg: Messages,
  ): Row[] => {
    const label = (l: string | ((m: Messages) => string)) => (typeof l === "string" ? l : l(msg));
    const matched = items.flatMap((item) => {
      const shownLabel = label(item.label);
      const match =
        fuzzyMatch(typed, shownLabel) ??
        (item.matches?.(typed) ? { positions: [], score: Number.NEGATIVE_INFINITY } : undefined);
      if (!match) return [];
      const row: Item = {
        kind: "item",
        id: item.id,
        label: shownLabel,
        name: item.name?.(msg) ?? shownLabel,
        positions: match.positions,
        icon: item.icon,
        keys: typeof item.keys === "function" ? item.keys(msg) : item.keys,
        disabled: item.disabledReason?.(msg),
        tooltip: item.tooltip?.(msg),
        value: item.value,
      };
      return [
        { row, score: match.score, group: item.group?.(msg), separator: item.separator === true },
      ];
    });
    if (typed.trim() !== "") {
      if (matched.length === 0 && resolved) return pickRows([resolved], "", msg);
      // Equal scores, such as of what was found by more than its label, keep their order.
      return matched.sort((a, b) => b.score - a.score || 0).map((m) => m.row);
    }
    const out: Row[] = [];
    let group: Optional<string>;
    for (const m of matched) {
      if (m.separator && out.length > 0) out.push({ kind: "separator" });
      else if (m.group !== undefined && m.group !== group)
        out.push({ kind: "group", title: m.group });
      group = m.group;
      out.push(m.row);
    }
    return out;
  };

  /** The rows for what is open, in the build's language. */
  const rows = (msg: Messages): Row[] => {
    if (!open || open.kind === "input") return [];
    if (open.kind === "quick-pick") return pickRows(open.spec.items, query, msg);
    if (query.startsWith("?")) {
      return PREFIXES.map(({ prefix, title }) => ({
        kind: "item",
        id: prefix,
        label: `${prefix} ${title(msg)}`,
        name: `${prefix} ${title(msg)}`,
        positions: [],
        value: { prefix },
      }));
    }
    const prefix = PREFIXES.find((p) => query.startsWith(p.prefix))?.prefix;
    if (prefix) return pickRows(host.prefixed(prefix), query.slice(1).trim(), msg);
    // An Asset Id or a reference pasted where commands are searched.
    if (isAssetId(fileOf(refPath(query.trim())))) return pickRows(host.prefixed("#"), query, msg);
    const ctx = host.registry.context("palette", true);
    const commands = host.registry
      .list()
      .filter((c) => c.palette !== false && holds(c.when, keys ?? {}));
    const byId = new Map(commands.map((c) => [c.id, c]));
    const entryOf = (m: Messages, c: EditorCommand<never>) =>
      m.palette.entry({
        category: m.categories[commandCategory(c.id) as keyof Messages["categories"]],
        title: c.title(m),
      });
    const ranked = rankCommands(
      query,
      commands.map((c) => ({ id: c.id, label: entryOf(msg, c), english: entryOf(enUS, c) })),
      host.recent(),
    );
    const item = ({ id, positions }: { id: string; positions: readonly number[] }): Item => {
      const command = byId.get(id) as EditorCommand<never>;
      return {
        kind: "item",
        id,
        label: entryOf(msg, command),
        name: entryOf(msg, command),
        positions,
        icon: command.icon,
        keys: host.keysOf(command)[0],
        disabled: command.enabled?.(ctx)?.(msg),
        tooltip: command.description?.(msg),
        value: id,
      };
    };
    if (ranked.recent.length === 0) return ranked.rest.map(item);
    return [
      { kind: "group", title: msg.palette.recentlyUsed },
      ...ranked.recent.map(item),
      ...(ranked.rest.length > 0
        ? [{ kind: "group" as const, title: msg.palette.otherCommands }, ...ranked.rest.map(item)]
        : []),
    ];
  };

  const node = ({ t, msg }: BuildContext): Optional<UiNode> => {
    if (!open) return undefined;
    const current = open;
    shown = rows(msg);
    const list = items();
    if (!list.some((i) => i.id === highlight)) {
      const active =
        current.kind === "quick-pick" && query === "" ? current.spec.activeId : undefined;
      highlight = (list.find((i) => i.id === active) ?? list[0])?.id;
    }
    const rowHeight = t.component.palette.row;
    const row = (index: number): UiNode => {
      const r = shown[index] as Row;
      if (r.kind === "separator") {
        return {
          key: `separator:${index}`,
          role: "separator",
          style: { justifyContent: "center", padding: [0, t.space[3]] },
          children: [
            {
              key: "rule",
              style: { height: t.stroke.hairline, background: t.color.border.subtle },
            },
          ],
        };
      }
      if (r.kind === "group") {
        return {
          key: `group:${index}`,
          style: { flexDirection: "row", alignItems: "center", padding: [0, t.space[3]] },
          children: [{ ...text(t.type.caption, r.title, t.color.text.tertiary) }],
        };
      }
      const disabled = r.disabled !== undefined;
      const on = r.id === highlight;
      const right = r.disabled ?? r.keys;
      return {
        key: r.id,
        role: "listitem",
        name: r.name,
        focusable: false,
        states: { selected: on, ...(disabled && { disabled }) },
        ...(r.tooltip !== undefined && {
          tooltip: {
            title: r.label,
            description: r.tooltip,
            ...(r.disabled !== undefined && { reason: r.disabled }),
          },
        }),
        style: {
          flexDirection: "row",
          alignItems: "center",
          gap: t.space[2],
          margin: [0, t.space[1]],
          padding: [0, t.space[2]],
          radius: t.radius.sm,
          ...(on && { background: t.color.state.press }),
        },
        onPointerMove: () => highlightItem(r, false),
        onClick: () => pick(r),
        children: [
          {
            key: "icon",
            style: { width: t.size.icon, height: t.size.icon, flexShrink: 0 },
            ...(r.icon && {
              children: [
                {
                  ...icon(r.icon, t.size.icon),
                  style: { color: disabled ? t.color.text.disabled : t.color.text.secondary },
                },
              ],
            }),
          },
          {
            key: "label",
            style: {
              flexDirection: "row",
              flexGrow: 1,
              flexShrink: 1,
              minWidth: 0,
              overflow: "clip",
            },
            children: labelRuns(t, r, disabled),
          },
          ...(right === undefined
            ? []
            : [
                {
                  key: "keys",
                  text: {
                    content: right,
                    style: textStyle(t.type.caption),
                    maxLines: 1,
                    overflow: "ellipsis-middle" as const,
                  },
                  style: {
                    color: t.color.text.tertiary,
                    flexShrink: 1,
                    minWidth: 0,
                    maxWidth: "60%" as const,
                  },
                },
              ]),
        ],
      };
    };
    const placeholder =
      current.kind === "palette" ? msg.shell.searchCommands : current.spec.placeholder(msg);
    const empty =
      current.kind === "input" || list.length > 0
        ? undefined
        : current.kind === "palette"
          ? msg.palette.noMatchingCommands
          : msg.palette.noMatchingItems;
    const why = current.kind === "input" ? error?.(msg) : undefined;
    const divider = {
      width: [t.stroke.hairline, 0, 0, 0] as const,
      color: t.color.border.subtle,
    };
    /** Under the input row: the input box's error, or the list, or why it is empty. */
    const below: UiNode[] = [];
    if (why !== undefined) {
      below.push({
        key: "error",
        ...text(t.type.caption, why, t.color.status.danger),
        style: { color: t.color.status.danger, padding: [0, t.space[3], t.space[2], t.space[3]] },
      });
    } else if (current.kind !== "input" && shown.length > 0) {
      below.push(
        virtualList({
          key: "list",
          count: shown.length,
          rowHeight,
          row,
          style: {
            maxHeight: rowHeight * MAX_ROWS + t.space[2],
            padding: [t.space[1], 0],
            border: divider,
          },
        }),
      );
    } else if (current.kind !== "input") {
      below.push({
        key: "empty",
        ...text(t.type.body, empty ?? "", t.color.text.tertiary),
        style: { color: t.color.text.tertiary, padding: [t.space[2], t.space[3]], border: divider },
      });
    }
    const anchor = current.kind === "quick-pick" ? current.spec.anchor : undefined;
    const dismiss = () => {
      cancel();
      close();
    };
    return {
      key: "palette",
      ...(anchor === undefined
        ? {
            portal: { layer: "overlay", onDismiss: dismiss },
            style: {
              position: "absolute",
              left: 0,
              top: t.size.header + t.space[2],
              width: "100%",
              flexDirection: "column",
              alignItems: "center",
            },
          }
        : {
            portal: {
              layer: "overlay",
              anchor: { to: anchor, placement: "bottom-start", offset: t.space[1] },
              onDismiss: dismiss,
            },
          }),
      children: [
        {
          key: "box",
          role: "dialog",
          name: placeholder,
          style: {
            ...(anchor === undefined
              ? { width: "62%", maxWidth: 600 }
              : { width: Math.max(host.widthOf(anchor) ?? 0, ANCHORED_MIN) }),
            flexDirection: "column",
            overflow: "clip",
            background: t.color.surface.overlay,
            radius: t.radius.lg,
            border: { width: t.stroke.hairline, color: t.color.border.default },
            ...elevationStyle(t, "high"),
          },
          onKeyDown(e) {
            const step: Optional<[number, boolean]> = (
              {
                Up: [-1, true],
                Down: [1, true],
                PageUp: [-PAGE, false],
                PageDown: [PAGE, false],
                "Ctrl+Home": [-Infinity, false],
                "Ctrl+End": [Infinity, false],
              } as Record<string, [number, boolean]>
            )[e.chord];
            if (!step) return;
            e.stop();
            const [by, wrap] = step;
            if (Number.isFinite(by)) move(by, wrap);
            else {
              const all = items();
              const end = by < 0 ? all[0] : all[all.length - 1];
              if (end) highlightItem(end, true);
            }
          },
          children: [
            {
              key: "input",
              style: {
                flexDirection: "row",
                alignItems: "center",
                gap: t.space[2],
                height: t.component.palette.input,
                padding: [0, t.space[3]],
                flexShrink: 0,
              },
              children: [
                {
                  ...icon("search", t.size.icon),
                  style: { color: t.color.text.tertiary },
                },
                {
                  key: "field",
                  autoFocus: true,
                  textInput: {
                    value: query,
                    placeholder,
                    style: textStyle(t.type.heading),
                    selectionColor: t.color.selection.focused,
                    onChange(value) {
                      query = value;
                      highlight = undefined;
                      if (open?.kind === "input") error = open.spec.validate?.(value);
                      resolved = undefined;
                      if (open?.kind === "quick-pick") {
                        const { spec } = open;
                        void spec.resolve?.(value).then((item) => {
                          if (open?.kind !== "quick-pick" || open.spec !== spec || query !== value)
                            return;
                          resolved = item;
                          host.rebuild();
                        });
                      }
                      host.reveal(0);
                      host.rebuild();
                    },
                    onSubmit: submit,
                  },
                  style: {
                    flexGrow: 1,
                    height: t.type.heading.lineHeight,
                    color: t.color.text.primary,
                  },
                },
              ],
            },
            ...below,
          ],
        },
      ],
    };
  };

  return {
    open(typed, at) {
      keys = at;
      show({ kind: "palette" }, typed);
      return undefined;
    },
    quickPick<T>(spec: QuickPickSpec<T>) {
      return new Promise<Optional<T>>((resolve) => {
        show(
          {
            kind: "quick-pick",
            spec: spec as QuickPickSpec<unknown>,
            answer: (value) => resolve(value as Optional<T>),
          },
          "",
        );
      });
    },
    inputBox(spec) {
      return new Promise<Optional<string>>((resolve) => {
        show({ kind: "input", spec, answer: resolve }, spec.value ?? "");
      });
    },
    get popup() {
      if (!open) return null;
      return open.kind === "palette" ? "palette" : "quick-pick";
    },
    get keys() {
      return keys;
    },
    node,
  };
}
