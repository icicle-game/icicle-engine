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

  async function select(entity: EntityRef | undefined): Promise<void> {
    const read =
      entity === undefined
        ? undefined
        : await client.call("world.get_components", { entity }).catch(gone);
    const { components: values = {}, ...info } = read ?? {};
    selected.value = read && (info as EntityInfo);
    components.value = values;
  }

  return {
    selected,
    components,
    select,
    async apply({ structural, changed }) {
      const entity = selected.value?.entity;
      if (entity === undefined) return;
      if (structural.some((s) => s.entity === entity && s.kind === "despawn")) {
        return select(undefined);
      }
      if ([...structural, ...changed].some((c) => c.entity === entity)) await select(entity);
    },
  };
}
