import type { JsonValue, Optional } from "@icicle-engine/core";
import {
  type DesignTokens,
  type IconName,
  icon,
  resolveDesignTokens,
  type ThemeDefinition,
  type ThemeEntry,
  type UiColor,
  type UiNode,
  type UiText,
  type UiTree,
} from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import { keymapConflicts, parseChord } from "../commands/keymap.ts";
import type { CommandRegistry, EditorCommand } from "../commands/registry.ts";
import { createFields } from "../fields/fields.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { MenuCommand, Menus } from "../menus/menu.ts";
import { modal } from "../menus/overlays.ts";
import { type Appearance, UI_SCALES } from "../preferences.ts";
import { UPSCALERS } from "../status-bar.ts";
import type { StatusFeed } from "../status-feed.ts";
import {
  ANGLE_STEPS,
  DEFAULT_SPEED,
  SHOW,
  SHOW_TITLES,
  SNAP_STEPS,
  VIEW_MODES,
  type ViewMode,
  type ViewportState,
} from "../viewport/viewport.ts";

/** The pages of Settings, in the order its page list shows them. */
export const SETTINGS_PAGES = ["appearance", "keymap", "viewport", "upscaling"] as const;
export type SettingsPage = (typeof SETTINGS_PAGES)[number];

/** What Settings reads and runs outside itself; every change it makes is an Editor Command. */
export interface SettingsHost {
  readonly registry: CommandRegistry;
  readonly menus: Menus;
  appearance(): Appearance;
  themes(): readonly ThemeEntry[];
  /** The Language dropdown's choices, as the View menu lists them. */
  languages(): readonly MenuCommand[];
  /** The laid-out tree, which the fields measure their labels in. */
  surface(): Optional<{ readonly tree: UiTree }>;
  /** A command's Shortcuts in effect, the user's or its defaults. */
  keysOf(command: EditorCommand<never>): readonly string[];
  /** Whether the user's Keymap replaces the command's Shortcuts. */
  rebound(id: string): boolean;
  viewport(): ViewportState;
  /** Whether Play brings Game to the front, the `[play] focusGameView` setting. */
  focusGameView(): boolean;
  /** What main tells of its GPU and upscaling. */
  readonly feed: Pick<StatusFeed, "gpu" | "upscaler" | "upscaling">;
  /** Why main last refused an upscaling request. */
  upscalingError(): Optional<string>;
  rebuild(): void;
}

/** The upscalers `viewport.upscaling` asks for; main refuses one it does not have. */
export const UPSCALER_CHOICES = [
  "auto",
  "wgsl-fsr",
  "wgsl-fsr1",
  "fsr3",
  "fsr4",
  "dlss",
  "xess",
  "directsr",
  "metalfx",
] as const;
export const UPSCALE_QUALITIES = [
  "nativeAA",
  "ultraQuality",
  "quality",
  "balanced",
  "performance",
  "ultraPerformance",
] as const;
const QUALITY_NAMES: Readonly<Record<(typeof UPSCALE_QUALITIES)[number], (m: Messages) => string>> =
  {
    nativeAA: (m) => m.settings.qualityNativeAa,
    ultraQuality: (m) => m.settings.qualityUltraQuality,
    quality: (m) => m.settings.qualityQuality,
    balanced: (m) => m.settings.qualityBalanced,
    performance: (m) => m.settings.qualityPerformance,
    ultraPerformance: (m) => m.settings.qualityUltraPerformance,
  };
const upscalerName = (m: Messages, backend: string) =>
  backend === "auto" ? m.settings.upscalerAuto : (UPSCALERS[backend] ?? backend);

export interface Settings {
  /** Opens Settings on `page`, Appearance by default, or moves an open one there. */
  open(page?: Optional<SettingsPage>): undefined;
  readonly isOpen: boolean;
  /** Its modal, nothing while it is closed. */
  node(ctx: BuildContext): Optional<UiNode>;
}

const PAGE_ICONS: Readonly<Record<SettingsPage, IconName>> = {
  appearance: "theme",
  keymap: "keyboard",
  viewport: "viewport",
  upscaling: "scale",
};
const PAGE_TITLES: Readonly<Record<SettingsPage, (m: Messages) => string>> = {
  appearance: (m) => m.settings.pageAppearance,
  keymap: (m) => m.settings.pageKeymap,
  viewport: (m) => m.settings.pageViewport,
  upscaling: (m) => m.settings.pageUpscaling,
};

const WIDTH = 800;
const HEIGHT = 600;
/** The least room Settings leaves between itself and the window's edges. */
const MARGIN = 16;
const NAV = 200;
/** The label column of a page's fields. */
const LABEL = 200;
const CARD = { width: 168, preview: 76 };

type TypeToken = DesignTokens["type"]["body"];

