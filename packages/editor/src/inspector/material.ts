import type { JsonObject, Optional } from "@icicle-engine/core";
import type { RgbaImage } from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import { type AssetDocument, createAssetDocuments } from "../asset-document.ts";
import type { Toast } from "../commands/registry.ts";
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

/** Milliseconds a Material stays unchanged before its Thumbnail is drawn again. */
const THUMBNAIL_DEBOUNCE = 150;
/** Logical pixels a side of the preview; the Thumbnail is drawn at twice that. */
export const PREVIEW_SIZE = 128;

const isMaterialFile = (path: string) => path.endsWith(".imaterial") && !path.includes("#");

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
  readonly toast: (toast: Toast) => void;
  readonly rebuild: () => void;
  /** Milliseconds of the UI frame clock. */
  readonly now: () => number;
}

/**
 * The `.imaterial` files the Inspector edits, each a document of the edited App's, and the one it
 * shows drawn on a sphere by `render.thumbnail`, again once edits pause.
 */
export function createMaterialFiles(options: MaterialFilesOptions) {
  const { main, rebuild, now } = options;
  let models: readonly ShadingModelInfo[] = [];
  const documents = createAssetDocuments<JsonObject>({
    main,
    kind: "icicle.material",
    extension: ".imaterial",
    async decode(_, json) {
      ({ models } = (await main.once("render.shading_models")) as { models: ShadingModelInfo[] });
      return json as JsonObject;
    },
    encode: (doc) => doc,
    toast: options.toast,
    rebuild,
  });
  let shown: Optional<AssetDocument<JsonObject>>;
  /** What the Thumbnail was last due for. */
  let drawn: Optional<JsonObject>;
  let due: Optional<number>;
  let drawing = false;
  let thumbnail: Optional<Thumbnail>;

  async function draw(document: AssetDocument<JsonObject>) {
    drawing = true;
    try {
      const result = (await main.call("render.thumbnail", {
        ref: document.ref,
        size: PREVIEW_SIZE * 2,
        inline: "preview",
        file: false,
      })) as { pixelHash: string; preview: { base64: string } };
      if (document !== shown) return;
      thumbnail = { pixels: pngPixels(result.preview.base64), key: result.pixelHash };
      rebuild();
    } catch {
      // Its latest data has yet to take effect, or the App has no GPU: try again a little later.
      if (document === shown) due = now() + THUMBNAIL_DEBOUNCE;
    } finally {
      drawing = false;
    }
  }

  return {
    at: (path: string): AssetDocument<JsonObject> => documents.at(path),
    changed: (paths: readonly string[]): void => documents.changed(paths),
    thumbnail: (path: string): Optional<Thumbnail> =>
      path === shown?.path ? thumbnail : undefined,
    models: (): readonly ShadingModelInfo[] => models,

    /** Once a frame: reads the file shown when due, and draws its Thumbnail. */
    frame(path: Optional<string>): void {
      if (path !== shown?.path) {
        shown = path === undefined ? undefined : documents.at(path);
        thumbnail = drawn = due = undefined;
      }
      if (!shown) return;
      shown.frame();
      const { doc } = shown;
      if (!doc) return;
      if (doc !== drawn) {
        due = now() + (drawn ? THUMBNAIL_DEBOUNCE : 0);
        drawn = doc;
      }
      if (due === undefined || now() < due || drawing) return;
      due = undefined;
      void draw(shown);
    },
  };
}

export type MaterialFiles = ReturnType<typeof createMaterialFiles>;
