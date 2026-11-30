import { type Optional, schema } from "@icicle-engine/core";
import type { CommandRegistry, SelectionStore } from "../commands/registry.ts";
import type { EntityIndex } from "./entities.ts";
import {
  inverted,
  NO_SELECTION,
  type Selection,
  selectionOf,
  withAdded,
  withRemoved,
} from "./selection.ts";

export interface SelectionModelOptions {
  /** The Entities of the App the Panels show, which Select All and Invert Selection take. */
  readonly index: () => Promise<EntityIndex>;
  /** Hears each change of the Selection. */
  readonly changed: () => void;
  /** The Scene Ids Select All takes in place of every Entity, such as the rows a filter shows. */
  readonly shown?: Optional<() => Optional<readonly string[]>>;
}

/** The Editor's Selection by Scene Id with its Active Entity, and what it knows of the Entities. */
export interface SelectionModel {
  readonly store: SelectionStore;
  /** Drops Entities despawned elsewhere, without an Undo Group or a word. */
  prune(gone: readonly string[]): void;
  /** The `selection.*` Editor Commands. */
  register(registry: CommandRegistry): void;
}

export function createSelectionModel({
  index,
  changed,
  shown,
}: SelectionModelOptions): SelectionModel {
  let current: Selection = NO_SELECTION;

  const store: SelectionStore = {
    get current() {
      return current;
    },
    set(next) {
      current = next;
      changed();
    },
  };
  const entities = { entities: schema.array(schema.string()) };

  return {
    store,
    prune(gone: readonly string[]) {
      if (gone.some((id) => current.ids.includes(id))) store.set(withRemoved(current, gone));
    },
    register(registry: CommandRegistry) {
      registry.register({
        id: "selection.set",
        title: (m) => m.commands.selectionSet,
        palette: false,
        params: schema.object({ ...entities, active: schema.optional(schema.string()) }),
        run(ctx, { entities, active }: { entities: string[]; active?: Optional<string> }) {
          ctx.selection.set(selectionOf(entities, active));
        },
      });
      registry.register({
        id: "selection.add",
        title: (m) => m.commands.selectionAdd,
        palette: false,
        params: schema.object(entities),
        run(ctx, { entities }: { entities: string[] }) {
          ctx.selection.set(withAdded(ctx.selection.current, entities));
        },
      });
      registry.register({
        id: "selection.remove",
        title: (m) => m.commands.selectionRemove,
        palette: false,
        params: schema.object(entities),
        run(ctx, { entities }: { entities: string[] }) {
          ctx.selection.set(withRemoved(ctx.selection.current, entities));
        },
      });
      registry.register({
        id: "selection.none",
        title: (m) => m.commands.selectionNone,
        run(ctx) {
          ctx.selection.set(NO_SELECTION);
        },
      });
      const all = async () => shown?.() ?? (await index()).selectable;
      registry.register({
        id: "selection.all",
        title: (m) => m.commands.selectionAll,
        async run(ctx) {
          ctx.selection.set(selectionOf(await all()));
        },
      });
      registry.register({
        id: "selection.invert",
        title: (m) => m.commands.selectionInvert,
        async run(ctx) {
          ctx.selection.set(inverted(ctx.selection.current, await all()));
        },
      });
    },
  };
}