const WEIGHTS = { normal: 400, semibold: 500, bold: 600 } as const;
const textOf = (token: TypeToken, content: string): UiText => ({
  content,
  style: {
    family: token.fontFamily === "mono" ? "mono" : "ui",
    size: token.fontSize,
    lineHeight: token.lineHeight,
    weight: WEIGHTS[token.fontWeight as keyof typeof WEIGHTS] ?? 400,
  },
});

/** Each Theme's tokens for its card, derived once per definition. */
const previewTokens = new WeakMap<ThemeDefinition, DesignTokens>();

export function createSettings(host: SettingsHost): Settings {
  const fields = createFields({
    rebuild: () => host.rebuild(),
    surface: () => host.surface(),
    labelWidth: LABEL,
  });
  let open = false;
  let page: SettingsPage = "appearance";
  /** The Keymap page's search, which takes the focus when Settings opens on that page. */
  let query = "";
  let focusSearch = false;
  /** The command whose row waits for a Shortcut to be pressed. */
  let recording: Optional<string>;
  /** Searching by a pressed Shortcut in place of text, and the one pressed. */
  let byKeys = false;
  let pressedKeys: Optional<string>;
  /** A pressed Shortcut other commands use, waiting for the user to say what to do. */
  let pending: Optional<{ readonly id: string; readonly chord: string; readonly others: string[] }>;
  const run = (id: string, args?: JsonValue) => void host.registry.run(id, args, "button", true);
  const close = () => {
    open = false;
    host.rebuild();
  };
  /** Esc stops recording, drops a conflict or ends the Shortcut search first, then closes. */
  const cancel = () => {
    if (recording === undefined && pending === undefined && !byKeys) return close();
    if (recording === undefined && pending === undefined) {
      byKeys = false;
      pressedKeys = undefined;
      focusSearch = true;
    }
    recording = undefined;
    pending = undefined;
    host.rebuild();
  };

  /** The commands the Keymap lists, with their Shortcuts in effect or `keys` for `id`. */
  const bindings = (id?: string, keys?: readonly string[]) =>
    host.registry
      .list()
      .filter((c) => c.palette !== false)
      .map((c) => ({ id: c.id, keys: c.id === id && keys ? keys : host.keysOf(c), when: c.when }));
  /** The commands `chord` would conflict with were it `id`'s only Shortcut. */
  const conflictsOf = (id: string, chord: string) =>
    keymapConflicts(bindings(id, [chord]))
      .filter((c) => c.chord === chord && c.ids.includes(id))
      .map((c) => (c.ids[0] === id ? c.ids[1] : c.ids[0]));
  /** Binds a pressed Shortcut, or holds it while it conflicts. */
  const record = (id: string, chord: string) => {
    recording = undefined;
    const others = conflictsOf(id, chord);
    if (others.length === 0) run("keymap.set", { command: id, keys: [chord] });
    else pending = { id, chord, others };
    host.rebuild();
  };
  /** Binds the pending Shortcut, first taking it from the others when `steal`. */
  const resolve = (steal: boolean) => {
    if (!pending) return;
    const { id, chord, others } = pending;
    pending = undefined;
    if (steal) {
      for (const other of others) {
        const command = host.registry.get(other);
        if (command) {
          const keys = host.keysOf(command).filter((k) => k !== chord);
          run("keymap.set", { command: other, keys });
        }
      }
    }
    run("keymap.set", { command: id, keys: [chord] });
    host.rebuild();
  };

  function build(ctx: BuildContext): UiNode {
    const { t, msg } = ctx;
    const { width, height } = host.surface()?.tree ?? { width: WIDTH, height: HEIGHT };
    const ring = { outline: { width: t.stroke.focus, offset: 0, color: t.color.focus.ring } };
    const label = (key: string, token: TypeToken, content: string, color?: UiColor): UiNode => ({
      key,
      text: textOf(token, content),
      ...(color && { style: { color } }),
    });
    const iconNode = (key: string, name: IconName, color?: UiColor): UiNode => ({
      ...icon(name, t.size.icon),
      key,
      ...(color && { style: { color } }),
    });

    /** A labeled line of a page: its label and hint on the left, its control on the right. */
    const row = (key: string, name: string, control: UiNode, hint?: string): UiNode => ({
      key,
      style: {
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        gap: t.space[4],
        minHeight: t.space[8] + t.space[1],
      },
      children: [
        {
          key: "label",
          style: { flexDirection: "column", flexShrink: 1, minWidth: 0 },
          children: [
            label("name", t.type.body, name, t.color.text.primary),
            ...(hint === undefined
              ? []
              : [label("hint", t.type.caption, hint, t.color.text.tertiary)]),
          ],
        },
        control,
      ],
    });

    /** A secondary button; one that cannot run says why in its Tooltip. */
    const secondaryButton = (
      key: string,
      name: string,
      press: () => void,
      reason?: string,
    ): UiNode => ({
      key,
      role: "button",
      name,
      ...(reason !== undefined && {
        states: { disabled: true },
        tooltip: { title: name, reason },
      }),
      style: {
        flexShrink: 0,
        height: t.size.control,
        padding: [0, t.component.button.padX],
        alignItems: "center",
        justifyContent: "center",
        radius: t.radius.sm,
        background: t.component.button.fill,
        color: reason === undefined ? t.component.button.text : t.color.text.disabled,
      },
      variants:
        reason === undefined
          ? {
              hover: { background: t.component.button.hover },
              press: { background: t.component.button.press },
              focusVisible: ring,
            }
          : {},
      ...(reason === undefined && { onClick: press }),
      children: [label("label", t.type.body, name)],
    });

    const section = (key: string, title: string, children: readonly UiNode[]): UiNode => ({
      key,
      style: { flexDirection: "column", gap: t.space[1] },
      children: [label("title", t.type.heading, title, t.color.text.primary), ...children],
    });

    /** A Theme drawn small in its own tokens: the app, two islands, text, a selection and the accent. */
    const preview = (entry: ThemeEntry): UiNode => {
      const def = entry.definition;
      if (!def) {
        return {
          key: "preview",
          style: {
            height: CARD.preview,
            alignItems: "center",
            justifyContent: "center",
            background: t.color.surface.control,
          },
          children: [iconNode("icon", "error", t.color.status.danger)],
        };
      }
      let pt = previewTokens.get(def);
      if (!pt) {
        pt = resolveDesignTokens({ theme: def, density: "default", reduceMotion: true });
        previewTokens.set(def, pt);
      }
      const c = pt.color;
      const bar = (
        key: string,
        width: number | `${number}%`,
        color: UiColor,
        height = 4,
      ): UiNode => ({
        key,
        style: { width, height, radius: t.radius.full, background: color },
      });
      const island = (key: string, children: UiNode[], grow: number): UiNode => ({
        key,
        style: {
          flexGrow: grow,
          flexBasis: 0,
          flexDirection: "column",
          gap: 5,
          padding: 6,
          radius: 4,
          background: c.surface.panel,
        },
        children,
      });
      return {
        key: "preview",
        style: {
          height: CARD.preview,
          flexDirection: "row",
          gap: 4,
          padding: [14, 4, 4, 4],
          background: c.surface.app,
        },
        children: [
          island(
            "side",
            [
              bar("a", "70%", c.text.secondary),
              {
                key: "selected",
                style: { height: 8, radius: 2, padding: [2, 3], background: c.selection.focused },
                children: [bar("text", "80%", c.text.primary)],
              },
              bar("b", "60%", c.text.tertiary),
              bar("c", "75%", c.text.tertiary),
            ],
            2,
          ),
          island(
            "main",
            [
              bar("tab", 18, c.accent.base, 2),
              bar("heading", "55%", c.text.primary),
              bar("line", "85%", c.text.secondary),
              bar("line2", "65%", c.text.tertiary),
              {
                key: "actions",
                style: { flexDirection: "row", gap: 4, margin: [2, 0, 0, 0] },
                children: [
                  bar("primary", 22, c.accent.solid, 8),
                  bar("control", 18, c.surface.control, 8),
                ],
              },
            ],
            3,
          ),
        ],
      };
    };

    const appearance = (): UiNode[] => {
      const now = host.appearance();
      const diagnostics = (entry: ThemeEntry) =>
        entry.diagnostics
          .map((d) => {
            const text = msg.themeDiagnostics[d.code](d.params);
            return d.path === "" ? text : msg.settings.diagnosticAt({ path: d.path, text });
          })
          .join("\n");
      const card = (entry: ThemeEntry): UiNode => {
        const on = now.theme === entry.id;
        const broken = !entry.definition;
        const status: Optional<[IconName, UiColor]> =
          entry.status === "broken"
            ? ["error", t.color.status.danger]
            : entry.status === "warnings"
              ? ["warning", t.color.status.warning]
              : undefined;
        return {
          key: entry.id,
          role: "radio",
          name: entry.name,
          states: { checked: on, selected: on, ...(broken && { disabled: true }) },
          ...(entry.diagnostics.length > 0 && {
            tooltip: {
              title: entry.name,
              description: diagnostics(entry),
              ...(broken && { reason: msg.commands.themeUnusable }),
            },
          }),
          style: {
            width: CARD.width,
            flexDirection: "column",
            overflow: "clip",
            radius: t.radius.md,
            border: {
              width: t.stroke.hairline,
              color: on ? t.color.border.strong : t.color.border.subtle,
            },
          },
          variants: {
            hover: { border: { width: 1, color: t.color.border.strong } },
            focusVisible: ring,
          },
          ...(!broken && { onClick: () => run("view.theme", { theme: entry.id }) }),
          children: [
            preview(entry),
            {
              key: "label",
              style: {
                flexDirection: "row",
                alignItems: "center",
                gap: t.space[1],
                height: t.size.fieldRow,
                padding: [0, t.space[2]],
                color: broken ? t.color.text.disabled : t.color.text.primary,
                ...(on && { background: t.color.state.press }),
              },
              children: [
                {
                  key: "name",
                  style: { flexGrow: 1, flexShrink: 1, minWidth: 0, overflow: "clip" },
                  children: [{ key: "text", text: verbatim(textOf(t.type.body, entry.name)) }],
                },
                ...(entry.source === "user"
                  ? [
                      label(
                        "custom",
                        t.type.caption,
                        msg.settings.customTheme,
                        t.color.text.tertiary,
                      ),
                    ]
                  : []),
                ...(status ? [iconNode("status", status[0], status[1])] : []),
                ...(on ? [iconNode("check", "check", t.color.text.primary)] : []),
              ],
            },
          ],
        };
      };
      const command = (id: string) => host.registry.get(id);
      const newTheme = command("view.new-theme");
      const editTheme = command("view.edit-theme");
      return [
        commandChoice("language", msg.settings.language, host.languages()),
        section("themes", msg.settings.theme, [
          {
            key: "cards",
            role: "radiogroup",
            name: msg.settings.theme,
            style: {
              flexDirection: "row",
              flexWrap: "wrap",
              gap: t.space[3],
              padding: [t.space[2], 0],
            },
            children: host.themes().map(card),
          },
          {
            key: "theme-actions",
            style: { flexDirection: "row", gap: t.space[2] },
            children: [
              ...(editTheme
                ? [
                    // The Theme Editor is a Panel whose preview is the whole Editor, so Settings
                    // gets out of its way.
                    secondaryButton("edit-theme", editTheme.title(msg), () => {
                      close();
                      run("view.edit-theme", { theme: now.theme });
                    }),
                  ]
                : []),
              ...(newTheme
                ? [secondaryButton("new-theme", newTheme.title(msg), () => run("view.new-theme"))]
                : []),
              secondaryButton(
                "open-themes-folder",
                msg.settings.openThemesFolder,
                () => run("view.open-themes-folder"),
                command("view.open-themes-folder")?.enabled?.(
                  host.registry.context("button", true),
                )?.(msg),
              ),
            ],
          },
        ]),
        choice(
          "density",
          msg.settings.density,
          ["default", "compact"] as const,
          now.density,
          (m, d) => (d === "default" ? m.settings.densityDefault : m.settings.densityCompact),
          "view.density",
          (density) => ({ density }),
        ),
        choice(
          "ui-scale",
          msg.settings.uiScale,
          UI_SCALES,
          now.uiScale,
          (m, ratio) => m.shell.uiScale({ ratio }),
          "view.ui-scale",
          (scale) => ({ scale }),
        ),
        hinted(
          flag(
            "reduce-motion",
            msg.settings.reduceMotion,
            now.reduceMotion,
            "view.reduce-motion",
            "enabled",
          ),
          msg.settings.reduceMotionHint,
        ),
      ];
    };

    const keymap = (): UiNode[] => {
      const q = query.trim().toLowerCase();
      const listed = host.registry.list().filter((c) => c.palette !== false);
      const clashes = keymapConflicts(bindings());
      const titleOf = (id: string) => host.registry.get(id)?.title(msg) ?? id;
      const keyText = (key: string, chord: string, color: UiColor): UiNode => ({
        key,
        text: verbatim(textOf(t.type.caption, chord)),
        style: { color },
      });
      const row = (c: EditorCommand<never>): UiNode => {
        const title = c.title(msg);
        const keys = host.keysOf(c);
        const clash = clashes.filter((x) => x.ids.includes(c.id));
        const waiting = pending?.id === c.id ? pending : undefined;
        const tiny = (key: string, name: string, glyph: IconName, press: () => void): UiNode => ({
          key,
          role: "button",
          name,
          tooltip: { title: name },
          style: {
            width: 20,
            height: 20,
            alignItems: "center",
            justifyContent: "center",
            radius: t.radius.sm,
            color: t.color.text.tertiary,
          },
          variants: { hover: { background: t.color.state.hover, color: t.color.text.primary } },
          onClick: press,
          children: [{ ...icon(glyph, t.size.iconSm), key: "icon" }],
        });
        return {
          key: c.id,
          role: "listitem",
          name: title,
          states: { selected: recording === c.id || waiting !== undefined },
          style: {
            flexDirection: "column",
            padding: [0, t.space[2]],
            radius: t.radius.sm,
            ...((recording === c.id || waiting) && { background: t.color.state.press }),
          },
          variants: { hover: { background: t.color.state.hover }, focusVisible: ring },
          onClick() {
            pending = undefined;
            recording = c.id;
            host.rebuild();
          },
          onKeyDown(e) {
            if (recording !== c.id) {
              if (e.chord !== "Enter") return;
              e.stop();
              pending = undefined;
              recording = c.id;
              host.rebuild();
              return;
            }
            // A modifier alone is no Shortcut yet; wait for the key it holds down.
            const chord = parseChord(e.chord);
            if (chord === undefined) return;
            e.stop();
            record(c.id, chord);
          },
          children: [
            {
              key: "line",
              style: {
                flexDirection: "row",
                alignItems: "center",
                gap: t.space[2],
                height: t.size.fieldRow,
              },
              children: [
                {
                  key: "title",
                  style: { flexShrink: 1, minWidth: 0, overflow: "clip" },
                  children: [label("text", t.type.body, title, t.color.text.primary)],
                },
                {
                  key: "id",
                  style: { flexGrow: 1, flexShrink: 1, minWidth: 0, overflow: "clip" },
                  children: [
                    {
                      key: "text",
                      text: verbatim(textOf(t.type.caption, c.id)),
                      style: { color: t.color.text.tertiary },
                    },
                  ],
                },
                ...(clash.length > 0
                  ? [
                      {
                        ...iconNode("conflict", "warning", t.color.status.warning),
                        tooltip: {
                          title: msg.settings.keymapConflicts,
                          description: clash
                            .map((x) =>
                              msg.settings.usedBy({
                                chord: x.chord,
                                name: titleOf(x.ids[0] === c.id ? x.ids[1] : x.ids[0]),
                              }),
                            )
                            .join("\n"),
                        },
                      },
                    ]
                  : []),
                {
                  key: "keys",
                  style: { flexDirection: "row", gap: t.space[3], flexShrink: 0 },
                  children:
                    recording === c.id
                      ? [
                          label(
                            "prompt",
                            t.type.caption,
                            msg.settings.pressShortcut,
                            t.color.text.primary,
                          ),
                        ]
                      : keys.map((k, i) => keyText(`k${i}`, k, t.color.text.secondary)),
                },
                ...(host.rebound(c.id)
                  ? [
                      tiny("reset", msg.common.resetToDefault, "reset", () =>
                        run("keymap.reset", { command: c.id }),
                      ),
                    ]
                  : []),
              ],
            },
            ...(waiting
              ? [
                  {
                    key: "conflict",
                    style: {
                      flexDirection: "row",
                      alignItems: "center",
                      flexWrap: "wrap",
                      gap: t.space[2],
                      padding: [0, 0, t.space[2], 0],
                    },
                    children: [
                      {
                        key: "why",
                        style: { flexGrow: 1, flexShrink: 1, minWidth: 0 },
                        children: [
                          label(
                            "text",
                            t.type.caption,
                            msg.settings.usedBy({
                              chord: waiting.chord,
                              name: titleOf(waiting.others[0] as string),
                            }),
                            t.color.status.warning,
                          ),
                        ],
                      },
                      secondaryButton("bind-anyway", msg.common.bindAnyway, () => resolve(false)),
                      secondaryButton("bind-and-remove", msg.common.bindAndRemove, () =>
                        resolve(true),
                      ),
                      secondaryButton("cancel", msg.common.cancel, cancel),
                    ],
                  } satisfies UiNode,
                ]
              : []),
          ],
        };
      };
      const matches = (c: EditorCommand<never>) =>
        byKeys
          ? pressedKeys === undefined || host.keysOf(c).includes(pressedKeys)
          : q === "" ||
            c.title(msg).toLowerCase().includes(q) ||
            c.id.includes(q) ||
            host.keysOf(c).some((k) => k.toLowerCase().includes(q));
      const inputLook = {
        flexGrow: 1,
        height: t.component.input.height,
        padding: [0, t.space[2]],
        radius: t.component.input.radius,
        background: t.component.input.fill,
        border: { width: t.stroke.hairline, color: t.component.input.border },
        color: t.component.input.text,
      } as const;
      /** In place of the search box while searching by Shortcut: takes the next one pressed. */
      const keysBox: UiNode = {
        key: "search-keys",
        name: msg.settings.searchByShortcut,
        focusable: true,
        autoFocus: true,
        style: { ...inputLook, flexDirection: "row", alignItems: "center", ...ring },
        onKeyDown(e) {
          // A modifier alone is no Shortcut yet.
          const chord = parseChord(e.chord);
          if (chord === undefined) return;
          e.stop();
          pressedKeys = chord;
          host.rebuild();
        },
        children: [
          pressedKeys === undefined
            ? label("text", t.type.body, msg.settings.pressShortcut, t.color.text.tertiary)
            : {
                key: "text",
                text: verbatim(textOf(t.type.body, pressedKeys)),
                style: { color: t.color.text.primary },
              },
        ],
      };
      const rows = listed.filter(matches).map(row);
      return [
        {
          key: "tools",
          style: { flexDirection: "row", alignItems: "center", gap: t.space[2], flexShrink: 0 },
          children: [
            byKeys
              ? keysBox
              : {
                  key: "search",
                  role: "textbox",
                  name: msg.settings.searchKeymap,
                  ...(focusSearch && { autoFocus: true }),
                  textInput: {
                    value: query,
                    placeholder: msg.settings.searchKeymap,
                    style: {
                      family: "ui",
                      size: t.type.body.fontSize,
                      lineHeight: t.type.body.lineHeight,
                    },
                    selectionColor: t.color.selection.focused,
                    onChange(value) {
                      query = value;
                      host.rebuild();
                    },
                  },
                  style: {
                    flexGrow: 1,
                    height: t.component.input.height,
                    padding: [0, t.space[2]],
                    radius: t.component.input.radius,
                    background: t.component.input.fill,
                    border: { width: t.stroke.hairline, color: t.component.input.border },
                    color: t.component.input.text,
                  },
                  variants: {
                    hover: { border: { width: 1, color: t.component.input.borderHover } },
                  },
                },
            {
              key: "by-keys",
              role: "button",
              name: msg.settings.searchByShortcut,
              tooltip: { title: msg.settings.searchByShortcut },
              states: { checked: byKeys },
              style: {
                width: t.size.control,
                height: t.size.control,
                flexShrink: 0,
                alignItems: "center",
                justifyContent: "center",
                radius: t.radius.sm,
                color: byKeys ? t.color.accent.base : t.color.text.secondary,
                ...(byKeys && { background: t.color.state.press }),
              },
              variants: { hover: { background: t.color.state.hover, color: t.color.text.primary } },
              onClick() {
                byKeys = !byKeys;
                pressedKeys = undefined;
                focusSearch = !byKeys;
                host.rebuild();
              },
              children: [{ ...icon("keyboard", t.size.icon), key: "icon" }],
            },
            secondaryButton("reset-all", msg.common.resetAll, () => run("keymap.reset", {})),
          ],
        },
        label("hint", t.type.caption, msg.settings.keymapHint, t.color.text.tertiary),
        {
          key: "list",
          role: "list",
          name: msg.settings.pageKeymap,
          style: {
            flexDirection: "column",
            flexGrow: 1,
            minHeight: 0,
            overflow: "scroll",
            scrollAxis: "y",
          },
          children:
            rows.length > 0
              ? rows
              : [
                  label(
                    "empty",
                    t.type.body,
                    msg.settings.noMatchingShortcuts,
                    t.color.text.tertiary,
                  ),
                ],
        },
      ];
    };

    /** A dropdown field whose choices each run `command` with their args. */
    const choice = <T extends string | number>(
      key: string,
      name: string,
      values: readonly T[],
      current: T,
      text: (m: Messages, value: T) => string,
      command: string,
      args: (value: T) => JsonValue,
    ) =>
      commandChoice(
        key,
        name,
        values.map((value) => ({
          command,
          key: String(value),
          args: args(value),
          label: (m: Messages) => text(m, value),
          checked: () => value === current,
        })),
      );
    /** A dropdown field of menu choices: it shows the checked one, and a pick runs its command. */
    function commandChoice(key: string, name: string, items: readonly MenuCommand[]): UiNode {
      const keyOf = (c: MenuCommand) => c.key ?? c.command;
      const current = items.find((c) => c.checked?.());
      return fields.dropdown(ctx, {
        key,
        label: name,
        value: current ? keyOf(current) : "",
        options: items.map((c) => ({
          value: keyOf(c),
          label: c.label?.(msg) ?? host.registry.get(c.command)?.title(msg) ?? keyOf(c),
        })),
        onEdit(e) {
          if (e.phase !== "set") return;
          const picked = items.find((c) => keyOf(c) === e.apply(""));
          if (picked && picked !== current) run(picked.command, picked.args);
        },
      });
    }
    /** A switch field for a command that takes whether it is on. */
    const flag = (key: string, name: string, on: boolean, command: string, arg: string) =>
      fields.toggle(ctx, {
        key,
        label: name,
        value: on,
        onEdit: (e) => run(command, { [arg]: e.apply(on) }),
      });
    /** A field with a caption under it, such as what the setting does. */
    const hinted = (field: UiNode, hint: string): UiNode => ({
      key: `${field.key}-hinted`,
      style: { flexDirection: "column" },
      children: [
        field,
        {
          key: "hint",
          style: { padding: [0, t.size.pad.panel, 0, t.size.pad.panel + LABEL] },
          children: [label("text", t.type.caption, hint, t.color.text.tertiary)],
        },
      ],
    });

    const viewport = (): UiNode[] => {
      const v = host.viewport();
      const mode = (v.viewports[v.focusedCell]?.mode ?? "lit") as ViewMode;
      const speed = v.viewports[v.focusedCell]?.camera?.speed ?? DEFAULT_SPEED;
      return [
        label("hint", t.type.caption, msg.settings.viewportHint, t.color.text.tertiary),
        choice(
          "view-mode",
          msg.settings.viewMode,
          Object.keys(VIEW_MODES) as ViewMode[],
          mode,
          (m, value) => VIEW_MODES[value](m),
          "viewport.view-mode",
          (value) => ({ mode: value }),
        ),
        fields.number(ctx, {
          key: "camera-speed",
          label: msg.settings.cameraSpeed,
          value: speed,
          number: { min: 0.05, max: 200, unit: "m/s" },
          onEdit(e) {
            if (e.phase === "set" || e.phase === "step" || e.phase === "end")
              run("viewport.camera-speed", { speed: e.apply(speed) });
          },
        }),
        section("snapping", msg.settings.snapping, [
          flag("snap", msg.viewport.snap, v.snap.move.enabled, "viewport.toggle-snap", "enabled"),
          choice(
            "snap-step",
            msg.settings.snapStep,
            SNAP_STEPS,
            v.snap.move.step,
            (m, value) => m.viewport.meters({ value }),
            "viewport.snap-step",
            (step) => ({ step }),
          ),
          flag(
            "angle-snap",
            msg.viewport.angleSnap,
            v.snap.rotate.enabled,
            "viewport.toggle-angle-snap",
            "enabled",
          ),
          choice(
            "angle-snap-step",
            msg.settings.angleSnapStep,
            ANGLE_STEPS,
            v.snap.rotate.step,
            (m, value) => m.viewport.degrees({ value }),
            "viewport.angle-snap-step",
            (step) => ({ step }),
          ),
        ]),
        section(
          "show",
          msg.viewport.show,
          SHOW.map((f) =>
            flag(f, SHOW_TITLES[f](msg), v.show[f], `viewport.toggle-${f}`, "visible"),
          ),
        ),
        section("play", msg.settings.play, [
          flag(
            "focus-game-view",
            msg.commands.playFocusGameView,
            host.focusGameView(),
            "play.toggle-focus-game-view",
            "enabled",
          ),
        ]),
      ];
    };

    const upscaling = (): UiNode[] => {
      const { feed } = host;
      const requested = feed.upscaling;
      if (!requested) {
        return [label("none", t.type.body, msg.settings.noUpscaling, t.color.text.tertiary)];
      }
      const error = host.upscalingError();
      const value = (key: string, name: string, shown: string, color = t.color.text.secondary) =>
        row(key, name, {
          key: "value",
          text: verbatim(textOf(t.type.body, shown)),
          style: { color, flexShrink: 0 },
        });
      const running = feed.upscaler;
      return [
        flag(
          "enabled",
          msg.settings.upscalingEnabled,
          requested.enabled,
          "viewport.upscaling",
          "enabled",
        ),
        choice(
          "upscaler",
          msg.settings.upscaler,
          UPSCALER_CHOICES as readonly string[],
          requested.backend,
          upscalerName,
          "viewport.upscaling",
          (backend) => ({ enabled: true, backend }),
        ),
        ...(error === undefined
          ? []
          : [
              {
                key: "error",
                style: { flexDirection: "row", gap: t.space[2], alignItems: "start" },
                children: [
                  iconNode("icon", "error", t.color.status.danger),
                  {
                    key: "text",
                    text: verbatim(textOf(t.type.caption, error)),
                    style: { color: t.color.status.danger, flexShrink: 1 },
                  },
                ],
              } satisfies UiNode,
            ]),
        choice(
          "quality",
          msg.settings.quality,
          UPSCALE_QUALITIES as readonly string[],
          requested.quality,
          (m, q) => QUALITY_NAMES[q as (typeof UPSCALE_QUALITIES)[number]]?.(m) ?? q,
          "viewport.upscaling",
          (quality) => ({ enabled: true, quality }),
        ),
        value(
          "running",
          msg.settings.upscalingRunning,
          running
            ? msg.shell.upscaling({
                name: upscalerName(msg, running.backend),
                ratio: running.renderScale,
              })
            : msg.settings.upscalingOff,
        ),
        ...(feed.gpu
          ? [
              value(
                "gpu",
                msg.shell.gpuTitle,
                feed.gpu.software
                  ? msg.shell.softwareAdapter({ name: feed.gpu.name })
                  : msg.shell.gpu({ name: feed.gpu.name, tier: feed.gpu.tier }),
                feed.gpu.software ? t.color.status.warning : t.color.text.secondary,
              ),
            ]
          : []),
      ];
    };

    const pages: Readonly<Record<SettingsPage, () => UiNode[]>> = {
      appearance,
      keymap,
      viewport,
      upscaling,
    };

    const tab = (p: SettingsPage): UiNode => {
      const on = p === page;
      return {
        key: p,
        role: "tab",
        name: PAGE_TITLES[p](msg),
        states: { selected: on },
        ...(on && { autoFocus: true }),
        style: {
          flexDirection: "row",
          alignItems: "center",
          gap: t.space[2],
          height: t.size.fieldRow,
          padding: [0, t.space[2]],
          radius: t.radius.sm,
          color: on ? t.color.text.primary : t.color.text.secondary,
          ...(on && { background: t.color.state.press }),
        },
        variants: { hover: { background: t.color.state.hover }, focusVisible: ring },
        onFocus: () => select(p),
        onClick: () => select(p),
        children: [
          iconNode("icon", PAGE_ICONS[p]),
          label("label", t.type.body, PAGE_TITLES[p](msg)),
        ],
      };
    };
    const divider = (side: "bottom" | "right") => ({
      width: (side === "bottom" ? [0, 0, t.stroke.hairline, 0] : [0, t.stroke.hairline, 0, 0]) as [
        number,
        number,
        number,
        number,
      ],
      color: t.color.border.subtle,
    });

    return modal(ctx, {
      key: "settings",
      title: msg.settings.title,
      // Every change applies at once, so there is nothing to lose by closing.
      dismissable: true,
      onCancel: cancel,
      children: [
        {
          key: "frame",
          style: {
            width: Math.min(WIDTH, width - 2 * MARGIN),
            height: Math.min(HEIGHT, height - 2 * MARGIN),
            flexDirection: "column",
            overflow: "clip",
          },
          children: [
            {
              key: "header",
              style: {
                flexDirection: "row",
                alignItems: "center",
                height: t.space[12],
                flexShrink: 0,
                padding: [0, t.space[2], 0, t.space[5]],
                border: divider("bottom"),
              },
              children: [
                {
                  key: "title",
                  style: { flexGrow: 1 },
                  children: [label("text", t.type.title, msg.settings.title, t.color.text.primary)],
                },
                {
                  key: "close",
                  role: "button",
                  name: msg.common.close,
                  tooltip: { title: msg.common.close, shortcut: "Escape" },
                  style: {
                    width: 28,
                    height: 28,
                    alignItems: "center",
                    justifyContent: "center",
                    radius: t.radius.sm,
                    color: t.color.text.secondary,
                  },
                  variants: {
                    hover: { background: t.color.state.hover, color: t.color.text.primary },
                    press: { background: t.color.state.press },
                    focusVisible: ring,
                  },
                  onClick: close,
                  children: [iconNode("icon", "close")],
                },
              ],
            },
            {
              key: "body",
              style: { flexDirection: "row", flexGrow: 1, minHeight: 0 },
              children: [
                {
                  key: "pages",
                  role: "tablist",
                  name: msg.settings.title,
                  style: {
                    width: NAV,
                    flexShrink: 0,
                    flexDirection: "column",
                    gap: 2,
                    padding: t.space[2],
                    border: divider("right"),
                  },
                  onKeyDown(e) {
                    const by = e.chord === "Down" ? 1 : e.chord === "Up" ? -1 : 0;
                    if (by === 0) return;
                    e.stop();
                    const at = SETTINGS_PAGES.indexOf(page);
                    const n = SETTINGS_PAGES.length;
                    select(SETTINGS_PAGES[(at + by + n) % n] as SettingsPage);
                  },
                  children: SETTINGS_PAGES.map(tab),
                },
                {
                  key: page,
                  role: "group",
                  name: PAGE_TITLES[page](msg),
                  style: {
                    flexGrow: 1,
                    flexBasis: 0,
                    minWidth: 0,
                    flexDirection: "column",
                    gap: t.space[3],
                    padding: [t.space[4], t.space[6]],
                    // The Keymap scrolls its list under its search; the other pages scroll whole.
                    ...(page === "keymap"
                      ? { overflow: "clip" as const }
                      : { overflow: "scroll" as const, scrollAxis: "y" as const }),
                  },
                  children: pages[page](),
                },
              ],
            },
          ],
        },
      ],
    });
  }

  function select(next: SettingsPage) {
    if (next === page) return;
    page = next;
    focusSearch = false;
    recording = undefined;
    pending = undefined;
    host.rebuild();
  }

  return {
    open(next = "appearance") {
      open = true;
      page = next;
      focusSearch = next === "keymap";
      recording = undefined;
      pending = undefined;
      host.rebuild();
      return undefined;
    },
    get isOpen() {
      return open;
    },
    node: (ctx) => (open ? build(ctx) : undefined),
  };
}
