import {
  endsIn,
  IcicleError,
  type InspectionMethods,
  type JsonObject,
  type Optional,
} from "@icicle-engine/core";
import type { AppSession } from "./app-session.ts";
import type { Toast } from "./commands/registry.ts";
import { fileOf } from "./paths.ts";
import type { UndoRecorder } from "./undo.ts";

/** What `asset.info` tells of an Asset. */
type AssetInfo = InspectionMethods["asset.info"]["result"];

/** JSON text with every object's keys sorted, so two documents compare whatever their key order. */
const canonical = (value: unknown): string =>
  JSON.stringify(value, (_, v: unknown) =>
    v !== null && typeof v === "object" && !Array.isArray(v)
      ? Object.fromEntries(Object.entries(v).sort(([a], [b]) => (a < b ? -1 : 1)))
      : v,
  );

/** One Asset of the edited App as a Panel edits it; `T` is what the Panel takes its data as. */
export interface AssetDocument<T> {
  readonly path: string;
  readonly ref: string;
  /** Whether the Asset is a file of its own that can be written, not one a source file imports to. */
  readonly editable: boolean;
  /** What shows: the file's data, or a drag's over it; nothing before the first read. */
  readonly doc: Optional<T>;
  /** What the file holds once the writes under way land, which an edit starts from. */
  readonly file: Optional<T>;
  /** Whether what shows is the file's data, data the file does not hold yet, or what a failed write left. */
  readonly state: "saved" | "previewing" | "failed";
  /** Why the file could not be read, if it could not. */
  readonly error: Optional<string>;
  /** Once a frame while the document shows: reads the file again when it is due and no edit is under way. */
  frame(): void;
  /** Shows `next` in the App without writing the file; while a send is under way only the latest waits. */
  preview(next: T): void;
  /**
   * Writes `next` to the file as one undoable write, after what is under way, unless another client
   * changed the file since it was read. A write that fails shows the file again, here and in the App,
   * and tells of it with a Toast.
   */
  commit(next: T, group: UndoRecorder, options?: CommitOptions): Promise<void>;
  /** Drops the previews: the App reads the file again. */
  revert(): Promise<void>;
}

export interface CommitOptions {
  /** Whether a write that fails rejects rather than show a Toast, as for a command, which tells of it. */
  readonly rejects?: Optional<boolean>;
  /** Follow each undo and redo of the write that lands. */
  readonly undone?: Optional<() => void>;
  readonly redone?: Optional<() => void>;
}

export interface AssetDocuments<T> {
  /** The document of the Asset at `path`, the same one each time. */
  at(path: string): AssetDocument<T>;
  /** The files at `paths` changed, as `asset.file_changes` tells, so they are read again. */
  changed(paths: readonly string[]): void;
}

export interface AssetDocumentsOptions<T> {
  /** The edited App, whose files they are. */
  readonly main: AppSession;
  /** The Asset Kind, such as `icicle.material`. */
  readonly kind: string;
  /** The ending of the files it authors, such as `.material.toml`. */
  readonly extension: string;
  /**
   * What the Panel takes an Asset as: `info` tells of data that took effect, `json` is what its file
   * holds, nothing for an Asset that is not `editable`. Throws when the Asset cannot be shown.
   */
  readonly decode: (info: AssetInfo, json: Optional<JsonObject>) => T | Promise<T>;
  /** The name of the Asset at a path. */
  readonly nameOf: (path: string) => string;
  /** What its file holds as JSON. */
  readonly encode: (doc: T) => JsonObject;
  readonly toast: (toast: Toast) => void;
  readonly rebuild: () => void;
  /** Hears that the App was given other data of an Asset, which its next Steps bring into effect. */
  readonly given?: Optional<(ref: string) => void>;
}

interface Entry<T> extends AssetDocument<T> {
  /** The file may hold something else. */
  stale(): void;
  /** Nothing is known of the App's data. */
  forget(): void;
}

/**
 * The Authored Assets of one Asset Kind that a Panel edits through the edited App: read, shown live
 * while dragged, and written as undoable writes, one after another. A write, undo or redo over what
 * another client changed fails with `icicle.conflict`.
 */
