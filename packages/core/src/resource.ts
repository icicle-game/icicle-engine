import type { Optional } from "@icicle-engine/types";
import {
  type ComponentValue,
  type Fields,
  type Layout,
  layoutOf,
  type Serializer,
} from "./component.ts";
import { defineKind, type Kind } from "./registry.ts";

interface ResourceTraits {
  readonly id: string;
  readonly version: number;
  /** State is part of the World Hash and Scenes; derived or cached data is not. */
  readonly state: boolean;
}

/** A global singleton whose value has a Component Schema. */
export interface Resource<F extends Fields = Fields> extends ResourceTraits {
  readonly object: false;
  readonly fields: F;
  readonly layout: Layout;
}

/** A Resource whose value is any JS object, kept only on the App Thread. */
export interface ObjectResource<T> extends ResourceTraits {
  readonly object: true;
  readonly serialize: Optional<Serializer<T>>;
  /** Type-only: the value this Resource holds. */
  readonly value?: T;
}

export type AnyResource = Resource | ObjectResource<unknown>;

export type ResourceValue<R extends Resource> = ComponentValue<R>;

export interface ResourceOptions {
  readonly state?: boolean;
}

export function resource<const F extends Fields>(
  id: string,
  version: number,
  fields: F,
  options: ResourceOptions = {},
): Resource<F> {
  return {
    id,
    version,
    state: options.state ?? true,
    object: false,
    fields,
    layout: layoutOf(fields),
  };
}

export function objectResource<T>(
  id: string,
  version: number,
  options: ResourceOptions & { readonly serialize?: Serializer<T> } = {},
): ObjectResource<T> {
  return { id, version, state: options.state ?? true, object: true, serialize: options.serialize };
}

/** Resources are data contracts: only their owner changes them, by raising the version. */
export const ResourceKind: Kind<AnyResource> = defineKind<AnyResource>("icicle.resource", {
  verbs: ["add"],
  check: ({ version }) =>
    Number.isInteger(version) && version >= 1
      ? undefined
      : `its version must be a positive integer, not ${version}`,
});
