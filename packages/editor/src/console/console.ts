import {
  type LogLevel,
  type LogRecord,
  type Optional,
  type SchemaValue,
  schema,
} from "@icicle-engine/core";
import {
  composite,
  type IconName,
  type IconTone,
  icon,
  iconToneColor,
  type UiNode,
  type UiSurface,
  virtualList,
} from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import type { ProtocolCache } from "../cache.ts";
import type { CommandContext, CommandRegistry } from "../commands/registry.ts";
import { emptyState, iconButton, rowHover, textStyle } from "../controls/controls.ts";
import { createFilter } from "../controls/filter.ts";
import { createList } from "../controls/list.ts";
import { enUS, type Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { Menus } from "../menus/menu.ts";
import { NO_SELECTION, type Selection, selectionOf } from "../selection/selection.ts";

const LIST = "console-list";
const FILTER = "console-filter";

/** The levels in the toolbar's order, each with its icon, tone and toggle name. */
const LEVELS: readonly {
  readonly level: LogLevel;
  readonly icon: IconName;
  readonly tone: IconTone;
  readonly name: (m: Messages) => string;
}[] = [
  { level: "error", icon: "error", tone: "danger", name: (m) => m.console.errors },
  { level: "warn", icon: "warning", tone: "warning", name: (m) => m.console.warnings },
  { level: "info", icon: "info", tone: "info", name: (m) => m.console.info },
  { level: "debug", icon: "debug", tone: "muted", name: (m) => m.console.debug },
];
const levelOf = (level: LogLevel) =>
  LEVELS.find((l) => l.level === level) as (typeof LEVELS)[number];

/** A run of records alike in level, source and message, shown as one row; `seq` is its first's cursor. */
interface Group {
  readonly seq: number;
  readonly record: LogRecord;
  count: number;
}

/** The plain text of rows, as they are copied: `[warn] source: message (×3)`. */
const lines = (rows: readonly Group[]) =>
  rows
    .map(
      ({ record: r, count }) =>
        `[${r.level}] ${r.source}: ${r.msg}${count > 1 ? ` (×${count})` : ""}`,
    )
    .join("\n");

const levelList = schema.array(schema.enum("debug", "info", "warn", "error"));
const filterArgs = schema.object({
  levels: schema.optional(levelList),
  text: schema.optional(schema.string()),
});

/** Whose log the Console shows: the edited App's, the Play App's, or the Editor App's own. */
export const LOG_SOURCES = ["game", "play", "editor"] as const;
export type LogSource = (typeof LOG_SOURCES)[number];
const SOURCE_NAMES: Readonly<Record<LogSource, (m: Messages) => string>> = {
  game: (m) => m.console.sourceGame,
  play: (m) => m.console.sourcePlay,
  editor: (m) => m.console.sourceEditor,
};

export interface ConsoleOptions {
  /** The cache of the App whose log `source` is. */
  readonly cache: (source: LogSource) => ProtocolCache;
  /** Whether the Play App runs, whose log shows from Play to Stop unless the Editor's was picked. */
  readonly playing: () => boolean;
  readonly surface: () => Optional<UiSurface>;
  readonly menus: Menus;
  readonly rebuild: () => void;
  readonly requestFrame: () => void;
}

/**
 * The Console Panel: the edited App's log as rows, alike records in a row collapsed to one with a
 * count, filtered by level and text, following the newest unless the user scrolled up.
 */
export function createConsole({
  cache: cacheOf,
  playing,
  surface,
  menus,
  rebuild,
  requestFrame,
}: ConsoleOptions) {
  let chosen: LogSource = "game";
  let played = false;
  /** The source shown: Play turns the Game's to the Play App's, and Stop turns it back. */
  const shownSource = (): LogSource => {
    const now = playing();
    if (now !== played) {
      played = now;
      if (now && chosen === "game") chosen = "play";
      if (!now && chosen === "play") chosen = "game";
    }
    return chosen;
  };
  const source = () => cacheOf(shownSource());
  let instance: Optional<string>;
  let groups: Group[] = [];
  /** The cursor up to which the cache's records are grouped; a clear starts the rows there. */
  let seen = 0;
  /** Where each App's log was last cleared, by Instance Id, so a source shown again stays cleared. */
  const clearedAt = new Map<Optional<string>, number>();
  let version = 0;
  const shown = new Set<LogLevel>(LEVELS.map((l) => l.level));
  let selection: Selection<number> = NO_SELECTION;
  /** Whether the list keeps to its newest row. */
  let follow = true;
  let lastHeight: Optional<number>;
  let registry: Optional<CommandRegistry>;
  let view: Optional<{
    readonly key: string;
    readonly rows: readonly Group[];
    readonly ids: readonly number[];
    readonly counts: Readonly<Record<LogLevel, number>>;
  }>;
  const list = createList<number>({
    panel: "console",
    key: LIST,
    rows: () => current().ids,
    get: () => selection,
    set(next) {
      selection = next;
      rebuild();
    },
    surface,
    rebuild,
    requestFrame,
    menus,
    menu: (row) =>
      row === null
        ? []
        : ["console.copy", "console.copy-all", "console.clear"].map((command) => ({ command })),
  });
  const filter = createFilter({
    panel: "console",
    key: FILTER,
    name: (m) => m.console.filter,
    surface,
    rebuild,
    focusList: () => list.focus(),
  });

  /** Groups the records the cache took in since the last call. */
  function sync() {
    const cache = source();
    if (cache.instance !== instance) {
      instance = cache.instance;
      groups = [];
      seen = clearedAt.get(instance) ?? 0;
      selection = NO_SELECTION;
      version++;
    }
    const end = cache.logStart + cache.log.length;
    for (let at = Math.max(seen, cache.logStart); at < end; at++) {
      const r = cache.log[at - cache.logStart] as LogRecord;
      const last = groups[groups.length - 1];
      if (
        last?.record.level === r.level &&
        last.record.source === r.source &&
        last.record.msg === r.msg
      ) {
        last.count++;
      } else groups.push({ seq: at, record: r, count: 1 });
      version++;
    }
    seen = Math.max(seen, end);
    // shortcut: keeps the newest 10k to 20k rows, as the cache keeps its records.
    if (groups.length >= 20_000) groups.splice(0, 10_000);
  }

  /** The rows the filters let through, and how many records of each level there are. */
  function current() {
    sync();
    const key = `${version}|${[...shown].join()}|${filter.text}`;
    if (view?.key === key) return view;
    const needle = filter.text.toLowerCase();
    const counts: Record<LogLevel, number> = { error: 0, warn: 0, info: 0, debug: 0 };
    const rows: Group[] = [];
    for (const g of groups) {
      const { level, msg, source } = g.record;
      counts[level] += g.count;
      if (!shown.has(level)) continue;
      if (
        needle !== "" &&
        !msg.toLowerCase().includes(needle) &&
        !source.toLowerCase().includes(needle)
      ) {
        continue;
      }
      rows.push(g);
    }
    view = { key, rows, ids: rows.map((g) => g.seq), counts };
    return view;
  }

  function copy(ctx: CommandContext, rows: readonly Group[]) {
    const copied = lines(rows);
    surface()?.copy(copied);
    ctx.status((m) => m.console.copied({ count: rows.length }));
    return { text: copied, count: rows.length };
  }

  function row(ctx: BuildContext, g: Group): UiNode {
    const { t, msg } = ctx;
    const r = g.record;
    const level = levelOf(r.level);
    const first = r.msg.split("\n", 1)[0] as string;
    const tint =
      r.level === "error"
        ? t.color.status.dangerMuted
        : r.level === "warn"
          ? t.color.status.warningMuted
          : undefined;
    const background = list.background(t, g.seq);
    return list.row(g.seq, {
      key: `row-${g.seq}`,
      role: "listitem",
      name: first,
      style: { padding: [0, 4], background: tint },
      children: [
        {
          key: "body",
          style: {
            flexGrow: 1,
            minWidth: 0,
            flexDirection: "row",
            alignItems: "center",
            gap: 8,
            padding: [0, 4],
            radius: t.radius.sm,
            background,
          },
          variants: rowHover(t, background),
          children: [
            {
              ...icon(level.icon, t.size.icon),
              key: "level",
              style: { flexShrink: 0, color: iconToneColor(t, level.tone) },
            },
            {
              key: "msg",
              style: {
                flexGrow: 1,
                flexShrink: 1,
                minWidth: 0,
                color: r.level === "debug" ? t.color.text.secondary : t.color.text.primary,
              },
              text: verbatim({ content: first, style: textStyle(t.type.mono) }),
            },
            ...(g.count > 1
              ? [
                  {
                    key: "count",
                    style: {
                      flexShrink: 0,
                      padding: [0, 6] as const,
                      radius: t.radius.sm,
                      background: tint ?? t.color.surface.raised,
                      color: t.color.text.secondary,
                    },
                    text: {
                      content: msg.console.repeated({ count: g.count }),
                      style: { ...textStyle(t.type.caption), family: "mono" },
                    },
                  },
                ]
              : []),
            {
              key: "source",
              style: { flexShrink: 0, color: t.color.text.tertiary },
              text: verbatim({ content: r.source, style: textStyle(t.type.caption) }),
            },
          ],
        },
      ],
    });
  }

  function toolbar(ctx: BuildContext, counts: Readonly<Record<LogLevel, number>>): UiNode {
    const { t, msg, fmt } = ctx;
    const caption = { ...textStyle(t.type.caption), family: "mono" };
    return {
      key: "console-toolbar",
      role: "toolbar",
      style: {
        height: t.size.toolbar,
        flexShrink: 0,
        flexDirection: "row",
        alignItems: "center",
        gap: 8,
        padding: [0, 8],
      },
      children: [
        filter.node(ctx, { maxWidth: 320 }),
        {
          key: "levels",
          style: { flexDirection: "row", alignItems: "center", gap: 2 },
          children: LEVELS.map(({ level, icon: name, tone, name: title }) => {
            const on = shown.has(level);
            return {
              key: `level-${level}`,
              role: "button",
              name: title(msg),
              states: { checked: on },
              tooltip: { title: title(msg) },
              style: {
                height: t.size.control,
                flexDirection: "row",
                alignItems: "center",
                gap: 4,
                padding: [0, 6],
                radius: t.radius.sm,
                background: on ? t.color.state.press : undefined,
                color: on ? t.color.text.secondary : t.color.text.disabled,
              },
              variants: {
                hover: {
                  background: on
                    ? composite(t.color.state.hover, t.color.state.press)
                    : t.color.state.hover,
                },
              },
              children: [
                {
                  ...icon(name, t.size.icon),
                  key: "icon",
                  style: { color: on ? iconToneColor(t, tone) : t.color.text.disabled },
                },
                {
                  key: "count",
                  text: verbatim({ content: fmt.integer(counts[level]), style: caption }),
                },
              ],
              onClick() {
                if (!shown.delete(level)) shown.add(level);
                rebuild();
              },
            };
          }),
        },
      ],
    };
  }

  return {
    /** Whose log the Console shows. */
    get source(): LogSource {
      return shownSource();
    },

    /** The Panel's content: the toolbar over the rows, or over what stands for none. */
    build(ctx: BuildContext): UiNode {
      const { t, msg } = ctx;
      const { rows, counts } = current();
      const body: UiNode =
        rows.length === 0
          ? emptyState(
              ctx,
              "console-empty",
              groups.length === 0 ? msg.console.empty : msg.console.noMatches,
            )
          : list.node(
              virtualList({
                key: LIST,
                count: rows.length,
                rowHeight: t.size.row,
                row: (i) => row(ctx, rows[i] as Group),
                style: { flexGrow: 1, flexBasis: 0, minHeight: 0 },
              }),
            );
      return {
        key: "console",
        style: { flexGrow: 1, flexDirection: "column", minHeight: 0 },
        children: [toolbar(ctx, counts), body],
      };
    },

    /** The Panel's actions on its tab strip: whose log shows, and Clear. */
    actions(ctx: BuildContext): readonly UiNode[] {
      const { t, msg } = ctx;
      const shown = shownSource();
      const sources: UiNode = {
        key: "console-sources",
        role: "group",
        name: msg.console.source,
        style: { flexDirection: "row", alignItems: "center", gap: 2 },
        children: LOG_SOURCES.map((id) => {
          const on = shown === id;
          const off = id === "play" && !playing();
          const name = SOURCE_NAMES[id](msg);
          return {
            key: `console-source-${id}`,
            role: "button",
            name,
            states: { checked: on, ...(off && { disabled: true }) },
            tooltip: {
              title: name,
              ...(off && { reason: msg.commands.availableWhilePlaying }),
            },
            style: {
              height: t.size.control,
              alignItems: "center",
              justifyContent: "center",
              padding: [0, 6],
              radius: t.radius.sm,
              background: on ? t.color.state.press : undefined,
              color: off
                ? t.color.text.disabled
                : on
                  ? t.color.text.primary
                  : t.color.text.secondary,
            },
            variants: off ? {} : { hover: { background: t.color.state.hover } },
            children: [
              {
                key: "label",
                text: { content: name, style: textStyle(t.type.caption) },
              },
            ],
            onClick: () =>
              void (off
                ? undefined
                : registry?.run("console.source", { source: id }, "button", false)),
          };
        }),
      };
      return [
        sources,
        iconButton(t, {
          key: "console-clear",
          icon: "delete",
          tooltip: ctx.commandTooltip("console.clear"),
          onClick: () => void registry?.run("console.clear", undefined, "button", false),
        }),
      ];
    },

    /**
     * Once a frame, before the UI is laid out: keeps the list on its newest row while it was there.
     */
    frame(): void {
      list.frame();
      const s = surface();
      if (!s) return;
      const box = s.tree.findKey(LIST);
      if (!box) {
        lastHeight = undefined;
        return;
      }
      const bottom = box.scrollHeight - box.height;
      const [, y] = s.tree.scrollPosition(box.id);
      // A list that grew since keeps following; one that did not tells where the user left it.
      if (box.scrollHeight === lastHeight) follow = y >= bottom - 1;
      else if (follow && y < bottom) {
        s.tree.scrollTo(box.id, 0, bottom);
        requestFrame();
      }
      lastHeight = box.scrollHeight;
    },

    /** Registers the Console's Editor Commands. */
    register(commands: CommandRegistry): void {
      registry = commands;
      commands.register({
        id: "console.filter",
        title: (m) => m.commands.consoleFilter,
        params: filterArgs,
        async run(ctx, args: SchemaValue<typeof filterArgs>) {
          if (args.levels) {
            shown.clear();
            for (const level of args.levels) shown.add(level);
          }
          if (args.text !== undefined) filter.text = args.text;
          await filter.focus(commands, ctx.source);
        },
      });
      commands.register({
        id: "console.source",
        title: (m) => m.commands.consoleSource,
        params: schema.object({ source: schema.enum(...LOG_SOURCES) }),
        ask: (ctx) =>
          ctx.quickPick({
            placeholder: (m) => m.console.searchSources,
            activeId: shownSource(),
            items: LOG_SOURCES.map((id) => ({
              id,
              label: SOURCE_NAMES[id],
              value: { source: id },
            })),
          }),
        run(_ctx, { source: next }: { source: LogSource }) {
          if (next === "play" && !playing()) {
            throw new Error(enUS.commands.availableWhilePlaying);
          }
          shownSource();
          chosen = next;
          rebuild();
        },
      });
      commands.register({
        id: "console.clear",
        title: (m) => m.commands.consoleClear,
        run() {
          sync();
          clearedAt.set(instance, seen);
          groups = [];
          selection = NO_SELECTION;
          version++;
          rebuild();
        },
      });
      commands.register({
        id: "console.copy",
        title: (m) => m.commands.consoleCopy,
        run(ctx) {
          const chosen = new Set(selection.ids);
          return copy(
            ctx,
            current().rows.filter((g) => chosen.has(g.seq)),
          );
        },
      });
      commands.register({
        id: "console.copy-all",
        title: (m) => m.commands.consoleCopyAll,
        run: (ctx) => copy(ctx, current().rows),
      });
      commands.register({
        id: "console.select-all",
        title: (m) => m.commands.consoleSelectAll,
        keys: ["Ctrl+A"],
        when: "focusedPanel == 'console' && !textInputFocus",
        run() {
          selection = selectionOf(current().ids);
          rebuild();
        },
      });
    },
  };
}

export type Console = ReturnType<typeof createConsole>;
