import {
  createInspectionClient,
  type InspectionClient,
  type InspectionMethods,
  type Optional,
  type Send,
} from "@icicle-engine/core/protocol-client";
import { createProtocolCache, type ProtocolCache } from "./cache.ts";
import type { SelectionStore } from "./commands/registry.ts";
import { type EntityIndex, entityIndexReader } from "./selection/entities.ts";
import { withEntityRefs } from "./selection/ids.ts";
import { createUndoStack, type UndoStack } from "./undo.ts";

/** The params of Inspection Method `M`, which may be left out when it needs none. */
export type CallParams<M extends keyof InspectionMethods> =
  Record<never, never> extends InspectionMethods[M]["params"]
    ? [params?: InspectionMethods[M]["params"]]
    : [params: InspectionMethods[M]["params"]];

/** Calls an Inspection or Host Method of one App; a Selection id names an Entity in its params. */
export type Call = <M extends keyof InspectionMethods>(
  method: M,
  ...params: CallParams<M>
) => Promise<InspectionMethods[M]["result"]>;

/** Milliseconds between two reads of an App's frame stats and Views. */
export const STATS_MS = 250;

/**
 * All the Editor knows of and keeps for the App under one appId. The App may be replaced, such as
 * by a rebuild or another Project's: a pull of the cache that meets another Instance Id forgets
 * what was read of and sent to the last one, so it is read and sent again, and tells so.
 */
export interface AppSession {
  readonly id: string;
  readonly call: Call;
  readonly cache: ProtocolCache;
  /** Its Entities, as of its last structural change. */
  index(): Promise<EntityIndex>;
  /** Its Entities as they are now, after writes the cache has not heard of too. */
  current(): Promise<EntityIndex>;
  /** The index last read, for what is drawn each frame; nothing before the first read. */
  readonly lastIndex: Optional<EntityIndex>;
  /** The Undo Groups of the writes to its World, which `forget` drops. */
  readonly undo: UndoStack;
  /**
   * The answer of `method`, which holds as long as the App runs: the same promise until the App is
   * replaced or the read fails.
   */
  once<M extends keyof InspectionMethods>(method: M): Promise<InspectionMethods[M]["result"]>;
  /**
   * Makes a call that sets render-side state, unless the App was last sent the same params for
   * `key`; asked every frame, it reaches the App as the params change and once it is replaced.
   */
  sync<M extends keyof InspectionMethods>(
    key: string,
    method: M,
    params: InspectionMethods[M]["params"],
  ): void;
  /** Takes `params` as what the App has for `key` without a call. */
  assume(key: string, params: object): void;
  /** Whether the App has something for `key`. */
  synced(key: string): boolean;
  /** `fn` hears that the appId holds another App, or none, after everything here forgot the last. */
  onReplaced(fn: () => void): void;
  /** Forgets the App at once, for a caller that knows it is gone or replaced. */
  forget(): void;
}

export interface AppSessionOptions {
  readonly id: string;
  /** Opens the endpoint of the appId, on the first call. */
  readonly connect: (appId: string) => Send;
  readonly selection: SelectionStore;
  /** Milliseconds of the UI frame clock. */
  readonly now: () => number;
  /** The Undo the writes outside the World go on; the session's own by default. */
  readonly files?: Optional<UndoStack>;
  /** Hears each pull that changed what the cache holds, as `createProtocolCache` tells it. */
  readonly changed?: Optional<
    (gone: readonly string[], components: Optional<ReadonlySet<string>>) => void
  >;
  /** Hears each read of the Entity index, with the one before of the same App. */
  readonly indexed?: Optional<(from: Optional<EntityIndex>, to: EntityIndex) => void>;
}

export function createAppSession(options: AppSessionOptions): AppSession {
  const { id, now, changed, indexed = () => {} } = options;
  let client: Optional<InspectionClient>;
  const listeners: (() => void)[] = [];
  const facts = new Map<string, Promise<unknown>>();
  const sent = new Map<string, string>();
  /**
   * The status bar and the Viewport both poll `render.view_info`: one read serves every call with
   * its params for a quarter second, under way or answered. A failed read is not kept.
   */
  const views = new Map<string, { readonly at: number; readonly answer: Promise<never> }>();

  const send = (method: string, params: unknown): Promise<never> => {
    client ??= createInspectionClient(options.connect(id));
    return client.call(method, withEntityRefs(params)) as Promise<never>;
  };
  const call = (method: string, params?: unknown): Promise<never> => {
    // The Settings page reads back the upscaling it set at once.
    if (method === "render.set_upscaling") views.clear();
    if (method !== "render.view_info") return send(method, params);
    const key = JSON.stringify(params ?? {});
    const last = views.get(key);
    if (last && now() - last.at < STATS_MS) return last.answer;
    const entry = { at: now(), answer: send(method, params) };
    entry.answer.catch(() => views.get(key) === entry && views.delete(key));
    views.set(key, entry);
    return entry.answer;
  };

  const reader = () => {
    // A read of the last App that ends once it is replaced tells nothing of this one.
    const mine: ReturnType<typeof entityIndexReader> = entityIndexReader(
      call,
      cache,
      (from, to) => void (mine === entities && indexed(from, to)),
    );
    return mine;
  };
  const replaced = () => {
    entities = reader();
    facts.clear();
    sent.clear();
    views.clear();
    for (const fn of listeners) fn();
  };
  const cache = createProtocolCache({ call }, changed, replaced);
  let entities = reader();
  const undo = createUndoStack({
    apply: (ops) => call("world.apply", { ops }),
    selection: options.selection,
    files: options.files,
  });

  return {
    id,
    call,
    cache,
    undo,
    index: () => entities.index(),
    async current() {
      // A pull under way may have been asked before the last write, so the one after it is waited for.
      await cache.pull();
      await cache.pull();
      return entities.index();
    },
    get lastIndex() {
      return entities.last;
    },
    once(method) {
      const known = facts.get(method);
      if (known !== undefined) return known as never;
      const read = call(method);
      facts.set(method, read);
      read.catch(() => facts.get(method) === read && facts.delete(method));
      return read;
    },
    sync(key, method, params) {
      const text = JSON.stringify(params);
      if (sent.get(key) === text) return;
      sent.set(key, text);
      void call(method, params).catch(() => {});
    },
    assume: (key, params) => void sent.set(key, JSON.stringify(params)),
    synced: (key) => sent.has(key),
    onReplaced: (fn) => void listeners.push(fn),
    forget() {
      undo.clear();
      cache.forget();
      replaced();
    },
  };
}
