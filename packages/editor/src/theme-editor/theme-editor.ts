import type { JsonObject, Optional } from "@icicle-engine/core";
import {
  type ColorTokenName,
  colorText,
  colorToken,
  deriveColorTokens,
  icon,
  oklchText,
  type ThemeDefinition,
  type ThemeMode,
  themeFileText,
  type UiColor,
  type UiNode,
} from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import type { CommandOutcome, EditorServices, Toast } from "../commands/registry.ts";
import type { FieldEdit, Fields } from "../fields/fields.ts";
import { verbatim } from "../i18n/pseudo.ts";
import { modal } from "../menus/overlays.ts";

export interface ThemeEditorHost {
  readonly fields: Fields;
  /** The Theme in use, which the Theme Editor edits. */
  readonly theme: () => ThemeDefinition;
  /** Where the Theme in use is kept: its file for a user Theme. */
  readonly path: () => Optional<string>;
  /** Whether the Theme Editor Panel is in the Layout. */
  readonly isOpen: () => boolean;
  /** Runs an Editor Command as a button does. */
  readonly run: (id: string, args?: JsonObject) => Promise<CommandOutcome>;
  readonly inputBox: EditorServices["inputBox"];
  readonly quickPick: EditorServices["quickPick"];
  /** Why `id` cannot name a new Theme, as `view.new-theme` asks it. */
  readonly validateId: NonNullable<Parameters<EditorServices["inputBox"]>[0]["validate"]>;
  readonly toast: (toast: Toast) => void;
  readonly rebuild: () => void;
}

const LABEL_WIDTH = 100;
const round = (v: number, digits: number) => Number(v.toFixed(digits));

/** Every color token name, in the order the tokens are derived. */
const tokenNames = (color: object): ColorTokenName[] =>
  Object.entries(color).flatMap(([group, value]) =>
    Array.isArray(value)
      ? [group as ColorTokenName]
      : Object.keys(value).map((k) => `${group}.${k}` as ColorTokenName),
  );

/** The args of `view.save-theme` that write every seed and override of `d`. */
function saveArgs(d: ThemeDefinition, id: string, name: string): JsonObject {
  const { mode, base, accent, highlight, contrast } = d.seeds;
  return {
    id,
    name,
    mode,
    base: { hue: base.hue, chroma: base.chroma },
    accent: oklchText(accent),
    highlight: oklchText(highlight),
    contrast,
    colors: Object.fromEntries(
      Object.entries(d.overrides).map(([token, c]) => [token, colorText(c as UiColor)]),
    ),
  };
}

export interface ThemeEditor {
  /** The Theme the Editor shows: the draft while there is one. */
  shown(): ThemeDefinition;
  /** Whether the Editor shows a draft that differs from the Theme's file. */
  readonly unsaved: boolean;
  build(ctx: BuildContext): UiNode;
  /**
   * Once a frame: a draft whose Panel closed, or whose Theme is no longer in use, is dropped,
   * with a Toast when it held unsaved changes.
   */
  frame(): void;
}

/**
 * The Theme Editor: a draft of the Theme in use that every edit applies to the whole Editor at
 * once, without writing it; Save writes it with `view.save-theme`, Revert or Esc drops it.
 */
