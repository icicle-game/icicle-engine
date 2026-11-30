/** Push over the Inspection Protocol: a subscription reads a method again after every Step and write. */
import type { App } from "./app.ts";
import type { JsonObject } from "./component.ts";
import {
  type AnyMethod,
  type Connection,
  defineMethod,
  InspectionMethodKind,
  type MethodOf,
} from "./inspection-method.ts";
import { callEffect, IcicleError } from "./protocol-client.ts";
import { closest } from "./registry.ts";
import { schema } from "./schema.ts";

interface Subscription {
  readonly connection: Connection;
  readonly method: AnyMethod;
  readonly params: JsonObject;
  /** The cursor the next read continues from. */
  since: unknown;
}

const subscriptions = new WeakMap<App, Map<number, Subscription>>();
let next = 0;

/** Reads `s` from where it left off; the read moves it past what it returns. */
function read(s: Subscription, app: App): Record<string, unknown> {
  const params = s.since === undefined ? s.params : { ...s.params, since: s.since };
  const result = s.method.handle(params, app, s.connection);
  if (result instanceof Promise) {
    throw invalid("method", "answers asynchronously, so it cannot be subscribed to");
  }
  s.since = (result as { cursor?: unknown }).cursor;
  return result as Record<string, unknown>;
}

/** Notifies each subscriber of `app` whose method now returns something new: a non-empty list. */
export function pollSubscriptions(app: App): void {
  const all = subscriptions.get(app);
  if (!all) return;
  for (const [subscription, s] of all) {
    if (s.connection.signal?.aborted) {
      all.delete(subscription);
      continue;
    }
    try {
      const result = read(s, app);
      if (Object.values(result).some((v) => Array.isArray(v) && v.length > 0)) {
        s.connection.notify?.("rpc.notify", { subscription, result });
      }
    } catch (e) {
      // A failing read would fail again on every Step, so the subscription ends with it.
      all.delete(subscription);
      const { kind = "icicle.method_failed", message } = e as IcicleError;
      s.connection.notify?.("rpc.notify", { subscription, error: { kind, message } });
    }
  }
}

const invalid = (path: string, message: string, hint?: string) =>
  new IcicleError("icicle.invalid_params", `Invalid params: "${path}" ${message}.`, {
    path,
    ...(hint !== undefined && { hint }),
  });

export const subscribe: MethodOf<"rpc.subscribe"> = defineMethod({
  id: "rpc.subscribe",
  summary:
    "Reads a method that takes `since` now, and again after every Step and write; each read that returns something new comes as an rpc.notify notification.",
  effect: "read",
  params: schema.object({
    method: schema.string(),
    params: schema.optional(schema.raw<JsonObject>({ type: "object" })),
  }),
  result: schema.object({ subscription: schema.integer(), result: schema.raw<unknown>({}) }),
  handle({ method, params = {} }, app, connection) {
    if (!connection.notify) {
      throw new IcicleError(
        "icicle.bad_state",
        "This transport cannot push notifications, so it cannot subscribe.",
        {
          hint: "Subscribe over stdio or a Page Bridge port, or call the method with since again.",
        },
      );
    }
    const entries = app.registry.entries(InspectionMethodKind);
    const m = entries.find((e) => e.id === method)?.value;
    if (!m) {
      throw new IcicleError("icicle.invalid_params", `Invalid params: "method" names no method.`, {
        path: "method",
        candidates: closest(
          method,
          entries.map((e) => e.id),
        ),
      });
    }
    const { properties = {} } = m.params.json as { properties?: object };
    if (callEffect(m.effect, m.writeParams, params) !== "read" || !("since" in properties)) {
      throw invalid(
        "method",
        "cannot be subscribed to",
        "Subscribe to a read method with a since param, like world.changes.",
      );
    }
    const mismatch = m.params.check(params, "params");
    if (mismatch) throw invalid(mismatch.path, mismatch.message);
    const s: Subscription = { connection, method: m, params, since: params.since };
    const result = read(s, app);
    let all = subscriptions.get(app);
    if (!all) {
      all = new Map();
      subscriptions.set(app, all);
      app.onStep(() => pollSubscriptions(app));
    }
    const subscription = ++next;
    all.set(subscription, s);
    return { subscription, result };
  },
});

export const unsubscribe: MethodOf<"rpc.unsubscribe"> = defineMethod({
  id: "rpc.unsubscribe",
  summary: "Ends one of this client's subscriptions; no rpc.notify for it follows.",
  effect: "read",
  params: schema.object({ subscription: schema.integer() }),
  result: schema.null(),
  handle({ subscription }, app, connection) {
    const all = subscriptions.get(app);
    if (all?.get(subscription)?.connection !== connection) {
      throw invalid("subscription", "is not a subscription of this client");
    }
    all.delete(subscription);
    return null;
  },
});
