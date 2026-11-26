import { IcicleError, type JsonObject, type JsonValue } from "@icicle-engine/core/protocol-client";
import type { Session } from "./app-sessions.ts";
import { keptWith, state } from "./state.ts";

/** Where a Material's JSON is bad, as asset.preview lists it: `path` like `params.baseColorFactor[2]`. */
export interface MaterialIssue {
  readonly path: string;
  readonly message: string;
}

export interface MaterialEditor {
  /** The file as asset.read gave it, with the edits since. */
  readonly doc: () => JsonObject | undefined;
  /** Why the file cannot be read, or why its Asset failed to load. */
  readonly error: () => string | undefined;
  /** The params asset.preview refused in the latest edit. */
  readonly issues: () => readonly MaterialIssue[];
  /** A data URL of the preview image. */
  readonly preview: () => string | undefined;
  /** Shows `next` at once, in the viewport and the preview, without writing the file. */
  edit(next: JsonObject): void;
  /** Writes the latest edit to the file, as one step of the file's history. */
  commit(): Promise<void>;
  undo(): Promise<void>;
  redo(): Promise<void>;
  readonly undoable: () => boolean;
  readonly redoable: () => boolean;
  /** Writes what is left uncommitted, releases the Asset if only the editor requested it, and makes no more calls. */
  close(): Promise<void>;
}

/** The documents each file was before (`done`) and after (`undone`) its undoable steps. */
interface History {
  readonly done: JsonObject[];
  readonly undone: JsonObject[];
}

// Kept with the Edit App's asset browser, so each file's history outlasts the editor, which is
// made again whenever the file is selected again.
const histories = keptWith<object, Map<string, History>>(() => new Map());

/** JSON text with keys sorted and null members left out, as a TOML file reads back. */
const canonical = (value: JsonValue): string =>
  JSON.stringify(value, (_, v) =>
    typeof v === "object" && v !== null && !Array.isArray(v)
      ? Object.fromEntries(
          Object.keys(v)
            .sort()
            .filter((k) => v[k] !== null)
            .map((k) => [k, v[k]]),
        )
      : v,
  );
const same = (a: JsonValue, b: JsonValue) => canonical(a) === canonical(b);

/**
 * Edits the Material file `path` in the Edit App: edits show at once through asset.preview,
 * which goes to the other Apps that requested the Material too, and commits write the file.
 * `size` is the preview image's size in pixels.
 */
