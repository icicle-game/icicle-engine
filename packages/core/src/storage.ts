import type { Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import { defineMethod, type MethodOf } from "./inspection.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import { IcicleError } from "./protocol-client.ts";
import { defineObjectResource, type ObjectResource } from "./resource.ts";
import { schema } from "./schema.ts";

/**
 * Host-provided key-value persistence for game save data and player settings
 * (`localStorage` on Web, atomic JSON files in the OS user-data directory on Desktop/Node,
 * or in-memory on headless tests).
 */
export interface HostStorage {
  readonly backend: string;
  get(key: string): Promise<Optional<string>>;
  set(key: string, value: string): Promise<void>;
  remove(key: string): Promise<void>;
  keys(prefix?: string): Promise<readonly string[]>;
}

/** Creates an isolated deterministic in-memory `HostStorage`. */
export function createMemoryStorage(): HostStorage {
  const map = new Map<string, string>();
  return {
    backend: "memory",
    async get(key) {
      return map.get(key);
    },
    async set(key, value) {
      map.set(key, value);
    },
    async remove(key) {
      map.delete(key);
    },
    async keys(prefix = "") {
      const out: string[] = [];
      for (const k of map.keys()) {
        if (k.startsWith(prefix)) out.push(k);
      }
      out.sort();
      return out;
    },
  };
}

/** Versioned envelope stored in each save slot. */
export interface SaveSlot<T> {
  readonly version: number;
  readonly savedAt: number;
  readonly data: T;
}

export interface SaveStoreOptions<T> {
  /** Namespace prefix isolating this game's slots (e.g. `"my-game"`). */
  readonly namespace: string;
  /** Current schema version (integer >= 1). */
  readonly version: number;
  /** Optional migration hook invoked when loading a slot whose version < `version`. */
  readonly migrate?: Optional<(fromVersion: number, raw: unknown) => T>;
  /** Optional clock returning a timestamp (e.g. elapsed seconds or epoch ms); defaults to 0 for determinism. */
  readonly now?: Optional<() => number>;
}

export interface SaveStore<T> {
  save(slot: string, data: T): Promise<SaveSlot<T>>;
  load(slot: string): Promise<Optional<SaveSlot<T>>>;
  remove(slot: string): Promise<void>;
  listSlots(): Promise<readonly string[]>;
}

/**
 * Wraps a `HostStorage` into versioned, namespaced JSON save slots with automatic schema migration.
 */
export function createSaveStore<T>(
  storage: HostStorage,
  options: SaveStoreOptions<T>,
): SaveStore<T> {
  const prefix = `${options.namespace}:`;
  const now = options.now ?? (() => 0);

  return {
    async save(slot, data) {
      const envelope: SaveSlot<T> = {
        version: options.version,
        savedAt: now(),
        data,
      };
      await storage.set(`${prefix}${slot}`, JSON.stringify(envelope));
      return envelope;
    },
    async load(slot) {
      const raw = await storage.get(`${prefix}${slot}`);
      if (raw === undefined) return undefined;
      const parsed = JSON.parse(raw) as Partial<SaveSlot<unknown>>;
      if (typeof parsed.version !== "number" || !("data" in parsed)) {
        throw new Error(`Save slot "${slot}" is malformed.`);
      }
      let data = parsed.data as T;
      let version = parsed.version;
      if (version < options.version) {
        if (!options.migrate) {
          throw new Error(
            `Save slot "${slot}" is version ${version}, expected ${options.version}, and no migrate() was provided.`,
          );
        }
        data = options.migrate(version, parsed.data);
        version = options.version;
      }
      return {
        version,
        savedAt: typeof parsed.savedAt === "number" ? parsed.savedAt : 0,
        data,
      };
    },
    async remove(slot) {
      await storage.remove(`${prefix}${slot}`);
    },
    async listSlots() {
      const keys = await storage.keys(prefix);
      return keys.map((k) => k.slice(prefix.length));
    },
  };
}

export const StorageResource: ObjectResource<HostStorage> = defineObjectResource<HostStorage>(
  "icicle.Storage",
  { state: false },
);

declare module "./protocol-client.ts" {
  interface InspectionMethods {
    "storage.list": {
      readonly params: { readonly prefix?: Optional<string> };
      readonly result: { readonly backend: string; readonly keys: string[] };
    };
    "storage.get": {
      readonly params: { readonly key: string };
      readonly result: { readonly key: string; readonly value?: Optional<string> };
    };
    "storage.set": {
      readonly params: { readonly key: string; readonly value: string };
      readonly result: { readonly ok: boolean };
    };
    "storage.remove": {
      readonly params: { readonly key: string };
      readonly result: { readonly ok: boolean };
    };
    "storage.clear": {
      readonly params: { readonly prefix?: Optional<string> };
      readonly result: { readonly removed: number };
    };
  }
}

function storageOf(app: App): HostStorage {
  const store = app.world.resource(StorageResource);
  if (!store) throw new IcicleError("icicle.bad_state", "StoragePlugin has not started.");
  return store;
}

export const storageListMethod: MethodOf<"storage.list"> = defineMethod({
  id: "storage.list",
  summary: "Lists persisted save/settings keys in HostStorage.",
  effect: "read",
  params: schema.object({ prefix: schema.optional(schema.string()) }),
  result: schema.object({ backend: schema.string(), keys: schema.array(schema.string()) }),
  async handle(params, app) {
    const store = storageOf(app);
    const keys = [...(await store.keys(params.prefix))];
    return { backend: store.backend, keys };
  },
});

export const storageGetMethod: MethodOf<"storage.get"> = defineMethod({
  id: "storage.get",
  summary: "Reads one persisted value from HostStorage.",
  effect: "read",
  params: schema.object({ key: schema.string() }),
  result: schema.object({ key: schema.string(), value: schema.optional(schema.string()) }),
  async handle(params, app) {
    const store = storageOf(app);
    const value = await store.get(params.key);
    return value === undefined ? { key: params.key } : { key: params.key, value };
  },
});

export const storageSetMethod: MethodOf<"storage.set"> = defineMethod({
  id: "storage.set",
  summary: "Writes one persisted value into HostStorage.",
  effect: "write",
  params: schema.object({ key: schema.string(), value: schema.string() }),
  result: schema.object({ ok: schema.boolean() }),
  async handle(params, app) {
    const store = storageOf(app);
    await store.set(params.key, params.value);
    return { ok: true };
  },
});

export const storageRemoveMethod: MethodOf<"storage.remove"> = defineMethod({
  id: "storage.remove",
  summary: "Removes one persisted key from HostStorage.",
  effect: "write",
  params: schema.object({ key: schema.string() }),
  result: schema.object({ ok: schema.boolean() }),
  async handle(params, app) {
    const store = storageOf(app);
    await store.remove(params.key);
    return { ok: true };
  },
});

export const storageClearMethod: MethodOf<"storage.clear"> = defineMethod({
  id: "storage.clear",
  summary: "Removes all persisted keys (or keys matching prefix) from HostStorage.",
  effect: "write",
  params: schema.object({ prefix: schema.optional(schema.string()) }),
  result: schema.object({ removed: schema.integer() }),
  async handle(params, app) {
    const store = storageOf(app);
    const keys = await store.keys(params.prefix);
    for (const key of keys) await store.remove(key);
    return { removed: keys.length };
  },
});

/** Registers `StorageResource` (from `host.storage` or in-memory fallback) and `storage.*` methods. */
export const StoragePlugin: Plugin = definePlugin({
  name: "icicle.storage",
  register: [
    StorageResource,
    storageListMethod,
    storageGetMethod,
    storageSetMethod,
    storageRemoveMethod,
    storageClearMethod,
  ],
  start({ world, host }) {
    world.insertResource(StorageResource, host.storage ?? createMemoryStorage());
  },
});
