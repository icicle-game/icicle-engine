import {
  type App,
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  closest,
  defineKind,
  IcicleError,
  type InspectionMethod,
  inspectionMethod,
  type Kind,
  type Optional,
  parseAssetRef,
  type Schema,
  schema,
} from "@icicle-engine/core";
import type { BakedTexture } from "../textures/baked-texture.ts";
import { fnv1a, pngBase64, previewSize, type Rgba, resize } from "./preview.ts";

/**
 * Draws the Thumbnails of one Asset Kind, its id. Plugins add one for an Asset Kind of their own,
 * or replace or disable the engine's.
 */
export interface Thumbnailer {
  readonly id: string;
  /**
   * The ready Asset `asset` as an image at most `size` pixels a side, drawn without changing the
   * World.
   */
  draw(app: App, asset: AssetHandle, size: number): Promise<Rgba>;
}

/** Thumbnailers by the Asset Kind they draw. */
export const ThumbnailerKind: Kind<Thumbnailer> = defineKind<Thumbnailer>("icicle.thumbnailer", {
  verbs: ["add", "replace", "disable"],
});

const storeOf = (app: App): AssetStore => app.world.resource(AssetsResource) as AssetStore;

/** A Texture scaled down, its aspect that of the source image, to fit `size`. */
export const textureThumbnailer: Thumbnailer = {
  id: "icicle.texture",
  async draw(app, asset, size) {
    const store = storeOf(app);
    const data = store.get(asset);
    // Residency swaps the pixels for where they live on the GPU, so they are read again then.
    const baked = (
      typeof data === "object" && data !== null && "levels" in data
        ? data
        : await store.reread(asset)
    ) as BakedTexture;
    const [w, h] = baked.sourceSize;
    const scale = Math.min(1, size / Math.max(w, h));
    const level = { width: baked.width, height: baked.height, data: baked.levels[0] as Uint8Array };
    return resize(level, Math.max(1, Math.round(w * scale)), Math.max(1, Math.round(h * scale)));
  },
};

/** What `render.thumbnail` drew. */
export interface Thumbnail {
  readonly ref: string;
  /** The Asset's generation the image shows, as `asset.info` counts. */
  readonly generation: number;
  /** The PNG file written; absent with `file: false`. */
  readonly path?: Optional<string>;
  readonly width: number;
  readonly height: number;
  readonly pixelHash: string;
  /**
   * Drawn by an earlier call for the same size and generations of the Asset and the Assets it
   * depends on; absent when drawn now.
   */
  readonly cached?: Optional<true>;
  /** With `inline: "preview"`: the image as a base64 PNG. */
  readonly preview?: Optional<{
    readonly width: number;
    readonly height: number;
    readonly base64: string;
  }>;
}

type ThumbnailParams = {
  ref: string;
  size?: Optional<number>;
  path?: Optional<string>;
  inline?: Optional<"preview">;
  file?: Optional<false>;
};

const side: Schema<number> = schema.raw(
  { type: "integer", minimum: 1, maximum: previewSize },
  (v, path) =>
    Number.isInteger(v) && (v as number) >= 1 && (v as number) <= previewSize
      ? undefined
      : { path, message: `must be an integer in [1, ${previewSize}]` },
);

/** Each App's drawn Thumbnails by reference and size, with the generations they show. */
const drawn = new WeakMap<AssetStore, Map<string, { generations: string; image: Rgba }>>();

/**
 * The generations of the Asset and of the Assets it depends on, however deep; undefined while one
 * of those has a request yet to take effect, as the image would show the data it replaces.
 */
function generationsOf(store: AssetStore, asset: AssetHandle): Optional<string> {
  const seen = new Set<AssetHandle>();
  const visit = (handle: AssetHandle): void => {
    if (seen.has(handle)) return;
    seen.add(handle);
    for (const dependency of store.dependsOn(handle)) visit(dependency);
  };
  visit(asset);
  const infos = [...seen].map((handle) => store.info(handle));
  if (infos.some((info) => info.pending)) return undefined;
  return infos.map((info) => `${info.ref}@${info.generation}`).join(" ");
}

/** The Handle of a ready Asset whose latest request took effect. */
function readyAsset(store: AssetStore, ref: string): AssetHandle {
  const handle = store.lookup(ref);
  const step = "Step the App until asset.info says it is ready.";
  if (handle === undefined) {
    throw new IcicleError("icicle.bad_state", `Asset "${ref}" has not been requested.`, {
      hint: `Call asset.load {"ref": "${ref}"}, then ${step.toLowerCase()}`,
    });
  }
  const { state, pending, error } = store.info(handle);
  if (state === "ready" && !pending) return handle;
  const why =
    state === "failed"
      ? `failed to load: ${error}`
      : state === "released"
        ? "was released"
        : state === "loading"
          ? "is still loading"
          : "has a request yet to take effect";
  throw new IcicleError("icicle.bad_state", `Asset "${ref}" ${why}.`, {
    hint: state === "failed" || state === "released" ? `Call asset.load, then ${step}` : step,
  });
}

