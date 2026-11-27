import type { App } from "./app.ts";
import { defineMethod, type MethodOf } from "./inspection-method.ts";
import { IcicleError } from "./protocol-client.ts";
import { closest, type DefinedEntry, defineKind, type Kind } from "./registry.ts";
import { defineObjectResource, type ObjectResource } from "./resource.ts";
import { schema } from "./schema.ts";
import { Time } from "./time.ts";

/** The number of the Step running now, or of the last one between Steps: from 0, every Step counted, Edit Mode ones too. Machine state, never in a World Hash. */
export interface StepNumber {
  value: number;
}
export const StepNumber: ObjectResource<StepNumber> = defineObjectResource<StepNumber>(
  "icicle.StepNumber",
  { state: false },
);

/** A deterministic count, such as Entities or Draw Buckets, that any Plugin can register. */
export interface PerfCounter {
  readonly id: string;
  read(app: App): number;
}

export const PerfCounterKind: Kind<PerfCounter, "add" | "replace" | "disable"> = defineKind<
  PerfCounter,
  "add" | "replace" | "disable"
>("icicle.perf_counter", {
  verbs: ["add", "replace", "disable"],
});

/** How many Entities are alive. */
export const entityCount: PerfCounter & DefinedEntry<PerfCounter, "add" | "replace" | "disable"> =
  PerfCounterKind.define({
    id: "icicle.entities",
    read: (app) =>
      app.world.archetypes.reduce((n, a) => a.chunks.reduce((m, chunk) => m + chunk.length, n), 0),
  });

const numbers = schema.record(schema.number());

const spans = schema.array(
  schema.object({
    schedule: schema.string(),
    iteration: schema.integer(),
    system: schema.string(),
    position: schema.integer(),
    thread: schema.union(schema.literal("app"), schema.integer()),
    startMs: schema.number(),
    endMs: schema.number(),
  }),
);
const schedules = schema.array(
  schema.object({
    schedule: schema.string(),
    wallMs: schema.number(),
    workMs: schema.number(),
    concurrency: schema.number(),
    criticalPathMs: schema.number(),
    criticalPath: schema.array(schema.string()),
  }),
);

export const perfProfile: MethodOf<"perf.profile"> = defineMethod({
  id: "perf.profile",
  summary: "Reads spans and Schedule summaries from the last completed Step.",
  effect: "read",
  params: schema.empty(),
  result: schema.object({ spans, schedules }),
  handle: (_, app) => app.profile,
});

export const perfProfiles: MethodOf<"perf.profiles"> = defineMethod({
  id: "perf.profiles",
  summary:
    "Reads the Step Profiles of the last 300 Steps from a cursor, numbered by Step, Edit Mode Steps included; spans only when asked for.",
  effect: "read",
  params: schema.object({
    since: schema.optional(schema.integer()),
    limit: schema.optional(schema.integer()),
    spans: schema.optional(schema.boolean()),
  }),
  result: schema.object({
    cursor: schema.integer(),
    profiles: schema.array(
      schema.object({
        step: schema.integer(),
        frame: schema.integer(),
        startMs: schema.number(),
        wallMs: schema.number(),
        schedules,
        spans: schema.optional(spans),
      }),
    ),
  }),
  handle({ since = 0, limit = Infinity, spans = false }, app) {
    const from = app.profiles.filter((p) => p.step >= since);
    const given = from.slice(0, Math.max(0, limit));
    const rest = from[given.length];
    return {
      // With nothing left to give, the cursor is the next Step's number, whether or not it is kept.
      cursor: rest ? rest.step : (app.world.resource(StepNumber)?.value ?? -1) + 1,
      profiles: given.map(({ spans: s, ...entry }) => (spans ? { ...entry, spans: s } : entry)),
    };
  },
});

export const perfRead: MethodOf<"perf.read"> = defineMethod({
  id: "perf.read",
  summary:
    "Reads the perf counters, all or by name, and the last Step's timings by the Host's clock.",
  effect: "read",
  params: schema.object({ names: schema.optional(schema.array(schema.string())) }),
  result: schema.object({
    frame: schema.integer(),
    counters: numbers,
    timings: schema.record(numbers),
  }),
  handle({ names }, app) {
    const all = app.registry.entries(PerfCounterKind).filter((e) => e.enabled);
    const ids = all.map((e) => e.id);
    for (const name of names ?? []) {
      if (!ids.includes(name)) {
        throw new IcicleError("icicle.unknown_name", `No perf counter is named "${name}".`, {
          candidates: closest(name, ids),
          hint: "Call perf.read without names to list every counter.",
        });
      }
    }
    const counters: Record<string, number> = {};
    for (const { id, value } of all) {
      if (!names || names.includes(id)) counters[id] = value.read(app);
    }
    return { frame: app.world.resource(Time).frame, counters, timings: app.timings };
  },
});
