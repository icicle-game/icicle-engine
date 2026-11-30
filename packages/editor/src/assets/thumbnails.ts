import type { Optional } from "@icicle-engine/core";
import type { RgbaImage } from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import { pngPixels } from "../inspector/png.ts";

/** A drawn Thumbnail, and the key its pixels upload under. */
export interface ThumbnailImage {
  readonly pixels: RgbaImage;
  readonly cacheKey: string;
}

export interface Thumbnails {
  /** The Thumbnail of `ref`, asked for once; nothing while it is drawn or when it cannot be. */
  get(ref: string): Optional<ThumbnailImage>;
  /** Forgets the Thumbnails of the files at `paths`, so they are drawn again. */
  forget(paths: readonly string[]): void;
}

/** The Asset Kinds `render.thumbnail` draws. */
const DRAWN = new Set(["icicle.material", "icicle.texture", "icicle.mesh", "icicle.scene"]);

/** The Asset a file's Thumbnail shows, by its kind; nothing for a kind none is drawn of. */
export function thumbnailRef(kind: string, path: string): Optional<string> {
  if (kind === "icicle.gltf") return `icicle.scene:${path}#scene`;
  return DRAWN.has(kind) ? `${kind}:${path}` : undefined;
}

interface Answer {
  readonly pixelHash: string;
  readonly preview?: Optional<{ readonly base64: string }>;
}

/** The longest side of a Thumbnail in pixels: a 64 px tile at twice the UI scale. */
const SIZE = 128;
/** Tries, a quarter second apart, while the Asset loads. */
const TRIES = 40;

/**
 * Thumbnails drawn by `app`'s `render.thumbnail` and kept by reference until it is replaced, one
 * drawn at a time; each first requests its Asset with `asset.load`.
 */
export function createThumbnails(app: AppSession, drawn: () => void): Thumbnails {
  const { call } = app;
  const images = new Map<string, Optional<ThumbnailImage>>();
  const queue: string[] = [];
  let busy = false;

  async function draw(ref: string): Promise<Optional<ThumbnailImage>> {
    await call("asset.load", { ref });
    for (let tries = 1; ; tries++) {
      try {
        const answer = (await call("render.thumbnail", {
          ref,
          size: SIZE,
          inline: "preview",
          file: false,
        })) as Optional<Answer>;
        const base64 = answer?.preview?.base64;
        if (!answer || base64 === undefined) return undefined;
        return { pixels: pngPixels(base64), cacheKey: `thumbnail:${ref}:${answer.pixelHash}` };
      } catch (e) {
        const { state } = (await call("asset.info", { ref })) as { state: string };
        // shortcut: retries on a timer while the Asset loads; follow asset.changes if this ever shows up in profiles.
        if (tries >= TRIES || state === "failed") throw e;
        await new Promise((resolve) => setTimeout(resolve, 250));
      }
    }
  }

  async function next(): Promise<void> {
    if (busy) return;
    const ref = queue.shift();
    if (ref === undefined) return;
    busy = true;
    try {
      const image = await draw(ref);
      // Forgotten meanwhile, it is drawn again when it is next shown.
      if (!images.has(ref)) return;
      images.set(ref, image);
      drawn();
    } catch {
      // Not drawn: the tile keeps its kind's icon.
    } finally {
      busy = false;
      void next();
    }
  }

  app.onReplaced(() => {
    images.clear();
    queue.length = 0;
  });

  return {
    get(ref) {
      if (!images.has(ref)) {
        images.set(ref, undefined);
        queue.push(ref);
        void next();
      }
      return images.get(ref);
    },
    forget(paths) {
      const files = new Set(paths);
      for (const ref of images.keys()) {
        const path = ref.slice(ref.indexOf(":") + 1).split("#", 1)[0] as string;
        if (files.has(path)) images.delete(ref);
      }
    },
  };
}