export const thumbnailMethod: InspectionMethod<ThumbnailParams, Thumbnail> = inspectionMethod({
  id: "render.thumbnail",
  summary:
    'Draws a ready Asset as a Thumbnail at most size pixels a side, writes it as a PNG file and returns its path and pixel hash: a Texture scaled down; a Mesh or a Material in a fixed scene of its own; a Material only the 2D Render Path draws on a white Sprite filling the image. A Scene Thumbnail frames the MeshRenderers of the Scene and its Scene Instances when forward+ can draw them, or their Sprites when the 2D Render Path is available. The Thumbnailer of the Asset Kind draws it without changing the World. A Thumbnail is drawn once per size and generation of the Asset and of the Assets it depends on; with inline "preview", the result also carries it as a base64 PNG, and file false then skips the file and its path. For icicle.thumbnail_pending, retry once asset.changes reports the generations in error.data.details.waitingFor (a list of {ref, generation}) or later ones.',
  effect: "read",
  params: schema.object({
    /** `"<Asset Kind>:<Asset Path>"` of a ready Asset. */
    ref: schema.string(),
    /** The longest side in pixels; 128 by default. */
    size: schema.optional(side),
    /** The file to write; `.icicle/thumbnails/<Asset Kind>/<Asset Path>.<size>.png` by default. */
    path: schema.optional(schema.string()),
    /** `preview` also returns the image in the result. */
    inline: schema.optional(schema.literal("preview")),
    /** `false` writes no file, for a caller that only wants the image inline. */
    file: schema.optional(schema.literal(false)),
  }),
  result: schema.object({
    ref: schema.string(),
    generation: schema.integer(),
    path: schema.optional(schema.string()),
    width: side,
    height: side,
    pixelHash: schema.string(),
    cached: schema.optional(schema.literal(true)),
    preview: schema.optional(schema.object({ width: side, height: side, base64: schema.string() })),
  }),
  async handle(params, app) {
    if (params.file === false && params.inline !== "preview") {
      throw new IcicleError(
        "icicle.invalid_params",
        'Invalid params: "inline" must be "preview" when "file" is false, or the image goes nowhere.',
        { path: "inline" },
      );
    }
    const store = storeOf(app);
    const size = params.size ?? 128;
    let ref: string;
    try {
      ref = store.canonical(params.ref);
    } catch (e) {
      throw new IcicleError(
        "icicle.invalid_params",
        `Invalid params: "ref" is invalid: ${(e as Error).message.replace(/\.$/, "")}.`,
        { path: "ref" },
      );
    }
    const { kind, path: assetPath } = parseAssetRef(ref);
    const thumbnailers = app.registry.entries(ThumbnailerKind).filter((e) => e.enabled);
    const thumbnailer = thumbnailers.find((e) => e.id === kind)?.value;
    if (!thumbnailer) {
      throw new IcicleError("icicle.unknown_name", `No Thumbnailer draws Asset Kind "${kind}".`, {
        path: "ref",
        candidates: closest(
          kind,
          thumbnailers.map((e) => e.id),
        ),
      });
    }
    const asset = readyAsset(store, ref);
    const { host } = app;
    const write = params.file !== false;
    if (write && !host.writeImage) {
      throw new IcicleError("icicle.bad_state", "The Host cannot write files.");
    }
    const { generation } = store.info(asset);
    const images = drawn.get(store) ?? new Map();
    drawn.set(store, images);
    const key = `${ref} ${size}`;
    const generations = generationsOf(store, asset);
    const hit = images.get(key);
    const cached = generations !== undefined && hit?.generations === generations;
    const image = cached ? hit.image : await thumbnailer.draw(app, asset, size);
    if (generations !== undefined) images.set(key, { generations, image });
    const path = write
      ? (params.path ?? `.icicle/thumbnails/${kind}/${assetPath.replaceAll("#", "/")}.${size}.png`)
      : undefined;
    if (path !== undefined) await host.writeImage?.(path, image);
    const { width, height, data } = image;
    return {
      ref,
      generation,
      ...(path !== undefined && { path }),
      width,
      height,
      pixelHash: fnv1a(data),
      ...(cached && { cached: true as const }),
      ...(params.inline === "preview" && {
        preview: { width, height, base64: await pngBase64(image) },
      }),
    };
  },
});

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "render.thumbnail": { params: ThumbnailParams; result: Thumbnail };
  }
}
