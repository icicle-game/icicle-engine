import {
  type AnyComponent,
  type ComponentValue,
  type Entity,
  entity,
  type Field,
  type Fields,
  type Layout,
  layoutOf,
  type Words,
} from "./component.ts";
import { defineKind, type Kind } from "./registry.ts";

/** A type of data that Systems pass on through a buffer; its values have a Component Schema. */
export interface Message<F extends Fields = Fields> {
  readonly id: string;
  readonly fields: F;
  readonly layout: Layout;
}

export type MessageValue<M extends Message> = ComponentValue<M>;

export function message<const F extends Fields>(id: string, fields: F): Message<F> {
  return { id, fields, layout: layoutOf(fields) };
}

/** Messages are data contracts: they can only be added. */
export const MessageKind: Kind<Message> = defineKind<Message>("icicle.message", { verbs: ["add"] });

/** A Lifecycle Message: the Entity that gained or lost a tracked Component. */
export type LifecycleMessage = Message<{ readonly entity: Field<Entity> }>;

const lifecycle = new WeakMap<AnyComponent, readonly [LifecycleMessage, LifecycleMessage]>();
const lifecycleOf = (c: AnyComponent): readonly [LifecycleMessage, LifecycleMessage] => {
  if (!c.track) {
    throw new Error(`Component "${c.id}" is not tracked, so it has no Lifecycle Messages.`);
  }
  let pair = lifecycle.get(c);
  if (!pair) {
    pair = [message(`added(${c.id})`, { entity }), message(`removed(${c.id})`, { entity })];
    lifecycle.set(c, pair);
  }
  return pair;
};
/** Written when replay adds the tracked Component to an Entity, including by spawn. */
export const added = (c: AnyComponent): LifecycleMessage => lifecycleOf(c)[0];
/** Written when replay removes the tracked Component from an Entity, including by despawn. */
export const removed = (c: AnyComponent): LifecycleMessage => lifecycleOf(c)[1];

/** Every Message type's buffer. */
export interface MessageStore {
  /** Buffers the value; omitted fields are zero. */
  write(m: Message, value: unknown): void;
  /** A reader with its own cursor: each call returns the values written since its previous call that have not expired. */
  reader(m: Message): () => readonly unknown[];
  /** Expires what was written before the previous Step ended. */
  endStep(): void;
}

interface Buffer {
  readonly m: Message;
  readonly scratch: Words;
  values: unknown[];
  /** Sequence number of `values[0]`. */
  first: number;
  /** Sequence number of the first value written after the previous Step ended. */
  mark: number;
}

// shortcut: values are JS objects on the App Thread; Task Pool Systems need POD Messages in Pages.
export function createMessageStore(messages: Iterable<Message>): MessageStore {
  const buffers = new Map<Message, Buffer>();
  for (const m of messages) {
    const bytes = new ArrayBuffer(Math.max(4, m.layout.size));
    const scratch = {
      f32: new Float32Array(bytes),
      u32: new Uint32Array(bytes),
      i32: new Int32Array(bytes),
    };
    buffers.set(m, { m, scratch, values: [], first: 0, mark: 0 });
  }
  const bufferOf = (m: Message): Buffer => {
    const found = buffers.get(m);
    if (!found) throw new Error(`Message "${m.id}" is not registered.`);
    return found;
  };
  return {
    write(m, value) {
      const { scratch, values } = bufferOf(m);
      // A round trip through the schema's words gives the value the storage would hold.
      scratch.u32.fill(0);
      const at = (name: string) => (m.layout.offsets[name] as number) / 4;
      for (const [name, field] of Object.entries(m.fields)) {
        const v = (value as Record<string, unknown>)[name];
        if (v !== undefined) field.write(scratch, at(name), v);
      }
      const stored: Record<string, unknown> = {};
      for (const [name, field] of Object.entries(m.fields))
        stored[name] = field.read(scratch, at(name));
      values.push(stored);
    },
    reader(m) {
      const buffer = bufferOf(m);
      let cursor = 0;
      return () => {
        const { values, first } = buffer;
        const unread = values.slice(Math.max(0, cursor - first));
        cursor = first + values.length;
        return unread;
      };
    },
    endStep() {
      for (const buffer of buffers.values()) {
        buffer.values.splice(0, buffer.mark - buffer.first);
        buffer.first = buffer.mark;
        buffer.mark = buffer.first + buffer.values.length;
      }
    },
  };
}
