/** What an Inspection Method is; the Inspection Protocol's own methods are in other modules. */
import type { Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import { defineKind, type Kind } from "./registry.ts";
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

export const InspectionMethodKind: Kind<AnyMethod> = defineKind<AnyMethod>(
  "icicle.inspection_method",
  {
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
  },
);

/** Infers a method's params and result types from its Schemas. */
export function inspectionMethod<P, R>(method: InspectionMethod<P, R>): InspectionMethod<P, R> {
  return method;
}
