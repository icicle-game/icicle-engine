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
  type UiInteractionController,
  type UiNode,
  type UiTree,
  virtualList,
} from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import type { ProtocolCache } from "../cache.ts";
import type { CommandContext, CommandRegistry } from "../commands/registry.ts";
import { enUS, type Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";

const LIST = "console-list";
const FILTER = "console-filter";
const SHIFT = 1;
const CTRL = 2;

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
  readonly surface: () => Optional<{
    readonly tree: UiTree;
    readonly controller: UiInteractionController;
  }>;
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
  let text = "";
  let selected = new Set<number>();
  let anchor: Optional<number>;
  /** Whether the list keeps to its newest row. */
  let follow = true;
  let lastHeight: Optional<number>;
  /** The last arrow key extended the Selection. */
  let extending = false;
  let focusFilter = false;
  let registry: Optional<CommandRegistry>;
  let view: Optional<{
    readonly key: string;
    readonly rows: readonly Group[];
    readonly counts: Readonly<Record<LogLevel, number>>;
  }>;

  /** Groups the records the cache took in since the last call. */
  function sync() {
    const cache = source();
    if (cache.instance !== instance) {
      instance = cache.instance;
      groups = [];
      seen = clearedAt.get(instance) ?? 0;
      selected = new Set();
      anchor = undefined;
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
    const key = `${version}|${[...shown].join()}|${text}`;
    if (view?.key === key) return view;
    const needle = text.toLowerCase();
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
    view = { key, rows, counts };
    return view;
  }

  function select(seq: number, how: "replace" | "toggle" | "extend") {
    const rows = current().rows;
    const from = rows.findIndex((g) => g.seq === anchor);
    const to = rows.findIndex((g) => g.seq === seq);
    if (how === "extend" && from >= 0 && to >= 0) {
      const [a, b] = from < to ? [from, to] : [to, from];
      selected = new Set(rows.slice(a, b + 1).map((g) => g.seq));
    } else if (how === "toggle") {
      if (!selected.delete(seq)) selected.add(seq);
      anchor = seq;
    } else {
      selected = new Set([seq]);
      anchor = seq;
    }
    rebuild();
  }

  function copy(ctx: CommandContext, rows: readonly Group[]) {
    const copied = lines(rows);
    surface()?.controller.copy(copied);
    ctx.status((m) => m.console.copied({ count: rows.length }));
    return { text: copied, count: rows.length };
  }

  function row(ctx: BuildContext, g: Group, listFocused: boolean): UiNode {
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
    const background = selected.has(g.seq)
      ? listFocused
        ? t.color.selection.focused
        : t.color.selection.unfocused
      : tint;
    return {
      key: `row-${g.seq}`,
      role: "listitem",
      name: first,
      states: { selected: selected.has(g.seq) },
      style: {
        flexDirection: "row",
        alignItems: "center",
        gap: 8,
        padding: [0, 8],
        background,
      },
      variants: {
        hover: {
          background: background ? composite(t.color.state.hover, background) : t.color.state.hover,
        },
      },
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
          text: verbatim({
            content: first,
            style: {
              family: "mono",
              size: t.type.mono.fontSize,
              lineHeight: t.type.mono.lineHeight,
            },
          }),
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
                  style: {
                    family: "mono",
                    size: t.type.caption.fontSize,
                    lineHeight: t.type.caption.lineHeight,
                  },
                },
              },
            ]
          : []),
        {
          key: "source",
          style: { flexShrink: 0, color: t.color.text.tertiary },
          text: verbatim({
            content: r.source,
            style: {
              family: "ui",
              size: t.type.caption.fontSize,
              lineHeight: t.type.caption.lineHeight,
            },
          }),
        },
      ],
      onClick: (e) =>
        select(g.seq, e.modifiers & CTRL ? "toggle" : e.modifiers & SHIFT ? "extend" : "replace"),
      onFocus() {
        // Arrow keys move the Selection with the focus; a press selects on its click.
        if (surface()?.controller.state.modality === "keyboard") {
          select(g.seq, extending ? "extend" : "replace");
        }
      },
    };
  }

  function toolbar(ctx: BuildContext, counts: Readonly<Record<LogLevel, number>>): UiNode {
    const { t, msg, fmt } = ctx;
    const caption = {
      family: "mono",
      size: t.type.caption.fontSize,
      lineHeight: t.type.caption.lineHeight,
    };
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
        {
          key: "filter-box",
          style: {
            flexGrow: 1,
            flexShrink: 1,
            minWidth: 80,
            maxWidth: 320,
            height: t.size.control,
            flexDirection: "row",
            alignItems: "center",
            gap: 6,
            padding: [0, 8],
            radius: t.radius.sm,
            background: t.color.surface.input,
            border: { width: t.stroke.hairline, color: t.color.border.default },
          },
          children: [
            {
              ...icon("search", t.size.icon),
              key: "icon",
              style: { flexShrink: 0, color: t.color.text.tertiary },
            },
            {
              key: FILTER,
              role: "textbox",
              name: msg.console.filter,
              textInput: {
                value: text,
                placeholder: msg.console.filter,
                style: {
                  family: "ui",
                  size: t.type.body.fontSize,
                  lineHeight: t.type.body.lineHeight,
                },
                onChange(value) {
                  text = value;
                  rebuild();
                },
              },
              style: { flexGrow: 1, minWidth: 0, color: t.color.text.primary },
            },
          ],
        },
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
      const s = surface();
      const listFocused = s !== undefined && s.controller.focusedPanel(s.tree) === "console";
      const body: UiNode =
        rows.length === 0
          ? {
              key: "console-empty",
              style: {
                flexGrow: 1,
                alignItems: "center",
                justifyContent: "center",
                padding: t.size.pad.panel,
                color: t.color.text.tertiary,
              },
              children: [
                {
                  text: {
                    content: groups.length === 0 ? msg.console.empty : msg.console.noMatches,
                    style: {
                      family: "ui",
                      size: t.type.body.fontSize,
                      lineHeight: t.type.body.lineHeight,
                    },
                  },
                },
              ],
            }
          : {
              ...virtualList({
                key: LIST,
                count: rows.length,
                rowHeight: t.size.row,
                row: (i) => row(ctx, rows[i] as Group, listFocused),
                style: { flexGrow: 1, flexBasis: 0, minHeight: 0 },
              }),
              focusable: true,
              defaultFocus: true,
              onKeyDown(e) {
                extending = (e.modifiers & SHIFT) !== 0;
              },
            };
      return {
        key: "console",
        style: { flexGrow: 1, flexDirection: "column", minHeight: 0 },
        children: [toolbar(ctx, counts), body],
      };
    },

    /** The Panel's actions on its tab strip: whose log shows, and Clear. */
    actions({ t, msg }: BuildContext): readonly UiNode[] {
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
                text: {
                  content: name,
                  style: {
                    family: "ui",
                    size: t.type.caption.fontSize,
                    lineHeight: t.type.caption.lineHeight,
                  },
                },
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
        {
          key: "console-clear",
          role: "button",
          name: msg.commands.consoleClear,
          tooltip: { title: msg.commands.consoleClear, shortcut: "Ctrl+L" },
          style: {
            width: t.size.control,
            height: t.size.control,
            radius: t.radius.sm,
            alignItems: "center",
            justifyContent: "center",
            color: t.color.text.secondary,
          },
          variants: {
            hover: { background: t.color.state.hover, color: t.color.text.primary },
            press: { background: t.color.state.press, color: t.color.text.primary },
          },
          children: [{ ...icon("delete", t.size.icon), key: "icon" }],
          onClick: () => void registry?.run("console.clear", undefined, "button", false),
        },
      ];
    },

    /**
     * Once a frame, before the UI is laid out: keeps the list on its newest row while it was
     * there, and puts the focus in the filter box `console.filter` asked for.
     */
    frame(): void {
      const s = surface();
      if (!s) return;
      if (focusFilter) {
        const box = s.tree.findKey(FILTER);
        if (box) {
          s.controller.focus(s.tree, box.id);
          focusFilter = false;
        }
      }
      const list = s.tree.findKey(LIST);
      if (!list) {
        lastHeight = undefined;
        return;
      }
      const bottom = list.scrollHeight - list.height;
      const [, y] = s.tree.scrollPosition(list.id);
      // A list that grew since keeps following; one that did not tells where the user left it.
      if (list.scrollHeight === lastHeight) follow = y >= bottom - 1;
      else if (follow && y < bottom) {
        s.tree.scrollTo(list.id, 0, bottom);
        requestFrame();
      }
      lastHeight = list.scrollHeight;
    },

    /** Registers the Console's Editor Commands. */
    register(commands: CommandRegistry): void {
      registry = commands;
      const inConsole = "focusedPanel == 'console' && !textInputFocus";
      commands.register({
        id: "console.filter",
        title: (m) => m.commands.consoleFilter,
        keys: ["Ctrl+F"],
        when: "focusedPanel == 'console'",
        params: filterArgs,
        async run(ctx, args: SchemaValue<typeof filterArgs>) {
          if (args.levels) {
            shown.clear();
            for (const level of args.levels) shown.add(level);
          }
          if (args.text !== undefined) text = args.text;
          await commands.run("panel.focus.console", undefined, ctx.source, false);
          focusFilter = true;
          rebuild();
          requestFrame();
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
        keys: ["Ctrl+L"],
        when: "focusedPanel == 'console'",
        run() {
          sync();
          clearedAt.set(instance, seen);
          groups = [];
          selected = new Set();
          anchor = undefined;
          version++;
          rebuild();
        },
      });
      commands.register({
        id: "console.copy",
        title: (m) => m.commands.consoleCopy,
        keys: ["Ctrl+C"],
        when: inConsole,
        run: (ctx) =>
          copy(
            ctx,
            current().rows.filter((g) => selected.has(g.seq)),
          ),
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
        when: inConsole,
        run() {
          selected = new Set(current().rows.map((g) => g.seq));
          rebuild();
        },
      });
    },
  };
}

export type Console = ReturnType<typeof createConsole>;
