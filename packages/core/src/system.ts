import type { Optional } from "@icicle-engine/types";
import type { AssetHandle, AssetKind } from "./asset.ts";
import {
  type CommandBuffer,
  type Commands,
  createCommandBuffer,
  createWordCommands,
} from "./commands.ts";
import type { JsonValue } from "./component.ts";
import type { Hierarchy } from "./hierarchy.ts";
import type { Message, MessageStore, MessageValue } from "./message.ts";
import type { LogLevel } from "./protocol-client.ts";
import {
  cursorClass,
  type Query,
  type QueryData,
  type QuerySpec,
  type Slice,
  type Term,
} from "./query.ts";
import {
  type Anchors,
  attachEntry,
  type DefinedEntry,
  defineKind,
  type IdRef,
  type Kind,
} from "./registry.ts";
import type { AnyResource, ObjectResource, Resource, ResourceValue } from "./resource.ts";
import type { Schedule } from "./schedule.ts";
import type { ScreenPrinter, ScreenPrintOptions } from "./screen.ts";
import type { Column, World, WorldData } from "./world.ts";

/** Reads, or with `write` writes, one Resource. */
export interface ResParam<R extends AnyResource = AnyResource, W extends boolean = boolean> {
  readonly type: "res";
  readonly resource: R;
  readonly write: W;
}

/** The whole World, which makes the System an Exclusive System. */
export interface WorldParam {
  readonly type: "world";
}

/** Commands that apply at the next Sync Point. */
export interface CommandsParam {
  readonly type: "commands";
}

/** Reads, or with `write` writes, one Message type. */
export interface MessagesParam<M extends Message = Message, W extends boolean = boolean> {
  readonly type: "messages";
  readonly message: M;
  readonly write: W;
}

/** Iterating gives the Messages written since this System last iterated them, oldest first. */
export type MessageReader<M extends Message> = Iterable<Readonly<MessageValue<M>>>;

export interface MessageWriter<M extends Message> {
  /** Omitted fields are zero. */
  write(value: Partial<MessageValue<M>>): void;
}

/**
 * Writes log records with the System's registered name as their source. They reach the App's log
 * when the Schedule Run ends or the Step fails, in linear order, then Slice order, then the order
 * written, whichever thread wrote them first.
 */
export interface LogParam {
  readonly type: "log";
}

/** What a System writes log records through. */
export type Logger = {
  readonly [L in LogLevel]: (msg: string, data?: JsonValue) => void;
};

/**
 * Prints over the picture of the App's Windows. Prints reach the screen as log records reach the
 * log, whichever thread made them first.
 */
export interface ScreenParam {
  readonly type: "screen";
}

/** Reads the Hierarchy, which changes only at Sync Points, so any thread may read it. */
export interface HierarchyParam {
  readonly type: "hierarchy";
}

/**
 * Reads the data of one Asset Kind's ready Assets, which the Pages hold a copy of, so any thread
 * may read it. The copy changes only when loads and releases take effect.
 */
export interface AssetDataParam<T = unknown> {
  readonly type: "assetData";
  readonly kind: AssetKind<T>;
}

/** The data of one Asset Kind's ready Assets. */
export interface AssetData<T> {
  /** Undefined unless the Asset is ready and of this Asset Kind. */
  get(handle: AssetHandle): Optional<T>;
}

export type Param =
  | QuerySpec
  | ResParam
  | WorldParam
  | CommandsParam
  | MessagesParam
  | LogParam
  | ScreenParam
  | HierarchyParam
  | AssetDataParam;
export type Params = Readonly<Record<string, Param>>;

