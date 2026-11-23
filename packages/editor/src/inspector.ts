import {
  type Changes,
  type ComponentValues,
  type EntityInfo,
  type EntityRef,
  IcicleError,
  type InspectionClient,
} from "@icicle-engine/core/protocol-client";
import { type ReadonlySignal, signal } from "@preact/signals";

export interface Inspector {
  /** The Selection: one Entity, or none. */
  readonly selected: ReadonlySignal<EntityInfo | undefined>;
  /** Every Component of the selected Entity, with its values. */
  readonly components: ReadonlySignal<ComponentValues>;
  select(entity: EntityRef | undefined): Promise<void>;
  /** Rereads the selected Entity when a read of the Change Feed touches it. */
  apply(changes: Changes): Promise<void>;
}

/** Nothing, for an Entity that is no longer alive. */
const gone = (e: unknown): undefined => {
  if (e instanceof IcicleError && e.kind === "icicle.no_entity") return undefined;
  throw e;
};

/** The selected Entity of the World `client` inspects, kept in sync by the Change Feed reads it is given. */
export function inspector(client: InspectionClient): Inspector {
  const selected = signal<EntityInfo | undefined>(undefined);
  const components = signal<ComponentValues>({});
  /** The last select asked for, by number and Entity; only its read is shown. */
  let asked = 0;
  let wanted: EntityRef | undefined;
  let shown = 0;

  async function select(entity: EntityRef | undefined): Promise<void> {
    const mine = ++asked;
    wanted = entity;
    const read =
      entity === undefined
        ? undefined
        : await client.call("world.get_components", { entity }).catch(gone);
    if (mine !== asked) return;
    shown = mine;
    const { components: values = {}, ...info } = read ?? {};
    const next = read && (info as EntityInfo);
    const was = selected.value;
    // A reread of the same Entity keeps the Selection, so what follows it is not sent again.
    if (next?.entity !== was?.entity || next?.sceneId !== was?.sceneId) selected.value = next;
    components.value = values;
  }

  return {
    selected,
    components,
    select,
    async apply({ structural, changed }) {
      // The Selection is changing: read the Entity it changes to afresh instead.
      if (shown !== asked) return select(wanted);
      const { entity, sceneId } = selected.value ?? {};
      if (entity === undefined) return;
      // The Selection follows its Scene Id to an Entity spawned again under it, as a Scene
      // Instance's subtree is on a reload.
      if (structural.some((s) => s.entity === entity && s.kind === "despawn")) {
        const again = structural.findLast((s) => s.kind === "spawn" && s.sceneId === sceneId);
        return select(sceneId === undefined ? undefined : again?.entity);
      }
      if ([...structural, ...changed].some((c) => c.entity === entity)) await select(entity);
    },
  };
}
