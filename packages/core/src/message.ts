import {
  type AnyComponent,
  type ComponentValue,
  type Entity,
  entity,
  type Field,
  type Fields,
  type FieldsFor,
  type Layout,
  layoutOf,
  type Words,
} from "./component.ts";
import { type DefinedEntry, defineKind, type Kind } from "./registry.ts";

/** A type of data that Systems pass on through a buffer; its values have a Component Schema. */
export interface Message<F extends Fields = Fields> extends DefinedEntry<Message, "add"> {
  readonly id: string;
  readonly fields: F;
  readonly layout: Layout;
}

/** Shorthand for a Message whose fields match plain data interface `T`. */
export type MessageOf<T extends object> = Message<FieldsFor<T>>;

export type MessageValue<M extends Message> = ComponentValue<M>;

/** Messages are data contracts: they can only be added. */
export const MessageKind: Kind<Message, "add"> = defineKind<Message, "add">("icicle.message", {
  verbs: ["add"],
});

export function defineMessage<const F extends Fields>(id: string, fields: F): Message<F> {
  return MessageKind.define({ id, fields, layout: layoutOf(fields) } as unknown as Message<F>);
}

/** A Lifecycle Message: the Entity that gained or lost a tracked Component. */
export type LifecycleMessage = Message<{ readonly entity: Field<Entity> }>;

const lifecycle = new WeakMap<AnyComponent, readonly [LifecycleMessage, LifecycleMessage]>();
const lifecycleOf = (c: AnyComponent): readonly [LifecycleMessage, LifecycleMessage] => {
  if (!c.track) {
    throw new Error(`Component "${c.id}" is not tracked, so it has no Lifecycle Messages.`);
  }
  let pair = lifecycle.get(c);
  if (!pair) {
    pair = [
      defineMessage(`added(${c.id})`, { entity }),
      defineMessage(`removed(${c.id})`, { entity }),
    ];
    lifecycle.set(c, pair);
  }
  return pair;
};
/** Written when replay adds the tracked Component to an Entity, including by spawn. */
export const added = (c: AnyComponent): LifecycleMessage => lifecycleOf(c)[0];
/** Written when replay removes the tracked Component from an Entity, including by despawn. */
export const removed = (c: AnyComponent): LifecycleMessage => lifecycleOf(c)[1];

/** Where one Message type's log lives in the Pages. */
export interface MessageLogLayout {
  /** Sequence number of the first Segment's first value. */
  readonly base: number;
  /** Each Segment as [Page, byte offset], in sequence order. */
  readonly segments: readonly (readonly [number, number])[];
}

/** Page memory that Message logs take Segments from and return them to. */
export interface SegmentSource {
  /** Bytes at a 16-byte aligned offset, as [Page, byte offset]. */
  allocate(bytes: number): readonly [number, number];
  release(page: number, offset: number, bytes: number): void;
  buffer(page: number): ArrayBufferLike;
}

/** Every Message type's log; each value has a sequence number, counting writes of its type. */
export interface MessageStore {
  /** Appends the value; omitted fields are zero. */
  write(m: Message, value: unknown): void;
  /** Sequence numbers [first, end) of the values that have not expired. */
  live(m: Message): readonly [number, number];
  /** Decodes the values with sequence numbers [from, to), oldest first, each into a new object. */
  read(m: Message, from: number, to: number): IterableIterator<unknown>;
  /** Expires what was written before the previous Step ended, returning whole Segments. */
  endStep(): void;
  /** Where each Message type's log lives, by id. */
  layout(): Readonly<Record<string, MessageLogLayout>>;
  /** Takes the logs of another thread's store over the same Pages. */
  adopt(layout: Readonly<Record<string, MessageLogLayout>>): void;
}

/** Bytes of a log Segment, unless one value needs more. */
const SEGMENT_BYTES = 2 ** 14;