export const res = <R extends AnyResource>(resource: R): ResParam<R, false> => ({
  type: "res",
  resource,
  write: false,
});
export const resMut = <R extends AnyResource>(resource: R): ResParam<R, true> => ({
  type: "res",
  resource,
  write: true,
});
export const world = (): WorldParam => ({ type: "world" });
export const logger = (): LogParam => ({ type: "log" });
export const screen = (): ScreenParam => ({ type: "screen" });
export const hierarchy = (): HierarchyParam => ({ type: "hierarchy" });
export function assetData<T>(kind: AssetKind<T>): AssetDataParam<T> {
  if (!kind.encode) {
    throw new Error(`Asset Kind "${kind.id}" has no encode, so the Pages hold none of its data.`);
  }
  return { type: "assetData", kind };
}
export const commands = (): CommandsParam => ({ type: "commands" });
export const readMessages = <M extends Message>(message: M): MessagesParam<M, false> => ({
  type: "messages",
  message,
  write: false,
});
export const writeMessages = <M extends Message>(message: M): MessagesParam<M, true> => ({
  type: "messages",
  message,
  write: true,
});

type ParamValue<P> =
  P extends QuerySpec<infer T>
    ? Query<T>
    : P extends ResParam<infer R, infer W>
      ? R extends Resource
        ? W extends true
          ? ResourceValue<R>
          : Readonly<ResourceValue<R>>
        : R extends ObjectResource<infer T>
          ? T
          : never
      : P extends WorldParam
        ? World
        : P extends CommandsParam
          ? Commands
          : P extends MessagesParam<infer M, infer W>
            ? W extends true
              ? MessageWriter<M>
              : MessageReader<M>
            : P extends LogParam
              ? Logger
              : P extends ScreenParam
                ? ScreenPrinter
                : P extends HierarchyParam
                  ? Hierarchy
                  : P extends AssetDataParam<infer T>
                    ? AssetData<T>
                    : never;

export type ParamValues<P extends Params> = { [K in keyof P]: ParamValue<P[K]> };

/** A System as data: its registered id, the parameters it declares, and what it does with them. */
export interface System<P extends Params = Params> {
  readonly id: string;
  readonly params: P;
  run(params: ParamValues<P>): void;
  /** Declared Pinned; a System is also Pinned when its Access says so. */
  readonly pinned: boolean;
  /** Whether it runs in Edit Mode; unset, its Schedule decides. */
  readonly edit?: EditPolicy;
  /** The Query parameter it is sliced by: `run` sees one Slice of that Query. */
  readonly parallel?: string;
  /** How many row ranges per Chunk to give its sliced Query, one by default. */
  readonly slicePartitions?: number;
  /** Does what `run` would for each of the Slices, one after another. */
  runSlices?(params: ParamValues<P>, slices: readonly Slice[]): void;
}

/** `skip` makes a System a Simulation System: it does not run in Edit Mode. */
export type EditPolicy = "run" | "skip";

/** A System anchored to a Schedule; directly registrable in `Plugin.register`. */
export interface PlacedSystem<P extends Params = Params>
  extends System<P>,
    DefinedEntry<System, "add" | "replace" | "disable" | "order"> {}

interface SystemSpecBase<P extends Params> {
  readonly id: string;
  readonly params?: P;
  run(params: ParamValues<P>): void;
  readonly pinned?: Optional<boolean>;
  readonly edit?: Optional<EditPolicy>;
}

/** A System placed into a Schedule (with optional System Sets and anchors). */
export interface PlacedSystemSpec<P extends Params = Record<never, never>>
  extends SystemSpecBase<P>,
    Anchors {
  /** The Schedule this System runs in (Schedule id string or `Schedule` object). */
  readonly on: IdRef<Schedule>;
  /** System Sets this System joins. */
  readonly in?: Optional<readonly IdRef<SystemSet>[]>;
}

/** A standalone System without Schedule placement, for `replace(SystemKind, target, sys)`. */
export interface StandaloneSystemSpec<P extends Params = Record<never, never>>
  extends SystemSpecBase<P> {
  readonly on?: undefined;
  readonly in?: undefined;
  readonly before?: undefined;
  readonly after?: undefined;
}