export function createAssetDocuments<T>(options: AssetDocumentsOptions<T>): AssetDocuments<T> {
  const { main, kind, extension, decode, encode, toast, rebuild } = options;
  const { call } = main;
  const entries = new Map<string, Entry<T>>();

  function entry(path: string): Entry<T> {
    const ref = `${kind}:${path}`;
    const editable = endsIn(path, extension) && !path.includes("#");
    /** `ref` as the App writes it. */
    let known = ref;
    /** What the file holds, as last read or written, and as the JSON that was then. */
    let landed: Optional<T>;
    let held: Optional<JsonObject>;
    let file: Optional<T>;
    /** A drag's data, and the send of it that waits for its turn. */
    let shown: Optional<T>;
    let waiting: Optional<{ doc: T }>;
    let error: Optional<string>;
    let failed = false;
    let stale = true;
    let reading = false;
    /** The App was asked for the Asset and has yet to bring it into effect. */
    let loading = false;
    /** The generation of the App's data that is `landed`. */
    let generation = -1;
    /** Counts the edits, so a read that started before one is dropped. */
    let edits = 0;
    /** How many sends are under way or waiting, which go one after another. */
    let sends = 0;
    let queue: Promise<unknown> = Promise.resolve();

    const read = async () => (await call("asset.read", { path })).json as JsonObject;
    const send = <R>(run: () => Promise<R>): Promise<R> => {
      edits++;
      sends++;
      rebuild();
      const done = queue.then(run).finally(() => {
        // Whatever failed on the way, what is left is what the file holds.
        if (--sends === 0) file = landed;
        rebuild();
      });
      queue = done.catch(() => {});
      return done;
    };
    const given = () => options.given?.(known);
    const reload = () => call("asset.reload", { ref }).then(given, () => {});

    /** Writes `json` over `expected` in the file, which is `doc` then; answers what the file holds. */
    async function put(expected: Optional<JsonObject>, json: JsonObject, doc: T) {
      if (expected !== undefined && canonical(await read()) !== canonical(expected))
        throw new IcicleError("icicle.conflict", `"${path}" changed since this edit.`);
      const { reloaded } = await call("asset.write", { path, json });
      landed = doc;
      generation = reloaded.find((r) => r.ref === known)?.generation ?? -1;
      given();
      held = await read();
      return held;
    }

    async function refresh() {
      reading = true;
      stale = false;
      const since = edits;
      try {
        if (!loading) await call("asset.load", { ref });
        const info = await call("asset.info", { ref });
        loading = info.pending;
        known = info.ref;
        if (loading) {
          stale = true;
          return;
        }
        if (info.generation === generation && file !== undefined) return;
        const json = editable ? await read() : undefined;
        const doc = await decode(info, json);
        if (since === edits) {
          ({ generation } = info);
          held = json;
          landed = file = doc;
          error = undefined;
        } else stale = true;
      } catch (e) {
        loading = false;
        if (since === edits) {
          error = e instanceof Error ? e.message : String(e);
          landed = file = undefined;
        } else stale = true;
      } finally {
        reading = false;
      }
      rebuild();
    }

    return {
      path,
      ref,
      editable,
      get doc() {
        return shown ?? file;
      },
      get file() {
        return file;
      },
      get state() {
        return shown !== undefined || sends > 0 ? "previewing" : failed ? "failed" : "saved";
      },
      get error() {
        return error;
      },
      stale: () => {
        stale = true;
      },
      forget() {
        generation = -1;
        loading = false;
        stale = true;
      },
      frame() {
        if (stale && !reading && shown === undefined && sends === 0) void refresh();
      },
      preview(doc) {
        failed = false;
        shown = doc;
        if (waiting) {
          waiting.doc = doc;
          rebuild();
          return;
        }
        const mine = { doc };
        waiting = mine;
        void send(async () => {
          // A write or revert since drops it.
          if (waiting !== mine) return;
          waiting = undefined;
          // Data halfway through a drag may be none the App takes.
          await call("asset.preview", { ref, json: encode(mine.doc) }).then(given, () => {});
        });
      },
      async commit(doc, group, { rejects, undone, redone } = {}) {
        if (file === undefined || !editable) return;
        shown = waiting = undefined;
        file = doc;
        try {
          await send(async () => {
            const before = { doc: landed as T, json: held as JsonObject };
            try {
              let now = await put(before.json, encode(doc), doc);
              failed = false;
              const back = (to: T, json: JsonObject, force: boolean, then?: () => void) =>
                send(async () => {
                  now = await put(force ? undefined : now, json, to);
                  then?.();
                });
              group.record({
                undo: (force) => back(before.doc, before.json, force, undone),
                redo: (force) => back(doc, encode(doc), force, redone),
              });
            } catch (e) {
              failed = true;
              stale = true;
              await reload();
              throw e;
            }
          });
        } catch (e) {
          if (rejects) throw e;
          toast({
            kind: "error",
            text: (m) => m.assets.notSaved({ name: options.nameOf(path) }),
            detail: e instanceof Error ? e.message : String(e),
          });
        }
      },
      async revert() {
        failed = false;
        shown = waiting = undefined;
        await send(reload);
      },
    };
  }

  // Another App counts its generations anew, and may take the Assets otherwise.
  main.onReplaced(() => {
    for (const e of entries.values()) e.forget();
  });

  return {
    at(path) {
      const found = entries.get(path) ?? entry(path);
      entries.set(path, found);
      return found;
    },
    changed(paths) {
      const files = new Set(paths);
      for (const e of entries.values()) {
        if (files.has(fileOf(e.path))) e.stale();
      }
    },
  };
}
