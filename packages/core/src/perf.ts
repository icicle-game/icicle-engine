import type { App } from "./app.ts";
import type { InspectionMethod } from "./inspection.ts";
import { IcicleError, type InspectionMethods } from "./protocol-client.ts";
import { closest, defineKind, type Kind } from "./registry.ts";
import { schema } from "./schema.ts";
import { Time } from "./time.ts";

/** A deterministic count, such as Entities or Draw Buckets, that any Plugin can register. */
export interface PerfCounter {
  readonly id: string;
  read(app: App): number;
}

export const PerfCounterKind: Kind<PerfCounter> = defineKind<PerfCounter>("icicle.perf_counter", {
  verbs: ["add", "replace", "disable"],
});

/** How many Entities are alive. */
export const entityCount: PerfCounter = {
  id: "icicle.entities",
  read: (app) =>
    app.world.archetypes.reduce((n, a) => a.chunks.reduce((m, chunk) => m + chunk.length, n), 0),
};

type ReadParams = InspectionMethods["perf.read"]["params"];
type ReadResult = InspectionMethods["perf.read"]["result"];
const numbers = { type: "object", additionalProperties: { type: "number" } } as const;

export const perfProfile: InspectionMethod<
  InspectionMethods["perf.profile"]["params"],
  InspectionMethods["perf.profile"]["result"]
> = {
  id: "perf.profile",
  summary: "Reads spans and Schedule summaries from the last completed Step.",
  effect: "read",
  params: schema.object({}),
  result: schema.object({
    spans: schema.array(
      schema.object({
        schedule: schema.string(),
        iteration: schema.integer(),
        system: schema.string(),
        position: schema.integer(),
        thread: schema.union(schema.literal("app"), schema.integer()),
        startMs: schema.number(),
        endMs: schema.number(),
      }),
    ),
    schedules: schema.array(
      schema.object({
        schedule: schema.string(),
        wallMs: schema.number(),
        workMs: schema.number(),
        concurrency: schema.number(),
        criticalPathMs: schema.number(),
        criticalPath: schema.array(schema.string()),
      }),
    ),
  }),
  handle: (_, app) => app.profile,
};

export const perfRead: InspectionMethod<ReadParams, ReadResult> = {
  id: "perf.read",
  summary:
    "Reads the perf counters, all or by name, and the last Step's timings by the Host's clock.",
  effect: "read",
  params: schema.object({ names: schema.optional(schema.array(schema.string())) }),
  result: schema.object({
    frame: schema.integer(),
    counters: schema.raw<Record<string, number>>(numbers),
    timings: schema.raw<Record<string, Record<string, number>>>({
      type: "object",
      additionalProperties: numbers,
    }),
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
};
