import type { Optional } from "@icicle-engine/core";
import type { UiNode, UiStyle, UiSurface } from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import type { CommandRegistry, CommandSource } from "../commands/registry.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { filterBox } from "./controls.ts";

export interface FilterOptions {
  readonly panel: string;
  /** The text box's node key. */
  readonly key: string;
  readonly name: (m: Messages) => string;
  readonly surface: () => Optional<UiSurface>;
  readonly rebuild: () => void;
  /** Focuses the list it narrows, as Esc does after clearing the text. */
  readonly focusList: () => void;
  /** Clears what else narrows the list, as Esc does with the text. */
  readonly clear?: Optional<() => void>;
}

/** A Panel's filter. */
export interface Filter {
  text: string;
  node(ctx: BuildContext, style?: UiStyle): UiNode;
  /** Brings the Panel forward and puts the focus in the box. */
  focus(registry: CommandRegistry, source: CommandSource): Promise<void>;
}

export function createFilter(options: FilterOptions): Filter {
  const { panel, key, name, surface, rebuild, focusList, clear } = options;
  /** The box takes the focus as its Panel shows. */
  let awaited = false;
  const filter: Filter = {
    text: "",
    node: (ctx, style) =>
      filterBox(ctx, {
        key,
        name: name(ctx.msg),
        value: filter.text,
        style,
        autoFocus: awaited,
        onFocus() {
          awaited = false;
        },
        onChange(value) {
          filter.text = value;
          rebuild();
        },
        onEscape() {
          filter.text = "";
          clear?.();
          rebuild();
          focusList();
        },
      }),
    async focus(registry, source) {
      const focusedKey = () => {
        const s = surface();
        const id = s?.state.focusedId;
        return id == null ? undefined : s?.tree.findLayout(id)?.node.key;
      };
      // Focusing the Panel again would take the focus out of the box.
      if (focusedKey() !== key) {
        await registry.run(`panel.focus.${panel}`, undefined, source, false);
        const box = surface()?.tree.findKey(key);
        if (box) surface()?.focus(box.id);
        else awaited = true;
      }
      rebuild();
    },
  };
  return filter;
}
