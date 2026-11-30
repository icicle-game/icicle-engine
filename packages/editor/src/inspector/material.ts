import { IcicleError, type JsonObject, type Optional } from "@icicle-engine/core";
import type { RgbaImage } from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import type { CommandContext } from "../commands/registry.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import type { UndoGesture, UndoLabel } from "../undo.ts";
import { pngPixels } from "./png.ts";

/** A Shading Model as `render.shading_models` lists it: `<id>@<version>` and its Material JSON Schema. */
export interface ShadingModelInfo {
  readonly id: string;
  readonly schema: JsonObject;
}

/** A Material's Thumbnail, keyed by its pixel hash. */
interface Thumbnail {
  readonly pixels: RgbaImage;
  readonly key: string;
}

/** Whether the shown Material is its file, a drag's data not yet written, or a write that failed. */
export type MaterialState = "saved" | "previewing" | "failed";

/** Milliseconds a Material stays unchanged before its Thumbnail is drawn again. */
const THUMBNAIL_DEBOUNCE = 150;
/** Milliseconds between looks at whether something else changed the file. */
const POLL = 1000;
/** Logical pixels a side of the preview; the Thumbnail is drawn at twice that. */
export const PREVIEW_SIZE = 128;

const isMaterialFile = (path: string) => path.endsWith(".imaterial") && !path.includes("#");

/**
 * JSON text with every object's keys sorted and its nulls left out, as a file written from the
 * JSON reads back as TOML, which has no null.
 */
const canonical = (value: unknown): string =>
  JSON.stringify(value, (_, v: unknown) =>
    v !== null && typeof v === "object" && !Array.isArray(v)
      ? Object.fromEntries(
          Object.entries(v)
            .filter(([, x]) => x !== null)
            .sort(([a], [b]) => (a < b ? -1 : 1)),
        )
      : v,
  );

/** `icicle.material:materials/hero.imaterial` as `materials/hero.imaterial`, for a `.imaterial` file only. */
export function materialFile(ref: unknown): Optional<string> {
  if (typeof ref !== "string" || !ref.startsWith("icicle.material:")) return undefined;
  const path = ref.slice("icicle.material:".length);
  return isMaterialFile(path) ? path : undefined;
}

/**
 * `doc` as a Material of `model`: the params, Render State and switches the new model also has
 * keep their values, the rest go.
 */
export function withShadingModel(doc: JsonObject, model: ShadingModelInfo): JsonObject {
  const properties = (model.schema.properties ?? {}) as Readonly<Record<string, JsonObject>>;
  const kept = (key: string): JsonObject[] => {
    const values = doc[key];
    const allowed = properties[key]?.properties as Optional<Readonly<Record<string, JsonObject>>>;
    if (!allowed || values === null || typeof values !== "object" || Array.isArray(values)) {
      return [];
    }
    const entries = Object.entries(values).filter(([name, value]) => {
      const options = allowed[name]?.enum;
      return allowed[name] !== undefined && (!Array.isArray(options) || options.includes(value));
    });
    return entries.length > 0 ? [{ [key]: Object.fromEntries(entries) }] : [];
  };
  return Object.assign(
    { shadingModel: model.id },
    ...kept("params"),
    ...kept("renderState"),
    ...kept("switches"),
  );
}

export interface MaterialFilesOptions {
  /** The edited App, whose Asset file it is. */
  readonly main: AppSession;
  /** The Editor's services, for the open Undo Group and Toasts. */
  readonly context: () => Optional<CommandContext>;
  readonly rebuild: () => void;
  /** Milliseconds of the UI frame clock. */
  readonly now: () => number;
}

/**
 * The `.imaterial` file the Inspector shows, through the edited App: read with `asset.read`,
 * shown live during a drag with `asset.preview`, written with `asset.write` (which the App applies
 * at once) as an undoable file write, and drawn on a sphere by `render.thumbnail`, again once
 * edits pause.
 */
