import type { Optional } from "@icicle-engine/types";
import { hash64 } from "./hash.ts";
import type { ScheduleReport } from "./protocol-client.ts";

import {
  type Anchors,
  AppBuildError,
  type BuildIssue,
  type DefinedEntry,
  defineKind,
  type Entry,
  type Kind,
  type Registry,
} from "./registry.ts";
import {
  type Access,
  accessOf,
  conflicts,
  type EditPolicy,
  type System,
  SystemKind,
  SystemSetKind,
} from "./system.ts";

export type { ScheduleReport } from "./protocol-client.ts";

/** A named group of Systems that a Step runs as a whole, zero or more times. */
export interface Schedule extends DefinedEntry<Schedule, "add" | "order"> {
  readonly id: string;
  /** Whether its Systems run in Edit Mode unless they say otherwise; `run` when unset. */
  readonly edit?: Optional<EditPolicy>;
}

export interface ScheduleOptions extends Anchors {
  /** Whether its Systems run in Edit Mode unless they say otherwise; `run` when unset. */
  readonly edit?: Optional<EditPolicy>;
}

/** Plugins add Schedules and anchor them into the Step's main sequence. */
export const ScheduleKind: Kind<Schedule, "add" | "order"> = defineKind<Schedule, "add" | "order">(
  "icicle.schedule",
  {
    verbs: ["add", "order"],
  },
);

export function defineSchedule(id: string, options: ScheduleOptions = {}): Schedule {
  const { edit, ...anchors } = options;
  const value = (edit !== undefined ? { id, edit } : { id }) as Schedule;
  return ScheduleKind.define(value, anchors.before || anchors.after ? anchors : undefined);
}

/** Runs in the first Step only. */
export const Startup = "icicle.startup";
export const First = "icicle.first";
/** Runs zero or more times per Step, once per fixed step the Step's `dt` completes. */
export const FixedUpdate = "icicle.fixedUpdate";
export const Update = "icicle.update";
export const PostUpdate = "icicle.postUpdate";
export const Last = "icicle.last";
/** The only place the render side reads the World; its Systems are Pinned. */
export const Extract = "icicle.extract";
export const Render = "icicle.render";
/** The Step's main sequence, each Schedule after the one before it. */
export const mainSchedules: readonly string[] = [
  Startup,
  First,
  FixedUpdate,
  Update,
  PostUpdate,
  Last,
  Extract,
  Render,
];

/** Where a System was added. */
export interface Placement {
  readonly schedule: string;
  readonly sets: readonly string[];
}

export interface FrozenSystem {
  readonly entry: Entry<System>;
  /** Disabled Systems keep their slot so constraints through them still hold, but never run. */
  readonly enabled: boolean;
  readonly access: Access;
  /** Whether it runs in Edit Mode. */
  readonly edit: EditPolicy;
}

export interface FrozenSchedule {
  readonly id: string;
  /** In linear order. */
  readonly systems: readonly FrozenSystem[];
}

export type AmbiguityPolicy = "warn" | "error";

/**
 * Freezes the order of the Schedules and of the Systems in each: explicit constraints first,
 * then registration order.
 */
