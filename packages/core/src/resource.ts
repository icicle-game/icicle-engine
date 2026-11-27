import type { Optional } from "@icicle-engine/types";
import {
  type ComponentValue,
  type Fields,
  type FieldsFor,
  type Layout,
  layoutOf,
  type Serializer,
} from "./component.ts";
import { type DefinedEntry, defineKind, type Kind } from "./registry.ts";

interface ResourceTraits {
  readonly id: string;
  readonly version: number;
  /** State is part of the World Hash and Scenes; derived or cached data is not. */
  readonly state: boolean;
}

/** A global singleton whose value has a Component Schema. */
export interface Resource<F extends Fields = Fields>
  extends ResourceTraits,
    DefinedEntry<AnyResource, "add"> {
  readonly object: false;
  readonly fields: F;
  readonly layout: Layout;
}

/** Shorthand for a Resource whose fields match plain data interface `T`. */
export type ResourceOf<T extends object> = Resource<FieldsFor<T>>;

/** A Resource whose value is any JS object, kept only on the App Thread. */
export interface ObjectResource<T> extends ResourceTraits, DefinedEntry<AnyResource, "add"> {
  readonly object: true;
  readonly serialize: Optional<Serializer<T>>;
  /** Type-only: the value this Resource holds. */
  readonly value?: T;
}

export type AnyResource = Resource | ObjectResource<unknown>;

export type ResourceValue<R extends Resource> = ComponentValue<R>;

export interface ResourceOptions {
  /** Schema version, 1 by default. */
  readonly version?: Optional<number>;
  readonly state?: Optional<boolean>;
}

export interface ObjectResourceOptions<T> extends ResourceOptions {
  readonly serialize?: Optional<Serializer<T>>;
}

/** Resources are data contracts: only their owner changes them, by raising the version. */
export const ResourceKind: Kind<AnyResource, "add"> = defineKind<AnyResource, "add">(
  "icicle.resource",
  {
    verbs: ["add"],
    check: ({ version }) =>
      Number.isInteger(version) && version >= 1
        ? undefined
        : `its version must be a positive integer, not ${version}`,
  },
);

export function defineResource<const F extends Fields>(
  id: string,
  fields: F,
  options: ResourceOptions = {},
): Resource<F> {
  return ResourceKind.define({
    id,
    version: options.version ?? 1,
    state: options.state ?? true,
    object: false,
    fields,
    layout: layoutOf(fields),
  } as unknown as Resource<F>);
}

export function defineObjectResource<T>(
  id: string,
  options: ObjectResourceOptions<T> = {},
): ObjectResource<T> {
  return ResourceKind.define({
    id,
    version: options.version ?? 1,
    state: options.state ?? true,
    object: true,
    serialize: options.serialize,
  } as unknown as ObjectResource<T>);
}