export function defineSystem<const P extends Params = Record<never, never>>(
  spec: PlacedSystemSpec<P>,
): PlacedSystem<P>;
export function defineSystem<const P extends Params = Record<never, never>>(
  spec: StandaloneSystemSpec<P>,
): System<P>;
export function defineSystem<const P extends Params = Record<never, never>>(
  spec: PlacedSystemSpec<P> | StandaloneSystemSpec<P>,
): System<P> | PlacedSystem<P> {
  const params = (spec.params ?? {}) as P;
  let parallel: Optional<string>;
  let slicePartitions: Optional<number>;
  for (const [key, p] of Object.entries(params)) {
    if ("parallel" in p && p.parallel === true) {
      if (parallel !== undefined) {
        throw new Error(
          `System "${spec.id}" declares multiple parallelQuery parameters ("${parallel}" and "${key}"); at most one is allowed.`,
        );
      }
      parallel = key;
      slicePartitions = (p as { readonly slicePartitions?: Optional<number> }).slicePartitions;
    }
  }
  const sys: System<P> = {
    id: spec.id,
    params,
    run: spec.run,
    pinned: spec.pinned ?? false,
    ...(spec.edit && { edit: spec.edit }),
    ...(parallel !== undefined && { parallel }),
    ...(slicePartitions !== undefined && { slicePartitions }),
  };
  if (spec.on === undefined) return sys;
  const placement = {
    ...(spec.in && { in: spec.in }),
    ...(spec.before && { before: spec.before }),
    ...(spec.after && { after: spec.after }),
  };
  return attachEntry(SystemKind, sys, (app) => {
    app.addSystems(spec.on, [sys], placement);
  }) as PlacedSystem<P>;
}

/** What a System reads and writes, by Component and Resource id, and where it must run. */
export interface Access {
  readonly read: readonly string[];
  readonly write: readonly string[];
  /** Runs alone and may change the World's structure. */
  readonly exclusive: boolean;
  /** Runs only on the App Thread. */
  readonly pinned: boolean;
}

export function accessOf(s: System): Access {
  const read = new Set<string>();
  const write = new Set<string>();
  let exclusive = false;
  let pinned = s.pinned;
  for (const p of Object.values(s.params)) {
    if ("terms" in p) {
      for (const { component, access } of p.terms as readonly Term[]) {
        (access === "write" ? write : read).add(component.id);
        pinned ||= component.object;
      }
      // A changed filter reads the Chunk's change ticks, which writers of that Component set.
      for (const c of (p as QuerySpec).filters.changed ?? []) read.add(c.id);
    } else if (p.type === "world") {
      exclusive = pinned = true;
    } else if (p.type === "messages") {
      (p.write ? write : read).add(p.message.id);
    } else if (p.type === "hierarchy") {
      read.add("icicle.Hierarchy");
    } else if (p.type === "assetData") {
      read.add(`assetData(${p.kind.id})`);
    } else if (p.type === "res") {
      (p.write ? write : read).add(p.resource.id);
      pinned ||= p.resource.object;
    }
  }
  return {
    read: [...read].filter((id) => !write.has(id)).sort(),
    write: [...write].sort(),
    exclusive,
    pinned,
  };
}

/** Whether running the two Systems at once could change the result. */
export const conflicts = (a: Access, b: Access): boolean =>
  a.exclusive ||
  b.exclusive ||
  a.write.some((id) => b.write.includes(id) || b.read.includes(id)) ||
  b.write.some((id) => a.read.includes(id));

/** A live view of a Resource's value; it writes in place when `writable`. */
export function resourceCursor<R extends Resource>(
  w: WorldData,
  r: R,
  writable: boolean,
): ResourceValue<R> {
  const cursor = new (cursorClass(r, writable))();
  cursor.column = w.resourceWords(r) as Column;
  return cursor as unknown as ResourceValue<R>;
}

