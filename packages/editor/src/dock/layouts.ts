import { type JsonObject, type Optional, schema } from "@icicle-engine/core";
import type { CommandRegistry, QuickPickItem, QuickPickSpec } from "../commands/registry.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import type { MenuEntry } from "../menus/menu.ts";
import type { UserPreferenceStore } from "../preferences.ts";
import type { EditorState } from "../protocol.ts";
import type { Dock } from "./dock.ts";
import {
  type DockLayout,
  LAYOUT_PRESETS,
  type LayoutPreset,
  layoutDoc,
  layoutOf,
} from "./model.ts";

export const PRESET_TITLES: Readonly<Record<LayoutPreset, (msg: Messages) => string>> = {
  default: (m) => m.shell.layoutDefault,
  animate: (m) => m.shell.layoutAnimate,
  vfx: (m) => m.shell.layoutVfx,
};

/** The longest name of a Named Layout, in characters. */
const NAME_MAX = 64;

/** A Named Layout's name as given, trimmed; nothing when that leaves none or over 64 characters. */
export function layoutName(text: string): Optional<string> {
  const name = text.trim();
  const length = [...name].length;
  return length >= 1 && length <= NAME_MAX ? name : undefined;
}

/** The args of `layout.apply`: a preset by id or a Named Layout by name. */
interface ApplyArgs {
  readonly id?: Optional<LayoutPreset>;
  readonly name?: Optional<string>;
}

/** A string arg, valid when `why` answers nothing for it. */
const checked = (why: (text: string) => Optional<string>) =>
  schema.raw<string>({ type: "string" }, (value, path) => {
    const problem = typeof value === "string" ? why(value) : "must be a string";
    return problem === undefined ? undefined : { path, message: problem };
  });

export interface LayoutsOptions {
  readonly dock: Pick<Dock, "layout" | "applied" | "apply" | "rebase">;
  /** Where `layouts.toml` is; none keeps the Named Layouts in memory. */
  readonly preferences?: Optional<UserPreferenceStore>;
  /** Whether a Panel id names a Panel, so a Named Layout drops the ones gone since. */
  readonly known: (panel: string) => boolean;
  readonly quickPick: <T>(spec: QuickPickSpec<T>) => Promise<Optional<T>>;
  /** Runs an Editor Command as a click on its button does. */
  readonly run: (id: string, args?: JsonObject) => void;
}

/**
 * The Layout presets and the user's Named Layouts in `layouts.toml`: the `layout.*` commands, the
 * header's Layout switcher and the Window menu's Layout submenu.
 */