export function materialEditor(
  path: string,
  sessions: { readonly edit: Session; readonly others: () => readonly Session[] },
  size: () => number = () => 160,
): MaterialEditor {
  const { edit: session } = sessions;
  const { client, report } = session;
  const ref = `icicle.material:${path}`;
  const doc = state<JsonObject | undefined>(undefined);
  const readError = state<string | undefined>(undefined);
  const loadError = state<string | undefined>(undefined);
  const issues = state<readonly MaterialIssue[]>([]);
  const preview = state<string | undefined>(undefined);
  const all = histories(session.assets);
  const history = all.get(path) ?? { done: [], undone: [] };
  all.set(path, history);
  /** Counts the history's changes, so what reads undoable and redoable follows them. */
  const depth = state(0);
  const changedHistory = () => depth.set(depth.get() + 1);

  let closed = false;
  /** The file's content as the editor last read or wrote it. */
  let saved: JsonObject | undefined;
  /** The latest edit, and the one last sent to preview. */
  let latest: JsonObject | undefined;
  let sent: JsonObject | undefined;
  /** Whether the editor requested the Asset, which it then releases when closed. */
  let requested = false;

  /** The latest generation of the Asset that took effect, and who waits for one. */
  let applied = 0;
  const waiting = new Set<() => void>();
  const applies = (generation: number) =>
    new Promise<void>((resolve) => {
      const check = () => {
        if (!closed && applied < generation) return;
        waiting.delete(check);
        resolve();
      };
      waiting.add(check);
      check();
    });
  /** Whether a drawing found the Asset not ready, and waits for its next change. */
  let redrawLater = false;

  async function draw(): Promise<void> {
    if (closed) return;
    try {
      const { preview: image } = (await client.call("render.thumbnail", {
        ref,
        size: size(),
        inline: "preview",
        file: false,
      })) as { preview: { base64: string } };
      if (!closed) preview.set(`data:image/png;base64,${image.base64}`);
    } catch (error) {
      if (
        !(error instanceof IcicleError) ||
        (error.kind !== "icicle.bad_state" && error.kind !== "icicle.thumbnail_pending")
      ) {
        throw error;
      }
      redrawLater = true;
    }
  }

  /** Which Apps besides the Edit App requested the Material, asked once each. */
  const others = new WeakMap<Session, Promise<boolean>>();
  const requestedBy = (s: Session) => {
    let asked = others.get(s);
    if (!asked) {
      asked = s.client.call("asset.info", { ref }).then(
        (i) => i.state !== "released",
        () => false,
      );
      others.set(s, asked);
    }
    return asked;
  };

  /** Previews the latest edit until it is shown, one asset.preview at a time. */
  let pumping = false;
  async function pump(): Promise<void> {
    if (pumping) return;
    pumping = true;
    try {
      while (!closed && latest !== sent) {
        const json = latest as JsonObject;
        sent = json;
        let generation: number;
        try {
          ({ generation } = await client.call("asset.preview", { ref, json }));
        } catch (error) {
          if (!(error instanceof IcicleError) || error.kind !== "icicle.invalid_params")
            throw error;
          const listed = (error.details as { issues?: MaterialIssue[] } | undefined)?.issues;
          issues.set(listed ?? [{ path: "", message: error.message }]);
          continue;
        }
        issues.set([]);
        for (const s of sessions.others()) {
          if (await requestedBy(s)) s.client.call("asset.preview", { ref, json }).catch(report);
        }
        await applies(generation);
        if (latest === sent) await draw();
      }
    } catch (error) {
      report(error as Error);
    } finally {
      pumping = false;
    }
  }

  async function write(json: JsonObject): Promise<void> {
    const { reloaded } = await client.call("asset.write", { path, json });
    const own = reloaded.find((r) => r.ref === ref);
    if (own) await applies(own.generation);
    await draw();
  }

  async function read(): Promise<JsonObject | undefined> {
    try {
      const { json } = await client.call("asset.read", { path });
      readError.set(undefined);
      return json as JsonObject;
    } catch (error) {
      if (!(error instanceof IcicleError)) throw error;
      readError.set(error.message);
      return undefined;
    }
  }

  const unsubscribe = Promise.all([
    session.subscribe("asset.changes", ({ events }) => {
      for (const e of events) {
        if (e.ref !== ref || e.event === "renamed") continue;
        applied = Math.max(applied, e.generation);
        if (e.event === "failed") loadError.set(e.error);
        else if (e.event === "loaded" || e.event === "reloaded") loadError.set(undefined);
      }
      for (const check of [...waiting]) check();
      if (redrawLater && events.some((e) => e.ref === ref)) {
        redrawLater = false;
        draw().catch(report);
      }
    }),
    session.subscribe("asset.file_changes", ({ paths }) => {
      if (paths.includes(path)) changed().catch(report);
    }),
  ]);

  /** Reads the file again; content other than what the editor wrote replaces the doc and its history. */
  async function changed(): Promise<void> {
    const json = await read();
    if (closed || json === undefined || (saved !== undefined && same(json, saved))) return;
    saved = json;
    latest = sent = undefined;
    doc.set(json);
    history.done.length = 0;
    history.undone.length = 0;
    changedHistory();
  }

  const opened = (async () => {
    await unsubscribe;
    const json = await read();
    if (json === undefined || closed) return;
    saved = json;
    doc.set(json);
    const before = await client.call("asset.info", { ref }).catch(() => undefined);
    requested = before === undefined || before.state === "released";
    const { generation } = await client.call("asset.load", { ref });
    const now = await client.call("asset.info", { ref });
    if (now.state === "failed") loadError.set(now.error);
    if (now.pending) await applies(generation);
    else applied = Math.max(applied, now.generation);
    await draw();
  })().catch(report);

  /** Moves the file to `to` from the top of `from`, pushing what it was onto `onto`. */
  async function step(from: JsonObject[], onto: JsonObject[]): Promise<void> {
    await opened;
    await commit();
    const to = from.pop();
    if (to === undefined || saved === undefined) return;
    onto.push(saved);
    changedHistory();
    saved = to;
    doc.set(to);
    await write(to);
  }

  async function commit(): Promise<void> {
    const json = latest;
    if (json === undefined || saved === undefined || closed) return;
    // Stops previewing: the write takes over.
    latest = sent = undefined;
    if (same(json, saved)) return;
    history.done.push(saved);
    history.undone.length = 0;
    changedHistory();
    saved = json;
    await write(json);
  }

  return {
    doc: doc.get,
    error: () => readError.get() ?? loadError.get(),
    issues: issues.get,
    preview: preview.get,
    edit(next) {
      doc.set(next);
      latest = next;
      void pump();
    },
    commit,
    undo: () => step(history.done, history.undone),
    redo: () => step(history.undone, history.done),
    undoable: () => depth.get() >= 0 && history.done.length > 0,
    redoable: () => depth.get() >= 0 && history.undone.length > 0,
    async close() {
      await opened;
      await commit();
      closed = true;
      for (const check of [...waiting]) check();
      for (const stop of await unsubscribe) stop();
      if (!requested) return;
      const { referrers } = await client.call("asset.referrers", { ref });
      if (referrers.length === 0) await client.call("asset.release", { ref, cascade: true });
    },
  };
}

/**
 * The Material `doc` of the Shading Model whose Material JSON Schema is `from`, made one of the
 * model of `to`: params the two models store alike, Render State values `to` allows and
 * switches of the same name are kept; the rest is left out.
 */
export function switchShadingModel(doc: JsonObject, from: JsonObject, to: JsonObject): JsonObject {
  const props = (s: JsonObject, key: string) =>
    ((s.properties as JsonObject)[key] as JsonObject | undefined)?.properties as
      | Record<string, JsonObject>
      | undefined;
  const alike = (a: JsonObject, b: JsonObject) =>
    ["type", "minItems", "maxItems", "pattern"].every((k) => same(a[k] ?? null, b[k] ?? null));
  const keep = (
    key: string,
    allowed: (name: string, value: JsonValue, schema: JsonObject) => boolean,
  ): JsonObject => {
    const schemas = props(to, key) ?? {};
    return Object.fromEntries(
      Object.entries((doc[key] ?? {}) as JsonObject).filter(([name, value]) => {
        const schema = schemas[name];
        return schema !== undefined && allowed(name, value, schema);
      }),
    );
  };
  const params = keep("params", (name, _, schema) => {
    const old = props(from, "params")?.[name];
    return old !== undefined && alike(old, schema);
  });
  const renderState = keep(
    "renderState",
    (_, value, schema) => !Array.isArray(schema.enum) || schema.enum.includes(value),
  );
  const switches = keep("switches", () => true);
  const shadingModel = ((to.properties as JsonObject).shadingModel as JsonObject).const;
  return {
    shadingModel: shadingModel as string,
    ...(Object.keys(params).length > 0 && { params }),
    ...(Object.keys(renderState).length > 0 && { renderState }),
    ...(Object.keys(switches).length > 0 && { switches }),
  };
}