/** A System's parameters bound to a World. */
export interface BoundParams {
  /**
   * Starts a run: every Query compares `changed` against the System's previous run.
   * Returns how many Slices a sliced System has; 0 for any other System.
   */
  begin(): number;
  /** The Slices from `from` to `to` of the run, that one excluded. */
  slicesIn(from: number, to: number): readonly Slice[];
  /**
   * Starts a run as another thread's copy decided: each Query's previous run and each Message
   * reader's window, by parameter name.
   */
  resume(
    lastRuns: Readonly<Record<string, Optional<number>>>,
    windows: Readonly<Record<string, Window>>,
  ): void;
  /** Each Query's previous run by parameter name, once the run has begun. */
  lastRuns(): Record<string, Optional<number>>;
  /** Each Message reader's window by parameter name, fixed when the run began. */
  windows(): Record<string, Window>;
  /** The names that `lastRuns` and `windows` give, in their order. */
  readonly queryNames: readonly string[];
  readonly readerNames: readonly string[];
  /** The Message readers, by parameter name, iterated since `values` was last called. */
  iterated(): string[];
  /** Moves on the cursors of Message readers that another thread's copy iterated in this run. */
  iteratedElsewhere(names: readonly string[]): void;
  /** The values for the run, or for one slice of it; each call records into Commands of its own. */
  values(slice?: Slice): ParamValues<Params>;
  /** The run's Commands in replay order; the Sync Point empties them. */
  readonly commands: CommandBuffer[];
  /** The run's log records and screen prints, one list for each `values` call, in order. */
  readonly logs: LogRecords[];
}

/** Log records and screen prints of one Slice, or of an unsliced System Run, in the order written. */
export type LogRecords = (
  | readonly [LogLevel, string, JsonValue?]
  | readonly ["print", string, ScreenPrintOptions?]
  | readonly ["clear", string?]
)[];

/** The sequence numbers [from, to) of the Messages a reader sees in a run. */
export type Window = readonly [number, number];

/** Binds a System's parameters to a World once; Message writes go to `messages`. */
export function bindParams(
  s: System,
  w: WorldData,
  messages: Pick<MessageStore, "write"> = w.messages,
): BoundParams {
  const values: Record<string, unknown> = {};
  const objects: [string, ObjectResource<unknown>][] = [];
  const queries: [string, QueryData][] = [];
  const commandParams: string[] = [];
  const commands: CommandBuffer[] = [];
  const logs: LogRecords[] = [];
  const logParams: string[] = [];
  const screenParams: string[] = [];
  /** Each Message reader's cursor, the window its run reads, and whether it was iterated. */
  const readers = new Map<
    string,
    { m: Message; cursor: number; from: number; to: number; read: boolean }
  >();
  for (const [name, p] of Object.entries(s.params)) {
    if ("terms" in p) {
      const q = w.query(p) as QueryData;
      queries.push([name, q]);
      values[name] = q;
    } else if (p.type === "world") values[name] = w;
    else if (p.type === "commands") commandParams.push(name);
    else if (p.type === "messages") {
      const { message: m } = p;
      if (p.write) values[name] = { write: (value: unknown) => messages.write(m, value) };
      else {
        const reader = { m, cursor: w.messages.live(m)[0], from: 0, to: 0, read: false };
        readers.set(name, reader);
        values[name] = {
          [Symbol.iterator]: () => {
            reader.read = true;
            reader.cursor = reader.to;
            return w.messages.read(m, reader.from, reader.to);
          },
        };
      }
    } else if (p.type === "log") logParams.push(name);
    else if (p.type === "screen") screenParams.push(name);
    else if (p.type === "hierarchy")
      values[name] = {
        children: w.children,
        hasChildren: w.hasChildren,
        forEachChild: w.forEachChild,
      };
    else if (p.type === "assetData") values[name] = assetDataOf(w, p.kind);
    else if (p.resource.object) objects.push([name, p.resource]);
    else values[name] = resourceCursor(w, p.resource, p.write);
  }
  const sliced = s.parallel === undefined ? undefined : (values[s.parallel] as QueryData);
  /** With kernels, the Slices of one thread record one after another. */
  const shared = w.kernels && commandParams.length === 1 ? createWordCommands(w) : undefined;
  const forget = (): void => {
    commands.length = logs.length = 0;
    shared?.empty();
  };
  return {
    begin() {
      for (const [, q] of queries) q.begin();
      for (const r of readers.values()) {
        const [first, end] = w.messages.live(r.m);
        r.from = Math.max(r.cursor, first);
        r.to = end;
      }
      forget();
      return sliced ? sliced.sliceCount(s.slicePartitions) : 0;
    },
    resume(lastRuns, windows) {
      for (const [name, q] of queries) q.resume(lastRuns[name]);
      for (const [name, r] of readers) [r.from, r.to] = windows[name] as Window;
      forget();
    },
    slicesIn: (from, to) => (sliced ? sliced.slicesIn(from, to, s.slicePartitions) : []),
    lastRuns: () => Object.fromEntries(queries.map(([name, q]) => [name, q.lastRun])),
    windows: () => Object.fromEntries([...readers].map(([name, r]) => [name, [r.from, r.to]])),
    queryNames: queries.map(([name]) => name),
    readerNames: [...readers.keys()],
    iterated: () => [...readers].filter(([, r]) => r.read).map(([name]) => name),
    iteratedElsewhere(names) {
      for (const name of names) {
        const r = readers.get(name);
        if (r) r.cursor = r.to;
      }
    },
    values(slice) {
      for (const r of readers.values()) r.read = false;
      for (const [name, r] of objects) {
        const value = w.resource(r);
        if (value === undefined) {
          throw new Error(
            `System "${s.id}" reads Resource "${r.id}", which has not been inserted.`,
          );
        }
        values[name] = value;
      }
      if (sliced) sliced.only = slice;
      if (shared) {
        if (commands[0] === shared) shared.mark();
        else {
          commands.unshift(shared);
          values[commandParams[0] as string] = shared;
        }
      } else
        for (const name of commandParams) {
          const buffer = w.kernels ? createWordCommands(w) : createCommandBuffer();
          commands.push(buffer);
          values[name] = buffer;
        }
      if (logParams.length + screenParams.length > 0) {
        const records: LogRecords = [];
        logs.push(records);
        const write = (level: LogLevel) => (msg: string, data?: JsonValue) =>
          void records.push(data === undefined ? [level, msg] : [level, msg, data]);
        const logger: Logger = {
          debug: write("debug"),
          info: write("info"),
          warn: write("warn"),
          error: write("error"),
        };
        for (const name of logParams) values[name] = logger;
        const screen: ScreenPrinter = {
          print: (text, options) =>
            void records.push(options === undefined ? ["print", text] : ["print", text, options]),
          clear: (key) => void records.push(key === undefined ? ["clear"] : ["clear", key]),
        };
        for (const name of screenParams) values[name] = screen;
      }
      return values as ParamValues<Params>;
    },
    commands,
    logs,
  };
}

