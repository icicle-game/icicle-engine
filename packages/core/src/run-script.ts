import type { Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import type { JsonObject, JsonValue } from "./component.ts";
import { serveInspection } from "./inspection.ts";
import { IcicleError } from "./protocol-client.ts";
import { type Mismatch, type Schema, schema } from "./schema.ts";
import { Time } from "./time.ts";
import { parseDocument, tomlText } from "./toml.ts";

type Mutable<T> = { -readonly [K in keyof T]: T[K] };

/** Inspection Method calls by frame, each optionally with the result it must match. */
export interface RunScript {
  readonly format: "icicle.run@1";
  readonly steps: readonly {
    /** Runs after this many Steps; calls of one frame run in file order. */
    readonly frame: number;
    readonly call: string;
    readonly params?: JsonObject;
    readonly expect?: JsonValue;
  }[];
}

/** What one Run Script step did, at its position in the file. */
export interface StepOutcome {
  readonly index: number;
  readonly frame: number;
  readonly call: string;
  /** Absent when the call failed. */
  readonly result?: unknown;
  /** The failed call's IcicleError fields. */
  readonly error?: {
    readonly code: number;
    readonly kind: string;
    readonly message: string;
    readonly hint?: string;
    readonly path?: string;
    readonly candidates?: readonly string[];
    readonly details?: unknown;
  };
  /** Only for steps that have an expect. */
  readonly expect?: { readonly ok: boolean; readonly diff?: readonly Difference[] };
}

/** Where a result differs from what was expected; `actual` is absent when the result lacks the path. */
export interface Difference {
  /** Like `items[0].name`; empty for the result itself. */
  readonly path: string;
  readonly expected: JsonValue;
  readonly actual?: unknown;
}

export interface RunScriptReport {
  /** No call failed and every expect matched. */
  readonly ok: boolean;
  /** In file order. */
  readonly steps: readonly StepOutcome[];
}

export interface RunScriptOptions {
  /** Seconds each Step advances; 1/60 by default. */
  readonly dt?: Optional<number>;
}

/** Callbacks around each Step driven by a ScriptRunner. */
export interface ScriptRunnerHooks {
  /** Runs immediately before `app.step(dt)` at `frame`, after `frame`'s Run Script calls. */
  readonly beforeStep?: Optional<(frame: number) => void | Promise<void>>;
  /** Runs immediately after `app.step(dt)` advances to `frame`, before `frame`'s Run Script calls. */
  readonly afterStep?: Optional<(frame: number) => void | Promise<void>>;
}

/** Composable frame-by-frame runner for a validated Run Script against a started App. */
export interface ScriptRunner {
  /** Steps run so far, starting from `Time.frame` at creation (counts Steps even in Edit Mode). */
  readonly frame: number;
  /**
   * Runs any pending calls at the current frame, settles Assets, advances one Step with hooks,
   * and runs the new frame's calls. Returns the new `frame`.
   */
  stepFrame(hooks?: ScriptRunnerHooks): Promise<number>;
  /**
   * Runs any pending calls at the current frame and steps until `frame >= frames`, returning the
   * report of all executed steps so far.
   */
  runTo(frames: number, hooks?: ScriptRunnerHooks): Promise<RunScriptReport>;
  /** Snapshot of the outcomes executed so far, in file order. */
  report(): RunScriptReport;
}

/**
 * Validates `script` and returns a frame-by-frame runner for a started App.
 * Before each Step it waits for every loading Asset, so the same inputs give the same World Hash.
 */
export function createScriptRunner(
  app: App,
  script: RunScript,
  { dt = 1 / 60 }: RunScriptOptions = {},
): ScriptRunner {
  const mismatch = runScriptSchema.check(script, "");
  if (mismatch) {
    const where = mismatch.path ? `"${mismatch.path}"` : "it";
    const message = `Invalid Run Script: ${where} ${mismatch.message}.`;
    throw new IcicleError("icicle.invalid_script", message, { path: mismatch.path });
  }
  const send = serveInspection(app);
  const order = script.steps.map((step, index) => ({ ...step, index }));
  order.sort((a, b) => a.frame - b.frame);
  // Counts Steps itself: in Edit Mode Time stands still.
  let done = app.world.resource(Time).frame;
  const late = order[0];
  if (late && late.frame < done) {
    const message = `steps[${late.index}] runs at frame ${late.frame}, but the App has already run ${done} Steps.`;
    throw new IcicleError("icicle.bad_state", message);
  }
  const outcomes: Optional<StepOutcome>[] = new Array(script.steps.length);
  let next = 0;

  const runCallsAt = async (target: number): Promise<void> => {
    while (next < order.length && (order[next] as (typeof order)[number]).frame === target) {
      const { index, frame, call, params, expect } = order[next] as (typeof order)[number];
      next++;
      const request = { jsonrpc: "2.0", id: index, method: call, params };
      const { result, error } = JSON.parse((await send(JSON.stringify(request))) as string);
      const outcome: Mutable<StepOutcome> = error
        ? { index, frame, call, error: { code: error.code, message: error.message, ...error.data } }
        : { index, frame, call, result };
      if (expect !== undefined) {
        const diff = error ? [] : differences(expect, result, "");
        outcome.expect = diff.length > 0 ? { ok: false, diff } : { ok: !error };
      }
      outcomes[index] = outcome;
    }
  };

  const report = (): RunScriptReport => {
    const steps = outcomes.filter((s): s is StepOutcome => s !== undefined);
    return { ok: steps.every((s) => !s.error && s.expect?.ok !== false), steps };
  };

  const stepFrame = async (hooks?: ScriptRunnerHooks): Promise<number> => {
    await runCallsAt(done);
    await app.assets.settled();
    await hooks?.beforeStep?.(done);
    app.step(dt);
    done++;
    await hooks?.afterStep?.(done);
    await runCallsAt(done);
    return done;
  };

  const runTo = async (frames: number, hooks?: ScriptRunnerHooks): Promise<RunScriptReport> => {
    await runCallsAt(done);
    while (done < frames) await stepFrame(hooks);
    return report();
  };

  return {
    get frame() {
      return done;
    },
    stepFrame,
    runTo,
    report,
  };
}

/**
 * Steps the started App by fixed `dt` and calls each step's method once its frame is reached.
 * Before each Step it waits for every loading Asset, so the same inputs give the same World Hash.
 */
export async function runScript(
  app: App,
  script: RunScript,
  options?: RunScriptOptions,
): Promise<RunScriptReport> {
  const runner = createScriptRunner(app, script, options);
  const last = script.steps.reduce((max, s) => Math.max(max, s.frame), runner.frame);
  return runner.runTo(last);
}

const isNumber = (arg: unknown): boolean => typeof arg === "number";

interface Operator {
  /** Checked when the script is read, so `test` can trust its argument. */
  valid(arg: unknown): boolean;
  readonly shape: string;
  // biome-ignore lint/suspicious/noExplicitAny: `valid` has checked the argument.
  test(n: number, arg: any): boolean;
}

/** Number tests an expect can hold in place of a value, keyed by their single property. */
const operators: Readonly<Record<string, Operator>> = {
  $approx: {
    valid: (arg) => Array.isArray(arg) && arg.length === 2 && arg.every(isNumber),
    shape: "[value, tolerance]",
    test: (n, [v, tolerance]) => Math.abs(n - v) <= tolerance,
  },
  $gte: { valid: isNumber, shape: "a number", test: (n, min) => n >= min },
  $lte: { valid: isNumber, shape: "a number", test: (n, max) => n <= max },
};

/** The operator an expected object stands for, with its argument, if it is one. */
function operatorOf(value: object): Optional<[string, unknown]> {
  const entries = Object.entries(value);
  const [key] = entries[0] ?? [];
  return entries.length === 1 && key?.startsWith("$")
    ? (entries[0] as [string, unknown])
    : undefined;
}

function checkExpect(value: unknown, path: string): Optional<Mismatch> {
  if (Array.isArray(value)) {
    for (const [i, item] of value.entries()) {
      const problem = checkExpect(item, `${path}[${i}]`);
      if (problem) return problem;
    }
    return undefined;
  }
  if (typeof value !== "object" || value === null) return undefined;
  const found = operatorOf(value);
  if (found) {
    const [key, arg] = found;
    const op = operators[key];
    if (!op) return { path: join(path, key), message: "is not $approx, $gte or $lte" };
    return op.valid(arg) ? undefined : { path: join(path, key), message: `must be ${op.shape}` };
  }
  for (const [key, item] of Object.entries(value)) {
    const problem = checkExpect(item, join(path, key));
    if (problem) return problem;
  }
  return undefined;
}

const runScriptSchema: Schema<unknown> = schema.object({
  format: schema.literal("icicle.run@1"),
  steps: schema.array(
    schema.object({
      frame: schema.raw<number>({ type: "integer", minimum: 0 }, (v, path) =>
        Number.isSafeInteger(v) && (v as number) >= 0
          ? undefined
          : { path, message: "must be an integer >= 0" },
      ),
      call: schema.string(),
      params: schema.optional(
        schema.raw<JsonObject>({ type: "object" }, (v, path) =>
          typeof v === "object" && v !== null && !Array.isArray(v)
            ? undefined
            : { path, message: "must be an object" },
        ),
      ),
      expect: schema.optional(schema.raw<JsonValue>({}, checkExpect)),
    }),
  ),
});

/** The values of a Run Script file, TOML or JSON, with each `{ "$null" = true }` as null; `runScript` checks them. */
export function readRunScript(text: string): RunScript {
  const unmark = (v: JsonValue): JsonValue => {
    if (Array.isArray(v)) return v.map(unmark);
    if (typeof v !== "object" || v === null) return v;
    const entries = Object.entries(v);
    if (entries.length === 1 && (v as JsonObject).$null === true) return null;
    return Object.fromEntries(entries.map(([k, x]) => [k, unmark(x)]));
  };
  return unmark(parseDocument(text)) as unknown as RunScript;
}

/** The canonical TOML text of a Run Script; TOML has no null, so null is written `{ "$null" = true }`. */
export function runScriptText(script: RunScript): string {
  const mark = (v: JsonValue): JsonValue => {
    if (v === null) return { $null: true };
    if (Array.isArray(v)) return v.map(mark);
    if (typeof v !== "object") return v;
    return Object.fromEntries(Object.entries(v).map(([k, x]) => [k, mark(x)]));
  };
  return tomlText(mark(script as unknown as JsonValue) as JsonObject, runScriptSchema.json);
}

const join = (path: string, key: string): string => (path ? `${path}.${key}` : key);

/**
 * Objects match when every expected key matches; arrays need the same length and matching items;
 * `{$approx:[v,tol]}`, `{$gte:n}` and `{$lte:n}` compare numbers; anything else must be equal.
 */
function differences(expected: JsonValue, actual: unknown, path: string): Difference[] {
  const miss = (): Difference[] => [
    actual === undefined ? { path, expected } : { path, expected, actual },
  ];
  if (Array.isArray(expected)) {
    if (!Array.isArray(actual) || actual.length !== expected.length) return miss();
    return expected.flatMap((item, i) => differences(item, actual[i], `${path}[${i}]`));
  }
  if (typeof expected !== "object" || expected === null) {
    return expected === actual ? [] : miss();
  }
  const found = operatorOf(expected);
  if (found) {
    const [key, arg] = found;
    return typeof actual === "number" && operators[key]?.test(actual, arg) ? [] : miss();
  }
  if (typeof actual !== "object" || actual === null || Array.isArray(actual)) return miss();
  return Object.entries(expected).flatMap(([key, item]) =>
    differences(item as JsonValue, (actual as Record<string, unknown>)[key], join(path, key)),
  );
}