export function createMaterialFiles(options: MaterialFilesOptions) {
  const { main, context, rebuild, now } = options;
  const { call } = main;
  let models: readonly ShadingModelInfo[] = [];
  let path: Optional<string>;
  let doc: Optional<JsonObject>;
  /** What the file holds, as last read or written; `doc` differs during a drag. */
  let saved: Optional<JsonObject>;
  let error: Optional<string>;
  let state: MaterialState = "saved";
  let stale = true;
  let reading = false;
  /** Counts the edits, so a read that started before one is dropped. */
  let edits = 0;
  /** The newest generation the App gave for the Editor's own preview or write. */
  let own = 0;
  /** The newest generation of the Material seen. */
  let seen = 0;
  let polledAt = Number.NEGATIVE_INFINITY;
  let polling = false;
  let thumbnailDue: Optional<number>;
  let drawing = false;
  let thumbnail: Optional<Thumbnail>;
  /** The latest data of a drag not yet previewed, and the previews under way. */
  let pending: Optional<JsonObject>;
  let pumping: Optional<Promise<void>>;

  const refOf = (p: string) => `icicle.material:${p}`;
  const redraw = (at = now()) => {
    thumbnailDue = at + THUMBNAIL_DEBOUNCE;
  };
  const generation = (r: unknown) => {
    const g = (r as Optional<{ generation?: Optional<number> }>)?.generation;
    if (typeof g === "number") own = Math.max(own, g);
  };

  async function read(p: string) {
    reading = true;
    stale = false;
    const since = edits;
    try {
      models = ((await main.once("render.shading_models")) as { models: ShadingModelInfo[] })
        .models;
      const [read] = await Promise.all([
        call("asset.read", { path: p }),
        call("asset.load", { ref: refOf(p) }).then(generation),
      ]);
      const { json } = read as { json: JsonObject };
      if (p === path && since === edits) {
        if (JSON.stringify(json) !== JSON.stringify(saved)) redraw(Number.NEGATIVE_INFINITY);
        doc = saved = json;
        error = undefined;
      }
    } catch (e) {
      if (p === path) error = e instanceof Error ? e.message : String(e);
    } finally {
      reading = false;
      rebuild();
    }
  }

  /** Whether another client changed the file since the Editor's last look; read it again then. */
  async function poll(p: string) {
    polling = true;
    try {
      const info = (await call("asset.info", { ref: refOf(p) })) as {
        generation: number;
        pending: boolean;
      };
      if (
        p !== path ||
        info.pending ||
        info.generation <= Math.max(seen, own) ||
        pumping !== undefined
      )
        return;
      seen = info.generation;
      stale = true;
    } catch {
      // The Asset is not requested yet or the App went away; the next look tries again.
    } finally {
      polling = false;
    }
  }

  async function draw(p: string) {
    drawing = true;
    try {
      const result = (await call("render.thumbnail", {
        ref: refOf(p),
        size: PREVIEW_SIZE * 2,
        inline: "preview",
        file: false,
      })) as { pixelHash: string; preview: { base64: string } };
      if (p !== path) return;
      thumbnail = { pixels: pngPixels(result.preview.base64), key: result.pixelHash };
      rebuild();
    } catch {
      // Its latest data has yet to take effect, or the App has no GPU: try again a little later.
      if (p === path) thumbnailDue = now() + THUMBNAIL_DEBOUNCE;
    } finally {
      drawing = false;
    }
  }

  /** Writes `to` over `from` in the file, an undo or redo, unless another client changed it since. */
  async function rewrite(p: string, from: JsonObject, to: JsonObject, force: boolean) {
    if (!force) {
      const { json } = (await call("asset.read", { path: p })) as { json: unknown };
      if (canonical(json) !== canonical(from)) {
        throw new IcicleError("icicle.conflict", `"${p}" changed since this edit.`);
      }
    }
    const { reloaded } = (await call("asset.write", { path: p, json: to })) as {
      reloaded: { generation: number }[];
    };
    for (const r of reloaded) generation(r);
    if (p === path) stale = true;
  }

  const failed = (e: unknown, label: (m: Messages) => string) => {
    state = "failed";
    stale = true;
    context()?.toast({
      kind: "error",
      text: (m) => m.commands.failed({ title: label(m) }),
      detail: e instanceof Error ? e.message : String(e),
    });
    rebuild();
  };

  // Another App counts its generations anew, and its Shading Models may draw it otherwise.
  main.onReplaced(() => {
    own = seen = 0;
    stale = true;
    redraw();
  });

  return {
    /** The Material's JSON as last read or edited; nothing before the first read. */
    doc: (p: string): Optional<JsonObject> => (p === path ? doc : undefined),
    /** Why the file could not be read, if it could not. */
    error: (p: string): Optional<string> => (p === path ? error : undefined),
    state: (p: string): MaterialState => (p === path ? state : "saved"),
    thumbnail: (p: string): Optional<Thumbnail> => (p === path ? thumbnail : undefined),
    models: (): readonly ShadingModelInfo[] => models,

    /** Once a frame: reads the file shown, looks for changes, and draws its Thumbnail when due. */
    frame(shown: Optional<string>): void {
      if (shown !== path) {
        path = shown;
        doc = saved = undefined;
        error = undefined;
        thumbnail = undefined;
        thumbnailDue = undefined;
        state = "saved";
        stale = true;
        own = seen = 0;
      }
      if (path === undefined) return;
      const at = now();
      if (stale && !reading && !pumping) void read(path);
      if (!polling && at - polledAt >= POLL) {
        polledAt = at;
        void poll(path);
      }
      if (thumbnailDue !== undefined && at >= thumbnailDue && !drawing && doc) {
        thumbnailDue = undefined;
        void draw(path);
      }
    },

    /** The edited App changed: the next frame reads the file again. */
    stale(): void {
      stale = true;
    },

    /** Shows `next` in the running App without writing the file; a drag's frames send the latest. */
    preview(p: string, next: JsonObject): void {
      edits++;
      doc = next;
      state = "previewing";
      redraw();
      pending = next;
      pumping ??= (async () => {
        while (pending) {
          const json = pending;
          pending = undefined;
          await call("asset.preview", { ref: refOf(p), json }).then(generation, () => {});
        }
      })().finally(() => {
        pumping = undefined;
      });
      rebuild();
    },

    /** Writes `next` to the file inside `group`, after the drag's previews; the App applies it at once. */
    async write(p: string, next: JsonObject, label: UndoLabel, group: UndoGesture): Promise<void> {
      const before = saved;
      edits++;
      doc = next;
      redraw();
      rebuild();
      await pumping;
      try {
        const { reloaded } = (await call("asset.write", { path: p, json: next })) as {
          reloaded: { generation: number }[];
        };
        for (const r of reloaded) generation(r);
        if (before) {
          group.record({
            undo: (force) => rewrite(p, next, before, force),
            redo: (force) => rewrite(p, before, next, force),
          });
        }
        if (p === path) {
          saved = next;
          state = "saved";
        }
      } catch (e) {
        failed(e, label);
      }
      rebuild();
    },

    /** Drops a drag's previews: the App reads the file again, and so does the Inspector. */
    async revert(p: string): Promise<void> {
      pending = undefined;
      await pumping;
      await call("asset.reload", { ref: refOf(p) }).then(generation, () => {});
      edits++;
      state = "saved";
      stale = true;
      rebuild();
    },
  };
}

export type MaterialFiles = ReturnType<typeof createMaterialFiles>;
