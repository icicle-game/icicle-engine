import type {
  EntityRef,
  ExpressionState,
  JsonObject,
  Nullable,
  Optional,
} from "@icicle-engine/core/protocol-client";
import type { Session } from "./app-sessions.ts";
import { state } from "./state.ts";

/** The length of `icicle.vrm.Expressions.weights`. */
const MAX_EXPRESSIONS = 128;

/**
 * A VRM root's Expressions, which the Inspector shows and slides: in Edit Mode its slides are the
 * Expression layer of the pose preview, kept out of the Scene and Undo; in Play Mode they write
 * `icicle.vrm.Expressions`, undoably.
 */
export interface Expressions {
  /**
   * As last read: null where the Entity is no VRM root or its VRM is not ready, undefined before
   * the first read.
   */
  readonly state: () => Optional<Nullable<ExpressionState>>;
  /** An Expression's input weight to show: Edit Mode input not yet answered, else as read. */
  readonly input: (name: string) => number;
  /** The type of the VRM's Look At, once read, in Play Mode only. */
  readonly lookAtType: () => Optional<string>;
  /** Edit Mode previews every Expression above 0, one call in flight, the latest sent after it. */
  set(name: string, weight: number, gesture?: object): Promise<void>;
  /** Sets every Expression to 0. */
  zero(): Promise<void>;
  dispose(): void;
}

export function expressions(
  session: Pick<Session, "client" | "subscribe" | "undo" | "report">,
  entity: EntityRef,
  { play }: { play: boolean },
): Expressions {
  const { client, undo, report } = session;
  const read = state<Optional<Nullable<ExpressionState>>>(undefined);
  /** Edit Mode input by name, set here and not yet answered. */
  const mine = state<ReadonlyMap<string, number>>(new Map());
  const lookAtType = state<Optional<string>>(undefined);
  let disposed = false;
  let stop: Optional<() => void>;
  let sending = false;
  let queued = false;
  let vrm: Optional<string>;

  function receive(next: Nullable<ExpressionState>): void {
    read.set(next);
    if (!play || !next || next.vrm === vrm) return;
    vrm = next.vrm;
    client.call("asset.info", { ref: vrm }).then((info) => {
      const lookAt = (info.details as Optional<JsonObject>)?.lookAt as Optional<JsonObject>;
      if (next.vrm === vrm) lookAtType.set(lookAt?.type as Optional<string>);
    }, report);
  }

  session
    .subscribe(
      "vrm.expression_state",
      ({ updates }) => updates.length && receive(updates[0] ?? null),
      {
        entity,
      },
    )
    .then(
      (end) => {
        if (disposed) end();
        else stop = end;
      },
      (e) => {
        read.set(null);
        report(e);
      },
    );

  const inputs = (s: ExpressionState) =>
    s.expressions.map(({ name, input }) => ({ name, weight: mine.get().get(name) ?? input }));

  /** Previews the input as it is now, or after the call in flight, the latest only. */
  async function preview(): Promise<void> {
    queued = true;
    if (sending) return;
    sending = true;
    try {
      while (queued && !disposed) {
        queued = false;
        const s = read.get();
        if (!s) break;
        const sent = mine.get();
        try {
          const answer = await client.call("vrm.preview_expressions", {
            entity,
            weights: inputs(s).filter((w) => w.weight > 0),
          });
          if (disposed) break;
          // Input set again since stays over what the App answered.
          mine.set(new Map([...mine.get()].filter(([name, w]) => sent.get(name) !== w)));
          read.set(answer);
        } catch (e) {
          if (!queued) mine.set(new Map());
          report(e as Error);
        }
      }
    } finally {
      sending = false;
    }
  }

  async function write(weightOf: (name: string, input: number) => number, gesture?: object) {
    const s = read.get();
    if (!s) return;
    const weights = Array.from({ length: MAX_EXPRESSIONS }, (_, i) => {
      const e = s.expressions[i];
      return e ? weightOf(e.name, e.input) : 0;
    });
    await undo.apply(
      [{ op: "mutate", entity, components: { "icicle.vrm.Expressions": { weights } } }],
      gesture,
    );
  }

  return {
    state: read.get,
    input: (name) =>
      mine.get().get(name) ?? read.get()?.expressions.find((e) => e.name === name)?.input ?? 0,
    lookAtType: lookAtType.get,
    async set(name, weight, gesture) {
      if (play) return write((n, input) => (n === name ? weight : input), gesture);
      mine.set(new Map(mine.get()).set(name, weight));
      await preview();
    },
    async zero() {
      if (play) return write(() => 0);
      const s = read.get();
      mine.set(new Map(s?.expressions.map((e) => [e.name, 0])));
      await preview();
    },
    dispose() {
      disposed = true;
      stop?.();
    },
  };
}