export function createThemeEditor(host: ThemeEditorHost): ThemeEditor {
  let draft: Optional<ThemeDefinition>;
  let confirming = false;
  const starts = new Map<string, unknown>();
  /** The draft, while it is of the Theme in use. */
  const editing = () => (draft && draft.id === host.theme().id ? draft : undefined);
  const shown = () => editing() ?? host.theme();
  const unsaved = () => {
    const d = editing();
    return d !== undefined && themeFileText(d) !== themeFileText(host.theme());
  };
  const update = (change: (d: ThemeDefinition) => ThemeDefinition) => {
    draft = change(shown());
    host.rebuild();
  };
  const revert = () => {
    draft = undefined;
    host.rebuild();
  };
  /** A field's edit applied to the draft: a gesture maps the value it began with. */
  const edit =
    <T>(
      key: string,
      get: (d: ThemeDefinition) => T,
      set: (d: ThemeDefinition, v: T) => ThemeDefinition,
    ) =>
    (e: FieldEdit<T>) => {
      const now = get(shown());
      const gesture = e.phase === "drag" || e.phase === "end" || e.phase === "cancel";
      const start = (gesture && starts.has(key) ? starts.get(key) : now) as T;
      if (e.phase === "drag") starts.set(key, start);
      else starts.delete(key);
      update((d) => set(d, e.apply(start)));
    };
  const seeds = (d: ThemeDefinition, s: Partial<ThemeDefinition["seeds"]>): ThemeDefinition => ({
    ...d,
    seeds: { ...d.seeds, ...s },
  });

  async function save() {
    const d = shown();
    const saved = await host.run("view.save-theme", saveArgs(d, d.id, d.name));
    if (saved.ok) revert();
  }
  async function saveAs() {
    const d = shown();
    const id = await host.inputBox({
      placeholder: (m) => m.commands.newThemeId,
      validate: host.validateId,
    });
    if (id === undefined) return;
    const name = d.source === "builtin" ? id : d.name;
    const saved = await host.run("view.save-theme", saveArgs(d, id, name));
    if (saved.ok && (await host.run("view.theme", { theme: id })).ok) revert();
  }
  async function addOverride() {
    const d = shown();
    const { color } = deriveColorTokens(d.seeds, d.overrides);
    const token = await host.quickPick({
      placeholder: (m) => m.themeEditor.searchTokens,
      items: tokenNames(color)
        .filter((name) => d.overrides[name] === undefined)
        .map((name) => ({ id: name, label: name, value: name })),
    });
    if (token === undefined) return;
    update((x) => ({ ...x, overrides: { ...x.overrides, [token]: colorToken(color, token) } }));
  }

  // ---------- the Panel ----------
  const heading = ({ t }: BuildContext, key: string, text: string, tail?: UiNode): UiNode => ({
    key,
    style: {
      flexDirection: "row",
      alignItems: "center",
      gap: 8,
      padding: [12, t.size.pad.panel, 4, t.size.pad.panel],
    },
    children: [
      {
        key: "text",
        text: {
          content: text,
          style: {
            family: "ui",
            size: t.type.heading.fontSize,
            lineHeight: t.type.heading.lineHeight,
            weight: 600,
          },
        },
        style: { flexGrow: 1, color: t.color.text.primary },
      },
      ...(tail ? [tail] : []),
    ],
  });
  const caption = ({ t }: BuildContext, key: string, text: string, color: UiColor): UiNode => ({
    key,
    text: {
      content: text,
      style: { family: "ui", size: t.type.caption.fontSize, lineHeight: t.type.caption.lineHeight },
      wrap: "word",
    },
    style: { color },
  });
  const actionButton = (
    ctx: BuildContext,
    key: string,
    label: string,
    onClick: () => void,
    o: { primary?: boolean; disabled?: boolean } = {},
  ): UiNode => {
    const { t } = ctx;
    const look = o.primary ? t.component.buttonPrimary : t.component.button;
    return {
      key,
      role: "button",
      name: label,
      states: { disabled: o.disabled === true },
      style: {
        height: t.component.button.height,
        padding: [0, t.component.button.padX],
        flexShrink: 0,
        alignItems: "center",
        justifyContent: "center",
        radius: t.component.button.radius,
        background: look.fill,
        color: o.disabled ? t.color.text.disabled : look.text,
      },
      variants: {
        hover: { background: look.hover },
        press: { background: look.press },
        focusVisible: { outline: { width: t.stroke.focus, offset: 1, color: t.color.focus.ring } },
      },
      ...(!o.disabled && { onClick }),
      children: [
        {
          key: "label",
          text: {
            content: label,
            style: {
              family: "ui",
              size: t.type.bodyStrong.fontSize,
              lineHeight: t.type.bodyStrong.lineHeight,
              weight: 500,
            },
          },
        },
      ],
    };
  };

  /** The Mode row: a label column and a two-way segmented control. */
  const modeRow = (ctx: BuildContext, mode: ThemeMode): UiNode => {
    const { t, msg } = ctx;
    const segment = (value: ThemeMode, label: string): UiNode => {
      const on = value === mode;
      return {
        key: value,
        role: "radio",
        name: label,
        states: { checked: on },
        style: {
          flexGrow: 1,
          flexBasis: 0,
          height: t.size.control - 4,
          alignItems: "center",
          justifyContent: "center",
          radius: t.radius.sm - 1,
          color: on ? t.color.text.primary : t.color.text.secondary,
          ...(on && { background: t.component.button.fill }),
        },
        variants: {
          hover: { color: t.color.text.primary },
          focusVisible: {
            outline: { width: t.stroke.focus, offset: 1, color: t.color.focus.ring },
          },
        },
        onClick: () => update((d) => seeds(d, { mode: value })),
        children: [
          {
            key: "label",
            text: {
              content: label,
              style: {
                family: "ui",
                size: t.type.body.fontSize,
                lineHeight: t.type.body.lineHeight,
                ...(on && { weight: 500 }),
              },
            },
          },
        ],
      };
    };
    return {
      key: "mode",
      style: {
        height: t.size.fieldRow,
        flexDirection: "row",
        alignItems: "center",
        padding: [0, t.size.pad.panel + 20, 0, t.size.pad.panel],
      },
      children: [
        {
          key: "label",
          text: {
            content: msg.themeEditor.mode,
            style: { family: "ui", size: t.type.body.fontSize, lineHeight: t.type.body.lineHeight },
          },
          style: { width: LABEL_WIDTH, flexShrink: 0, color: t.color.text.secondary },
        },
        {
          key: "segments",
          role: "radiogroup",
          name: msg.themeEditor.mode,
          style: {
            flexGrow: 1,
            height: t.size.control,
            flexDirection: "row",
            padding: 2,
            radius: t.radius.sm,
            background: t.color.surface.input,
            border: { width: t.stroke.hairline, color: t.color.border.default },
          },
          children: [
            segment("dark", msg.themeEditor.dark),
            segment("light", msg.themeEditor.light),
          ],
        },
      ],
    };
  };

  function build(ctx: BuildContext): UiNode {
    const { t, msg, fmt } = ctx;
    const { fields } = host;
    const d = shown();
    const { seeds: s } = d;
    const builtin = d.source === "builtin";
    const { contrast } = deriveColorTokens(s, d.overrides);
    const checks = [...contrast].sort(
      (a, b) => Number(a.pass) - Number(b.pass) || a.ratio / a.floor - b.ratio / b.floor,
    );
    const failing = checks.filter((c) => !c.pass).length;
    const tokenStyle = {
      family: "mono",
      size: t.type.caption.fontSize,
      lineHeight: t.type.caption.lineHeight,
    } as const;
    const overrides = Object.entries(d.overrides) as [ColorTokenName, UiColor][];
    const dirty = unsaved();
    return {
      key: "theme-editor",
      style: { flexGrow: 1, minHeight: 0, flexDirection: "column" },
      // Esc drops the draft, as Revert does.
      onKeyDown(e) {
        if (e.chord !== "Escape" || !editing()) return;
        e.stop();
        revert();
      },
      children: [
        {
          key: "body",
          style: {
            flexGrow: 1,
            minHeight: 0,
            flexDirection: "column",
            overflow: "scroll",
            scrollAxis: "y",
            padding: [4, 0],
          },
          children: [
            fields.text(ctx, {
              key: "name",
              label: msg.themeEditor.name,
              value: d.name,
              onEdit: (e) => update((x) => ({ ...x, name: e.apply(x.name) || x.name })),
            }),
            modeRow(ctx, s.mode),
            ...(builtin
              ? [
                  {
                    ...caption(
                      ctx,
                      "builtin-note",
                      msg.themeEditor.builtinNote,
                      t.color.text.tertiary,
                    ),
                    style: {
                      color: t.color.text.tertiary,
                      padding: [0, t.size.pad.panel, 4, t.size.pad.panel + LABEL_WIDTH] as const,
                    },
                  },
                ]
              : []),
            heading(ctx, "seeds", msg.themeEditor.seeds),
            fields.number(ctx, {
              key: "hue",
              label: msg.themeEditor.baseHue,
              value: s.base.hue,
              number: { integer: true, min: 0, max: 359, softMin: 0, softMax: 359 },
              onEdit: edit(
                "hue",
                (x) => x.seeds.base.hue,
                (x, v) => seeds(x, { base: { ...x.seeds.base, hue: round(v, 0) } }),
              ),
            }),
            fields.number(ctx, {
              key: "chroma",
              label: msg.themeEditor.baseChroma,
              value: s.base.chroma,
              number: { min: 0, max: 0.04, softMin: 0, softMax: 0.04, decimals: 3 },
              onEdit: edit(
                "chroma",
                (x) => x.seeds.base.chroma,
                (x, v) => seeds(x, { base: { ...x.seeds.base, chroma: round(v, 3) } }),
              ),
            }),
            fields.color(ctx, {
              key: "accent",
              label: msg.themeEditor.accent,
              value: s.accent,
              format: "oklch",
              onEdit: edit(
                "accent",
                (x) => x.seeds.accent,
                (x, v) => seeds(x, { accent: v }),
              ),
            }),
            fields.color(ctx, {
              key: "highlight",
              label: msg.themeEditor.highlight,
              value: s.highlight,
              format: "oklch",
              onEdit: edit(
                "highlight",
                (x) => x.seeds.highlight,
                (x, v) => seeds(x, { highlight: v }),
              ),
            }),
            fields.number(ctx, {
              key: "contrast",
              label: msg.themeEditor.contrast,
              value: s.contrast,
              number: { min: 0, max: 1, softMin: 0, softMax: 1 },
              onEdit: edit(
                "contrast",
                (x) => x.seeds.contrast,
                (x, v) => seeds(x, { contrast: round(v, 2) }),
              ),
            }),
            heading(ctx, "overrides", msg.themeEditor.overrides),
            ...(overrides.length === 0
              ? [
                  {
                    ...caption(ctx, "none", msg.themeEditor.noOverrides, t.color.text.tertiary),
                    style: {
                      color: t.color.text.tertiary,
                      padding: [4, t.size.pad.panel] as const,
                    },
                  },
                ]
              : overrides.map(
                  ([token, c]): UiNode => ({
                    key: `override-${token}`,
                    style: { flexDirection: "row", alignItems: "center" },
                    children: [
                      {
                        key: "field",
                        style: { flexGrow: 1, minWidth: 0 },
                        children: [
                          fields.color(ctx, {
                            key: `override-${token}`,
                            label: token,
                            value: c,
                            onEdit: edit(
                              `override-${token}`,
                              (x) => x.overrides[token] ?? c,
                              (x, v) => ({ ...x, overrides: { ...x.overrides, [token]: v } }),
                            ),
                          }),
                        ],
                      },
                      {
                        ...icon("close", t.size.iconSm),
                        key: "remove",
                        role: "button",
                        name: msg.themeEditor.removeOverride,
                        tooltip: { title: msg.themeEditor.removeOverride },
                        hitSlop: 2,
                        style: {
                          width: 20,
                          height: 20,
                          flexShrink: 0,
                          margin: [0, t.size.pad.panel - 4, 0, 0],
                          radius: t.radius.sm,
                          color: t.color.text.tertiary,
                        },
                        variants: {
                          hover: { color: t.color.text.primary, background: t.color.state.hover },
                        },
                        onClick: () =>
                          update((x) => {
                            const { [token]: _, ...rest } = x.overrides;
                            return { ...x, overrides: rest };
                          }),
                      },
                    ],
                  }),
                )),
            {
              key: "add",
              style: { flexDirection: "row", padding: [4, t.size.pad.panel] },
              children: [
                actionButton(
                  ctx,
                  "add-override",
                  msg.themeEditor.addOverride,
                  () => void addOverride(),
                ),
              ],
            },
            heading(
              ctx,
              "report-heading",
              msg.themeEditor.report,
              caption(
                ctx,
                "summary",
                failing === 0
                  ? msg.themeEditor.allPass({ count: checks.length })
                  : msg.themeEditor.failing({ count: failing }),
                failing === 0 ? t.color.text.secondary : t.color.status.danger,
              ),
            ),
            {
              key: "report",
              role: "list",
              name: msg.themeEditor.report,
              style: { flexDirection: "column", padding: [0, t.size.pad.panel] },
              children: checks.map((c): UiNode => {
                const p = {
                  fg: c.fg,
                  bg: c.bg,
                  ratio: fmt.decimal(c.ratio, 2),
                  floor: String(c.floor),
                };
                return {
                  key: `${c.fg}|${c.bg}`,
                  role: "listitem",
                  name: c.pass ? msg.themeEditor.pass(p) : msg.themeEditor.fail(p),
                  style: { height: t.size.row, flexDirection: "row", alignItems: "center", gap: 8 },
                  children: [
                    {
                      ...icon(c.pass ? "success" : "error", t.size.iconSm),
                      key: "icon",
                      style: {
                        flexShrink: 0,
                        color: c.pass ? t.color.status.success : t.color.status.danger,
                      },
                    },
                    {
                      key: "pair",
                      // Most backgrounds are surfaces; their group is left out so the pair fits.
                      text: verbatim({
                        content: `${c.fg} / ${c.bg.replace(/^surface\./, "")}`,
                        style: tokenStyle,
                      }),
                      style: { flexGrow: 1, minWidth: 0, color: t.color.text.secondary },
                    },
                    {
                      key: "ratio",
                      text: verbatim({ content: p.ratio, style: tokenStyle }),
                      style: { flexShrink: 0, color: t.color.text.primary },
                    },
                    {
                      key: "floor",
                      text: {
                        content: msg.themeEditor.minimum({ floor: p.floor }),
                        style: tokenStyle,
                        align: "end",
                      },
                      style: { width: 40, flexShrink: 0, color: t.color.text.tertiary },
                    },
                  ],
                };
              }),
            },
          ],
        },
        {
          key: "actions",
          style: {
            flexShrink: 0,
            flexDirection: "row",
            alignItems: "center",
            gap: 8,
            padding: [12, t.size.pad.panel],
          },
          children: [
            ...(dirty
              ? [
                  {
                    ...icon("unsaved", t.size.iconSm),
                    key: "dot",
                    style: { flexShrink: 0, color: t.color.text.secondary },
                  },
                  caption(ctx, "unsaved", msg.themeEditor.unsaved, t.color.text.secondary),
                ]
              : []),
            { key: "spacer", style: { flexGrow: 1 } },
            ...(builtin
              ? []
              : [
                  actionButton(ctx, "delete", msg.common.delete, () => {
                    confirming = true;
                    host.rebuild();
                  }),
                ]),
            actionButton(ctx, "revert", msg.common.revert, revert, { disabled: !dirty }),
            actionButton(ctx, "save-as", msg.common.saveAs, () => void saveAs(), {
              primary: builtin,
            }),
            ...(builtin
              ? []
              : [actionButton(ctx, "save", msg.common.save, () => void save(), { primary: true })]),
          ],
        },
        ...(confirming ? [deleteModal(ctx, d)] : []),
      ],
    };
  }

  const deleteModal = (ctx: BuildContext, d: ThemeDefinition): UiNode => {
    const { t, msg } = ctx;
    const close = () => {
      confirming = false;
      host.rebuild();
    };
    const remove = () => {
      confirming = false;
      draft = undefined;
      void host.run("view.delete-theme", { id: d.id });
      host.rebuild();
    };
    const title = msg.themeEditor.deleteTitle({ name: d.name });
    return modal(ctx, {
      key: "delete-modal",
      title,
      dismissable: true,
      onCancel: close,
      onConfirm: remove,
      children: [
        {
          key: "content",
          style: { width: 360, flexDirection: "column", gap: 8, padding: 16 },
          children: [
            {
              key: "title",
              text: {
                content: title,
                style: {
                  family: "ui",
                  size: t.type.title.fontSize,
                  lineHeight: t.type.title.lineHeight,
                  weight: 600,
                },
              },
              style: { color: t.color.text.primary },
            },
            {
              key: "body",
              text: {
                content: msg.themeEditor.deleteBody({ path: host.path() ?? d.id }),
                style: {
                  family: "ui",
                  size: t.type.body.fontSize,
                  lineHeight: t.type.body.lineHeight,
                },
              },
              style: { color: t.color.text.secondary },
            },
          ],
        },
        {
          key: "buttons",
          style: { flexDirection: "row", justifyContent: "end", gap: 8, padding: [0, 16, 16, 16] },
          children: [
            actionButton(ctx, "cancel", msg.common.cancel, close),
            actionButton(ctx, "confirm", msg.themeEditor.deleteTheme, remove, { primary: true }),
          ],
        },
      ],
    });
  };

  return {
    shown: () => shown(),
    get unsaved(): boolean {
      return unsaved();
    },
    build: (ctx) => build(ctx),
    frame(): void {
      if (!draft || (draft.id === host.theme().id && host.isOpen())) return;
      const was = unsaved() || draft.id !== host.theme().id;
      const { name } = draft;
      revert();
      if (was) host.toast({ kind: "info", text: (m) => m.themeEditor.discarded({ name }) });
    },
  };
}