interface Log {
  readonly m: Message;
  /** Words per value. */
  readonly stride: number;
  /** Each field with its word offset in a value. */
  readonly fields: readonly (readonly [string, Field<unknown>, number])[];
  /** Values per Segment. */
  readonly per: number;
  readonly bytes: number;
  segments: { readonly at: readonly [number, number]; readonly words: Words }[];
  /** Sequence number of the first Segment's first value. */
  base: number;
  first: number;
  /** Sequence number of the first value written after the previous Step ended. */
  mark: number;
  end: number;
}

/** Message logs whose values are words in Segments of Pages, so every thread can read them. */
export function createMessageStore(
  messages: Iterable<Message>,
  source: SegmentSource,
): MessageStore {
  const logs = new Map<Message, Log>();
  for (const m of messages) {
    const stride = Math.max(1, m.layout.size / 4);
    const per = Math.max(1, Math.floor(SEGMENT_BYTES / (stride * 4)));
    const fields = Object.entries(m.fields).map(
      ([name, field]) => [name, field, (m.layout.offsets[name] as number) / 4] as const,
    );
    const bytes = Math.ceil((per * stride * 4) / 16) * 16;
    logs.set(m, {
      m,
      stride,
      fields,
      per,
      bytes,
      segments: [],
      base: 0,
      first: 0,
      mark: 0,
      end: 0,
    });
  }
  const byId = new Map([...logs.values()].map((log) => [log.m.id, log]));
  const logOf = (m: Message): Log => {
    const found = logs.get(m);
    if (!found) throw new Error(`Message "${m.id}" is not registered.`);
    return found;
  };
  const segment = (log: Log, at: readonly [number, number]) => {
    const buffer = source.buffer(at[0]);
    const words = log.per * log.stride;
    return {
      at,
      words: {
        f32: new Float32Array(buffer, at[1], words),
        u32: new Uint32Array(buffer, at[1], words),
        i32: new Int32Array(buffer, at[1], words),
      },
    };
  };
  return {
    write(m, value) {
      const log = logOf(m);
      const i = log.end - log.base;
      if (i === log.segments.length * log.per)
        log.segments.push(segment(log, source.allocate(log.bytes)));
      const { words } = log.segments[Math.floor(i / log.per)] as Log["segments"][number];
      const at = (i % log.per) * log.stride;
      words.u32.fill(0, at, at + log.stride);
      for (const [name, field, offset] of log.fields) {
        const v = (value as Record<string, unknown>)[name];
        if (v !== undefined) field.write(words, at + offset, v);
      }
      log.end++;
    },
    live(m) {
      const { first, end } = logOf(m);
      return [first, end];
    },
    *read(m, from, to) {
      const log = logOf(m);
      for (let s = from; s < to; s++) {
        const i = s - log.base;
        const { words } = log.segments[Math.floor(i / log.per)] as Log["segments"][number];
        const at = (i % log.per) * log.stride;
        const value: Record<string, unknown> = {};
        for (const [name, field, offset] of log.fields)
          value[name] = field.read(words, at + offset);
        yield value;
      }
    },
    endStep() {
      for (const log of logs.values()) {
        log.first = log.mark;
        log.mark = log.end;
        while (log.segments.length > 0 && log.base + log.per <= log.first) {
          const [page, offset] = (log.segments.shift() as Log["segments"][number]).at;
          source.release(page, offset, log.bytes);
          log.base += log.per;
        }
      }
    },
    layout() {
      const layout: Record<string, MessageLogLayout> = {};
      for (const log of logs.values()) {
        if (log.segments.length > 0)
          layout[log.m.id] = { base: log.base, segments: log.segments.map((s) => s.at) };
      }
      return layout;
    },
    adopt(layout) {
      for (const log of byId.values()) {
        const { base = 0, segments = [] } = layout[log.m.id] ?? {};
        const known = new Map(log.segments.map((s) => [`${s.at[0]},${s.at[1]}`, s]));
        log.base = base;
        log.segments = segments.map((at) => known.get(`${at[0]},${at[1]}`) ?? segment(log, at));
      }
    },
  };
}