export function createLayouts({ dock, preferences, known, quickPick, run }: LayoutsOptions) {
  /** The user's Named Layouts by name, in the order first saved. */
  const named = new Map<string, DockLayout>();
  const notNamed = (name: string) =>
    named.has(name) ? undefined : `must be the name of a saved layout, not "${name}"`;
  const badName = (name: string) =>
    layoutName(name) === undefined ? `must be 1 to ${NAME_MAX} characters once trimmed` : undefined;
  const isPreset = (id: string): id is LayoutPreset =>
    (LAYOUT_PRESETS as readonly string[]).includes(id);
  /** The preset Reset Layout applies: the one applied, else Default. */
  const resetTo = (): LayoutPreset => {
    const { base } = dock.applied;
    return base.kind === "preset" && isPreset(base.id) ? base.id : "default";
  };
  const applyItems = (): QuickPickItem<ApplyArgs>[] => [
    ...LAYOUT_PRESETS.map((id) => ({
      id: `preset:${id}`,
      label: PRESET_TITLES[id],
      value: { id },
      group: (m: Messages) => m.dock.layoutPresets,
    })),
    ...[...named.keys()].map((name) => ({
      id: `named:${name}`,
      label: name,
      value: { name },
      group: (m: Messages) => m.dock.layoutNamed,
    })),
  ];
  const activeId = () => {
    const { base } = dock.applied;
    return `${base.kind === "preset" ? "preset" : "named"}:${base.id}`;
  };

  return {
    /** Reads `layouts.toml`, again after a hand edit; a Named Layout that cannot be read is left out. */
    async load(): Promise<void> {
      const doc = await preferences?.readSettings("layouts").catch((): JsonObject => ({}));
      const table = doc?.layouts;
      named.clear();
      if (typeof table !== "object" || table === null || Array.isArray(table)) return;
      for (const [name, value] of Object.entries(table)) {
        const layout =
          typeof value === "object" && value !== null && !Array.isArray(value)
            ? layoutOf(value as JsonObject, known)
            : undefined;
        if (layout && layoutName(name) === name) named.set(name, layout);
      }
    },

    /** The Layout as `editor.state` gives it. */
    state(): EditorState["layout"] {
      const { base, modified } = dock.applied;
      return {
        base: base.id,
        preset: base.kind === "preset",
        modified,
        named: [...named.keys()],
      };
    },

    /** What the header's Layout switcher shows. */
    view(msg: Messages): { name: string; user: boolean; modified: boolean } {
      const { base, modified } = dock.applied;
      const preset = base.kind === "preset" && isPreset(base.id);
      return {
        name: preset ? PRESET_TITLES[base.id as LayoutPreset](msg) : base.id,
        user: !preset,
        modified,
      };
    },

    /**
     * The header's Quick Pick, below its button `anchor`: the presets, the Named Layouts, then
     * saving, resetting and deleting.
     */
    async pick(anchor?: string): Promise<void> {
      const reset = resetTo();
      const items: QuickPickItem<() => void>[] = [
        ...applyItems().map((item) => ({
          ...item,
          value: () => run("layout.apply", item.value as JsonObject),
        })),
        {
          id: "save-as",
          label: (m) => m.dock.layoutSaveAs,
          value: () => run("layout.save-as"),
          separator: true,
        },
        {
          id: "reset",
          label: (m) => m.dock.layoutResetTo({ name: PRESET_TITLES[reset](m) }),
          value: () => run("layout.reset"),
        },
        ...(named.size > 0
          ? [
              {
                id: "delete",
                label: (m: Messages) => m.dock.layoutDelete,
                value: () => run("layout.delete"),
              },
            ]
          : []),
      ];
      const picked = await quickPick({
        placeholder: (m) => m.commands.searchLayouts,
        activeId: activeId(),
        items,
        anchor,
      });
      picked?.();
    },

    /** The Window menu's Layout submenu: each Layout to apply, then saving, resetting and deleting. */
    menu(): readonly MenuEntry[] {
      const { base } = dock.applied;
      const isBase = (kind: string, name: string) => base.kind === kind && base.id === name;
      return [
        ...LAYOUT_PRESETS.map((id) => ({
          command: "layout.apply",
          key: `preset:${id}`,
          args: { id },
          label: PRESET_TITLES[id],
          checked: () => isBase("preset", id),
        })),
        ...[...named.keys()].map((name) => ({
          command: "layout.apply",
          key: `named:${name}`,
          args: { name },
          label: () => name,
          checked: () => isBase("named", name),
        })),
        "-",
        { command: "layout.save-as" },
        { command: "layout.reset" },
        { command: "layout.delete" },
      ];
    },

    register(registry: CommandRegistry): void {
      registry.register({
        id: "layout.apply",
        title: (m) => m.dock.layoutApply,
        params: schema.object({
          id: schema.optional(schema.enum(...LAYOUT_PRESETS)),
          name: schema.optional(checked(notNamed)),
        }),
        ask: (ctx) =>
          ctx.quickPick({
            placeholder: (m) => m.commands.searchLayouts,
            activeId: activeId(),
            items: applyItems(),
          }),
        run(_ctx, { id, name }: ApplyArgs) {
          if ((id === undefined) === (name === undefined)) {
            throw new Error("Give either a preset id or the name of a saved layout.");
          }
          if (id !== undefined) dock.apply({ kind: "preset", id });
          else dock.apply({ kind: "named", id: name as string }, named.get(name as string));
        },
      });
      registry.register({
        id: "layout.save-as",
        title: (m) => m.dock.layoutSaveAs,
        params: schema.object({ name: checked(badName) }),
        async ask(ctx) {
          const { base } = dock.applied;
          const name = await ctx.inputBox({
            placeholder: (m) => m.dock.layoutNamePrompt,
            ...(base.kind === "named" && { value: base.id }),
            validate: (text) =>
              layoutName(text) === undefined ? (m) => m.dock.layoutNameInvalid : undefined,
          });
          return name === undefined ? undefined : { name };
        },
        async run(ctx, { name: given }: { name: string }) {
          const layout = dock.layout;
          const name = layoutName(given) as string;
          if (!layout) throw new Error("The Dock has no Layout yet.");
          const written = await preferences?.writeSetting(
            "layouts",
            name,
            layoutDoc(layout),
            "layouts",
          );
          if (written === false) {
            throw new Error("layouts.toml does not parse, so the layout was not saved to it.");
          }
          named.set(name, layout);
          dock.apply({ kind: "named", id: name }, layout);
          ctx.status((m) => m.dock.layoutSaved({ name }));
        },
      });
      registry.register({
        id: "layout.reset",
        title: (m) => m.dock.layoutReset,
        run() {
          dock.apply({ kind: "preset", id: resetTo() });
        },
      });
      registry.register({
        id: "layout.delete",
        title: (m) => m.dock.layoutDelete,
        enabled: () => (named.size === 0 ? (m) => m.dock.requiresNamedLayout : undefined),
        params: schema.object({ name: checked(notNamed) }),
        ask: (ctx) =>
          ctx.quickPick({
            placeholder: (m) => m.dock.searchNamedLayouts,
            items: [...named.keys()].map((name) => ({ id: name, label: name, value: { name } })),
          }),
        async run(_ctx, { name }: { name: string }) {
          const written = await preferences?.writeSetting("layouts", name, undefined, "layouts");
          if (written === false) {
            throw new Error("layouts.toml does not parse, so the layout was not deleted from it.");
          }
          named.delete(name);
          const { base } = dock.applied;
          if (base.kind === "named" && base.id === name) {
            dock.rebase({ kind: "preset", id: "default" });
          }
        },
      });
    },
  };
}
