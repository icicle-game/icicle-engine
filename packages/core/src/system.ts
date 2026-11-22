import { type CommandBuffer, type Commands, createCommandBuffer } from "./commands.ts";
import type { JsonValue } from "./component.ts";
import type { Log } from "./log.ts";
import type { Message, MessageValue } from "./message.ts";
import type { LogLevel } from "./protocol-client.ts";
import { cursorClass, type Query, type QuerySpec, type Term } from "./query.ts";
import { defineKind, type Kind } from "./registry.ts";
import type { AnyResource, ObjectResource, Resource, ResourceValue } from "./resource.ts";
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

/** Writes log records with the System's registered name as their source. */
export interface LogParam {
  readonly type: "log";
}

/** What a System writes log records through. */
export type Logger = {
  readonly [L in LogLevel]: (msg: string, data?: JsonValue) => void;
};

export type Param = QuerySpec | ResParam | WorldParam | CommandsParam | MessagesParam | LogParam;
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
}

/** `skip` makes a System a Simulation System: it does not run in Edit Mode. */
export type EditPolicy = "run" | "skip";

export interface SystemOptions {
  readonly pinned?: boolean;
  readonly edit?: EditPolicy;
}

export function system<const P extends Params>(
  id: string,
  params: P,
  run: (params: ParamValues<P>) => void,
  options: SystemOptions = {},
): System<P> {
  return {
    id,
    params,
    run,
    pinned: options.pinned ?? false,
    ...(options.edit && { edit: options.edit }),
  };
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
    } else if (p.type === "world") {
      exclusive = pinned = true;
    } else if (p.type === "messages") {
      (p.write ? write : read).add(p.message.id);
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

/**
 * Binds a System's parameters to a World once; the returned function gives them for one run.
 * Each Commands parameter's buffer is appended to `buffers`.
 */
export function bindParams(
  s: System,
  w: WorldData,
  buffers: CommandBuffer[],
  log: Log,
): () => ParamValues<Params> {
  const values: Record<string, unknown> = {};
  const objects: [string, ObjectResource<unknown>][] = [];
  for (const [name, p] of Object.entries(s.params)) {
    if ("terms" in p) values[name] = w.query(p);
    else if (p.type === "world") values[name] = w;
    else if (p.type === "commands") {
      const buffer = createCommandBuffer();
      buffers.push(buffer);
      values[name] = buffer;
    } else if (p.type === "messages") {
      const { message: m } = p;
      if (p.write) values[name] = { write: (value: unknown) => w.messages.write(m, value) };
      else {
        const unread = w.messages.reader(m);
        values[name] = { [Symbol.iterator]: () => unread()[Symbol.iterator]() };
      }
    } else if (p.type === "log") {
      const write = (level: LogLevel) => (msg: string, data?: JsonValue) =>
        log.write(level, s.id, msg, data);
      values[name] = {
        debug: write("debug"),
        info: write("info"),
        warn: write("warn"),
        error: write("error"),
      };
    } else if (p.resource.object) objects.push([name, p.resource]);
    else values[name] = resourceCursor(w, p.resource, p.write);
  }
  return () => {
    for (const [name, r] of objects) {
      const value = w.resource(r);
      if (value === undefined) {
        throw new Error(`System "${s.id}" reads Resource "${r.id}", which has not been inserted.`);
      }
      values[name] = value;
    }
    return values as ParamValues<Params>;
  };
}

/** A named group of Systems that constraints can target as one. */
export interface SystemSet {
  readonly id: string;
}

export const SystemSetKind: Kind<SystemSet> = defineKind<SystemSet>("icicle.systemSet", {
  verbs: ["add", "disable", "order"],
});

/** Replacing a System keeps its Schedule, System Sets and anchors; its Access comes from the replacement. */
export const SystemKind: Kind<System> = defineKind<System>("icicle.system", {
  verbs: ["add", "replace", "disable", "order"],
  anchorKinds: [SystemSetKind],
});