export function buildSchedules(
  registry: Registry,
  placements: ReadonlyMap<string, Placement>,
  ambiguity: AmbiguityPolicy,
): { schedules: FrozenSchedule[]; report: ScheduleReport } {
  const issues: BuildIssue[] = [];
  const scheduleEntries = registry.entries(ScheduleKind);
  const scheduleIds = scheduleEntries.map((e) => e.id);
  const sets = new Map(registry.entries(SystemSetKind).map((e) => [e.id, e]));
  const systems = registry.entries(SystemKind);

  const main = linearize(
    scheduleIds.length,
    scheduleEntries.flatMap((e, i) => edges(i, e, (id) => [scheduleIds.indexOf(id)])),
  );
  if (main.stuck.length > 0) {
    const ids = main.stuck.map((i) => scheduleIds[i] as string);
    issues.push(cycle(ScheduleKind.id, "Step", ids, ids));
  }

  for (const entry of systems) {
    const placement = placements.get(entry.id);
    const unknown = (kind: string, id: string) =>
      issues.push({
        code: "registry/unknown-id",
        kind,
        id,
        plugins: [entry.plugin],
        message: `System "${entry.id}" (Plugin "${entry.plugin}") is added to ${kind} "${id}", which is not registered.`,
      });
    if (!placement) {
      issues.push({
        code: "schedule/unplaced",
        kind: SystemKind.id,
        id: entry.id,
        plugins: [entry.plugin],
        message: `System "${entry.id}" (Plugin "${entry.plugin}") is not in any Schedule.`,
        hint: "Add Systems with addSystems.",
      });
    } else {
      if (!scheduleIds.includes(placement.schedule)) unknown(ScheduleKind.id, placement.schedule);
      for (const set of placement.sets) if (!sets.has(set)) unknown(SystemSetKind.id, set);
    }
    const problem = slicingProblem(entry.value);
    if (problem) {
      issues.push({
        code: "system/parallel",
        kind: SystemKind.id,
        id: entry.id,
        plugins: [entry.plugin],
        message: problem,
      });
    }
  }

  const schedules: FrozenSchedule[] = [];
  const report: ScheduleReport["schedules"][number][] = [];
  for (const i of main.order) {
    const { id, value: schedule } = scheduleEntries[i] as Entry<Schedule>;
    const members = systems.filter((e) => placements.get(e.id)?.schedule === id);
    const setsOf = (e: Entry<System>) => placements.get(e.id)?.sets ?? [];
    const inSet = (set: string) => members.flatMap((e, i) => (setsOf(e).includes(set) ? [i] : []));
    /** Members an anchor names: the System itself, or every member of the System Set. */
    const targets = (anchor: string) => {
      const i = members.findIndex((e) => e.id === anchor);
      return i >= 0 ? [i] : inSet(anchor);
    };
    const graph = [
      ...members.flatMap((e, i) => edges(i, e, targets)),
      ...[...sets.values()].flatMap((set) => inSet(set.id).flatMap((i) => edges(i, set, targets))),
    ].filter(([a, b]) => a !== b);
    const { order, stuck } = linearize(members.length, graph);
    if (stuck.length > 0) {
      const stuckIds = stuck.map((i) => members[i]?.id as string);
      const plugins = stuck.map((i) => members[i]?.plugin as string);
      issues.push(cycle(ScheduleKind.id, `Schedule "${id}"`, stuckIds, plugins, id));
      continue;
    }

    const frozen = order.map((i): FrozenSystem => {
      const entry = members[i] as Entry<System>;
      const access = accessOf(entry.value);
      return {
        entry,
        enabled: entry.enabled && setsOf(entry).every((s) => sets.get(s)?.enabled !== false),
        access: id === Extract ? { ...access, pinned: true } : access,
        edit: entry.value.edit ?? schedule.edit ?? "run",
      };
    });
    const reach = reachability(members.length, graph);
    const pairs: [string, string][] = [];
    const ambiguous: [string, string][] = [];
    frozen.forEach((a, i) => {
      for (const b of frozen.slice(i + 1)) {
        if (!a.enabled || !b.enabled || !conflicts(a.access, b.access)) continue;
        const pair: [string, string] = [a.entry.id, b.entry.id];
        pairs.push(pair);
        const [ia, ib] = [members.indexOf(a.entry), members.indexOf(b.entry)];
        if (!reach[ia]?.has(ib) && !reach[ib]?.has(ia)) ambiguous.push(pair);
      }
    });
    if (ambiguity === "error") {
      for (const [a, b] of ambiguous) {
        issues.push({
          code: "schedule/ambiguity",
          kind: SystemKind.id,
          id: a,
          plugins: [a, b].map((s) => members.find((e) => e.id === s)?.plugin as string),
          message: `Systems "${a}" and "${b}" in Schedule "${id}" conflict and are ordered only by registration order.`,
          hint: `Order one before the other with before or after.`,
        });
      }
    }
    schedules.push({ id, systems: frozen });
    report.push({
      id,
      systems: frozen.map(({ entry, enabled, access, edit }) => ({
        id: entry.id,
        plugin: entry.plugin,
        overriddenBy: entry.overriddenBy,
        enabled,
        sets: setsOf(entry),
        before: entry.before,
        after: entry.after,
        ...access,
        edit,
        ...(entry.value.parallel !== undefined && { parallel: entry.value.parallel }),
        ...(entry.value.slicePartitions !== undefined && {
          slicePartitions: entry.value.slicePartitions,
        }),
      })),
      conflicts: pairs,
      ambiguities: ambiguous,
    });
  }
  if (issues.length > 0) throw new AppBuildError(issues);
  return { schedules, report: { schedules: report, hash: hash64(JSON.stringify(report)) } };
}

