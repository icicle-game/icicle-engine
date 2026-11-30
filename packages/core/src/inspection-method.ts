/** What an Inspection Method is; the Inspection Protocol's own methods are in other modules. */
import type { Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import type { InspectionMethods, JsonValue } from "./protocol-client.ts";
import { type DefinedEntry, defineKind, type Kind, type Registrable, replace } from "./registry.ts";
import type { Schema } from "./schema.ts";

/** What calling a method may do: read state, write World or asset data, or control how the App runs. */
export type Effect = "read" | "write" | "control";

/** One operation of the Inspection Protocol; its id is the method name. */
export interface InspectionMethod<P = never, R = unknown> {
  /** `<Namespace>.<snake_case>`, like `world.get_components`. */
  readonly id: string;
  readonly summary: string;
  readonly effect: Effect;
  /** Named params, so always an object Schema. */
  readonly params: Schema<P>;
  readonly result: Schema<R>;
  /** Runs on the App Thread between Steps with params that match `params`. */
  handle(params: P, app: App, connection: Connection): R | Promise<R>;
}

/** The client a request came from. */
export interface Connection {
  /** Sends the client a JSON-RPC notification; absent when its transport cannot push, like HTTP. */
  readonly notify: Optional<(method: string, params: object) => void>;
}

// biome-ignore lint/suspicious/noExplicitAny: a method of any params and result.
export type AnyMethod = InspectionMethod<any, unknown>;

/** A self-registering Inspection Method carrying its Kind tag. */
export type DefinedMethod<P = never, R = unknown> = InspectionMethod<P, R> &
  DefinedEntry<AnyMethod, "add" | "replace">;

/** Shorthand for an exported Inspection Method whose id is declared in `InspectionMethods`. */
export type MethodOf<K extends keyof InspectionMethods> = DefinedMethod<
  InspectionMethods[K]["params"],
  InspectionMethods[K]["result"]
>;

export const InspectionMethodKind: Kind<AnyMethod, "add" | "replace"> = defineKind<
  AnyMethod,
  "add" | "replace"
>("icicle.inspection_method", {
  verbs: ["add", "replace"],
  check({ id, params }) {
    if (!/^[a-z][a-z0-9]*\.[a-z][a-z0-9_]*$/.test(id)) {
      return "method names look like <Namespace>.<snake_case>, such as world.get_components";
    }
    if (params.json.type !== "object") return "its params must be an object Schema";
    return undefined;
  },
  // Callers of the method keep working only if what they send and get back is unchanged.
  checkReplace(old, next) {
    if (next.effect !== old.effect) return `its effect must stay ${old.effect}`;
    const same = (a: Schema<unknown>, b: Schema<unknown>) =>
      JSON.stringify(a.json) === JSON.stringify(b.json);
    if (!same(old.params, next.params) || !same(old.result, next.result)) {
      return "its params and result Schemas must stay the same";
    }
    return undefined;
  },
});

export interface MethodSpec<I extends string, P, R> {
  readonly id: I;
  readonly summary: string;
  readonly effect: Effect;
  readonly params: Schema<P>;
  readonly result: Schema<R>;
  handle(
    params: NoInfer<P>,
    app: App,
    connection: Connection,
  ): Returned<I, R> | Promise<Returned<I, R>>;
}

/** What `handle` returns: the result declared in `InspectionMethods`, else the one its Schema describes. */
type Returned<I extends string, R> = I extends keyof InspectionMethods
  ? InspectionMethods[I]["result"]
  : R;

/** `T` with every optional property required, so comparing also sees one that a side lacks. */
type Sharp<T> = [JsonValue] extends [T]
  ? T
  : T extends object
    ? string extends keyof T
      ? T
      : {
          readonly [K in keyof T]-?:
            | Sharp<T[K]>
            | (Record<never, never> extends Pick<T, K> ? undefined : never);
        }
    : T;

type Same<A, B> = [Sharp<A>, Sharp<B>] extends [Sharp<B>, Sharp<A>] ? true : false;

/**
 * What a method's Schemas must be besides Schemas: those of an id `InspectionMethods` declares
 * describe the params and result declared there, no more and no less.
 */
export type Declared<I extends string, P, R> = I extends keyof InspectionMethods
  ? {
      readonly params: Same<P, InspectionMethods[I]["params"]> extends true
        ? unknown
        : { readonly "differs from InspectionMethods": InspectionMethods[I]["params"] };
      readonly result: Same<R, InspectionMethods[I]["result"]> extends true
        ? unknown
        : { readonly "differs from InspectionMethods": InspectionMethods[I]["result"] };
    }
  : unknown;

/** Defines a self-registering Inspection Method, checked against `InspectionMethods` when it is declared there. */
export function defineMethod<const I extends string, P, R>(
  method: MethodSpec<I, P, R> & Declared<I, P, R>,
): I extends keyof InspectionMethods ? MethodOf<I> : DefinedMethod<P, R>;
export function defineMethod<P, R>(method: InspectionMethod<P, R>): DefinedMethod<P, R> {
  return InspectionMethodKind.define(method) as DefinedMethod<P, R>;
}

/** Override: replaces an Inspection Method's `handle`, keeping its effect, params and result Schemas intact. */
export function replaceMethod<P, R>(
  target: DefinedMethod<P, R>,
  handle: InspectionMethod<P, R>["handle"],
): Registrable {
  return replace(target, { ...target, handle });
}
