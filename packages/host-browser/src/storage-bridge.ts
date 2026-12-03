import type { HostStorage, Optional } from "@icicle-engine/core";
import type { WorkerMessageScope } from "./files.ts";
import type { BridgeWorker } from "./page-bridge.ts";
import type { StorageReply, StorageRequest, WorkerToPage } from "./worker-protocol.ts";

const STORAGE_PREFIX = "icicle.save:";

/** Worker-side `HostStorage` forwarding requests to `serveStorage` on the page main thread. */
export function workerStorage(scope: WorkerMessageScope): HostStorage {
  const ask = (request: StorageRequest): Promise<StorageReply> =>
    new Promise((resolve, reject) => {
      const { port1, port2 } = new MessageChannel();
      port1.onmessage = ({ data }: MessageEvent<StorageReply>) => {
        port1.close();
        if (data.error !== undefined) reject(new Error(data.error));
        else resolve(data);
      };
      const message: WorkerToPage = { kind: "storage", request };
      scope.postMessage(message, [port2]);
    });

  return {
    backend: "localStorage",
    async get(key) {
      return (await ask({ op: "get", key })).value;
    },
    async set(key, value) {
      await ask({ op: "set", key, value });
    },
    async remove(key) {
      await ask({ op: "remove", key });
    },
    async keys(prefix = "") {
      return (await ask({ op: "keys", prefix })).keys ?? [];
    },
  };
}

/** Page-side `HostStorage` server backed by `localStorage` (with safe in-memory fallback). */
export function serveStorage(
  worker: BridgeWorker,
  store?: Optional<Pick<Storage, "getItem" | "setItem" | "removeItem" | "key" | "length">>,
): () => void {
  const mem = new Map<string, string>();
  const getBacking = (): Optional<
    Pick<Storage, "getItem" | "setItem" | "removeItem" | "key" | "length">
  > => {
    if (store) return store;
    try {
      return globalThis.localStorage;
    } catch {
      return undefined;
    }
  };

  const handle = (req: StorageRequest): StorageReply => {
    const ls = getBacking();
    try {
      if (ls) {
        switch (req.op) {
          case "get": {
            const v = ls.getItem(`${STORAGE_PREFIX}${req.key}`);
            return v === null ? {} : { value: v };
          }
          case "set":
            ls.setItem(`${STORAGE_PREFIX}${req.key}`, req.value);
            return {};
          case "remove":
            ls.removeItem(`${STORAGE_PREFIX}${req.key}`);
            return {};
          case "keys": {
            const out: string[] = [];
            const fullPrefix = `${STORAGE_PREFIX}${req.prefix}`;
            for (let i = 0; i < ls.length; i++) {
              const k = ls.key(i);
              if (k?.startsWith(fullPrefix)) out.push(k.slice(STORAGE_PREFIX.length));
            }
            out.sort();
            return { keys: out };
          }
        }
      } else {
        switch (req.op) {
          case "get": {
            const v = mem.get(req.key);
            return v === undefined ? {} : { value: v };
          }
          case "set":
            mem.set(req.key, req.value);
            return {};
          case "remove":
            mem.delete(req.key);
            return {};
          case "keys": {
            const out = [...mem.keys()].filter((k) => k.startsWith(req.prefix)).sort();
            return { keys: out };
          }
        }
      }
    } catch (e) {
      return { error: (e as Error).message };
    }
  };

  const onMessage = ({ data, ports }: MessageEvent<WorkerToPage>) => {
    if (data?.kind !== "storage") return;
    ports[0]?.postMessage(handle(data.request));
  };
  worker.addEventListener("message", onMessage);
  return () => worker.removeEventListener("message", onMessage);
}