/** Why a sliced System cannot be sliced; undefined when it can, or is not sliced. */
function slicingProblem({ id, params, parallel, slicePartitions }: System): Optional<string> {
  if (
    slicePartitions !== undefined &&
    (parallel === undefined || !Number.isSafeInteger(slicePartitions) || slicePartitions < 1)
  ) {
    return `System "${id}" must specify a sliced Query and a positive integer for its partition count.`;
  }
  if (parallel === undefined) return undefined;
  if (!(params[parallel] && "terms" in params[parallel])) {
    return `System "${id}" is sliced by "${parallel}", which is not one of its Query parameters.`;
  }
  if (
    slicePartitions &&
    slicePartitions > 1 &&
    params[parallel].terms.some((t) => t.component.object)
  ) {
    return `System "${id}" partitions a Query that accesses an Object Component.`;
  }
  const rule =
    "slices may run at once, so it may write only through its Queries, Commands and Messages";
  for (const p of Object.values(params)) {
    if ("terms" in p) continue;
    if (p.type === "world") return `Sliced System "${id}" takes the World; ${rule}.`;
    if (p.type === "res" && p.write) {
      return `Sliced System "${id}" writes Resource "${p.resource.id}"; ${rule}.`;
    }
  }
  return undefined;
}

/** Edges `[earlier, later]` from one node's anchors. */
function edges(
  node: number,
  anchors: { readonly before: readonly string[]; readonly after: readonly string[] },
  targets: (anchor: string) => readonly number[],
): [number, number][] {
  return [
    ...anchors.before.flatMap((a) => targets(a).map((t): [number, number] => [node, t])),
    ...anchors.after.flatMap((a) => targets(a).map((t): [number, number] => [t, node])),
  ].filter(([a, b]) => a >= 0 && b >= 0);
}

/** A topological order that always takes the earliest-registered ready node; `stuck` nodes are on or behind a cycle. */
function linearize(
  count: number,
  graph: readonly (readonly [number, number])[],
): { order: number[]; stuck: number[] } {
  const indegree = new Array<number>(count).fill(0);
  for (const [, b] of graph) indegree[b] = (indegree[b] as number) + 1;
  const order: number[] = [];
  const done = new Set<number>();
  for (;;) {
    const next = indegree.findIndex((d, i) => d === 0 && !done.has(i));
    if (next < 0) break;
    done.add(next);
    order.push(next);
    for (const [a, b] of graph) if (a === next) indegree[b] = (indegree[b] as number) - 1;
  }
  const stuck = indegree.flatMap((_, i) => (done.has(i) ? [] : [i]));
  return { order, stuck };
}

/** For each node, every node that must come after it. */
function reachability(count: number, graph: readonly (readonly [number, number])[]): Set<number>[] {
  const reach = Array.from({ length: count }, () => new Set<number>());
  const visit = (from: number, node: number): void => {
    for (const [a, b] of graph) {
      if (a !== node || reach[from]?.has(b)) continue;
      reach[from]?.add(b);
      visit(from, b);
    }
  };
  for (let i = 0; i < count; i++) visit(i, i);
  return reach;
}

const cycle = (
  kind: string,
  where: string,
  ids: readonly string[],
  plugins: readonly string[],
  id = ids[0] as string,
): BuildIssue => ({
  code: "schedule/cycle",
  kind,
  id,
  plugins: [...new Set(plugins)],
  message: `The order constraints in ${where} form a cycle through ${ids.map((s) => `"${s}"`).join(", ")}.`,
  hint: "Remove one of the before or after constraints between them.",
});