function assetDataOf<T>(w: WorldData, kind: AssetKind<T>): AssetData<T> {
  return {
    get: (handle) =>
      w.assetData.get(handle, kind.id, (bytes) => {
        const data = kind.decode(bytes, {
          path: `Asset ${handle}`,
          load: () => {
            throw new Error(
              `Asset Kind "${kind.id}" loads other Assets as it decodes from the Pages.`,
            );
          },
          warn: () => {},
          registry: w.registry,
        });
        if (data instanceof Promise) {
          throw new Error(
            `Asset Kind "${kind.id}" decodes asynchronously, so it cannot decode from the Pages.`,
          );
        }
        return data;
      }),
  };
}

/** A named group of Systems that constraints can target as one. */
export interface SystemSet extends DefinedEntry<SystemSet, "add" | "disable" | "order"> {
  readonly id: string;
}

export const SystemSetKind: Kind<SystemSet, "add" | "disable" | "order"> = defineKind<
  SystemSet,
  "add" | "disable" | "order"
>("icicle.systemSet", {
  verbs: ["add", "disable", "order"],
});

export function defineSystemSet(id: string, anchors?: Anchors): SystemSet {
  return SystemSetKind.define({ id } as SystemSet, anchors);
}

/** Replacing a System keeps its Schedule, System Sets and anchors; its Access comes from the replacement. */
export const SystemKind: Kind<System, "add" | "replace" | "disable" | "order"> = defineKind<
  System,
  "add" | "replace" | "disable" | "order"
>("icicle.system", {
  verbs: ["add", "replace", "disable", "order"],
  anchorKinds: [SystemSetKind],
});
