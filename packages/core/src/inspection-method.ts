/** What an Inspection Method is; the Inspection Protocol's own methods are in other modules. */
import type { Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import type { InspectionMethods } from "./protocol-client.ts";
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
  handle(params: P, app: App, connection: Connection): R | Promise<R>;
}

/** Defines a self-registering Inspection Method, binding known protocol ids to `InspectionMethods[K]`. */
export function defineMethod<K extends keyof InspectionMethods>(
  method: MethodSpec<K, InspectionMethods[K]["params"], InspectionMethods[K]["result"]>,
): MethodOf<K>;
export function defineMethod<P, R>(method: MethodSpec<string, P, R>): DefinedMethod<P, R>;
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
