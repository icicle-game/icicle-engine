import type { Optional } from "@icicle-engine/core";
import type { Access, GraphBuilder, GraphTexture, View, ViewFeature } from "@icicle-engine/gpu";
import type { TexturePages } from "../textures/texture-pages.ts";
import type { CameraView } from "./camera.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** In View `image-<image>`: the render-target pages, that image's copied into its page. */
    "icicle.image": GraphTexture;
  }
}

/** Copies a View's target into the render-target page at `options.layer`. */
export const imageCopyFeature = (pages: () => TexturePages): ViewFeature => ({
  id: "icicle.image",
  publishes: ["icicle.image"],
  setup(graph, { target, options }) {
    const { groups, renderTargetGroup } = pages();
    const into = graph.importTexture("pages", groups[renderTargetGroup] as GPUTexture);
    graph.copyPass(
      "copy",
      { reads: [[target, "copy-src"]], writes: [[into, "copy-dst"]] },
      (encoder, r) => {
        const source = r.texture(target);
        encoder.copyTextureToTexture(
          { texture: source },
          { texture: r.texture(into), origin: [0, 0, options.layer as number] },
          [source.width, source.height],
        );
      },
    );
    graph.publish("icicle.image", into);
  },
});

/**
 * `views`, each image's first View clearing it to transparent black, as a canvas starts each frame,
 * and its last View followed by View `image-<image>`, which copies the image into its render-target
 * page; `images` lists the images by number in the order of their pages.
 */
export function withImageCopies(
  views: readonly View[],
  images: ReadonlyMap<number, GPUTexture>,
): View[] {
  const pages = [...images];
  return views.flatMap((view, i) => {
    const layer = pages.findIndex(([, texture]) => texture === view.target);
    if (layer < 0) return [view];
    const onImage = (v: View) => v.target === view.target;
    const first = !views.slice(0, i).some(onImage);
    const run: View = first ? { ...view, clear: [0, 0, 0, 0] } : view;
    if (views.slice(i + 1).some(onImage)) return [run];
    const path = { id: "icicle.image", features: ["icicle.image"], options: { layer } };
    return [run, { id: `image-${pages[layer]?.[0]}`, path, target: view.target }];
  });
}

/**
 * The reads of a pass in View `view` that samples `images`, from the copies the Views before it
 * made. An image no View renders to is not read. A View that renders to an image it samples, or
 * comes before a View that does, fails the frame.
 */
export function imageReads(
  graph: GraphBuilder,
  view: string,
  images: Iterable<number>,
  frame: {
    readonly views: readonly CameraView[];
    readonly targets?: Optional<{ readonly images?: Optional<ReadonlyMap<number, GPUTexture>> }>;
  },
  handleOf: (ref: string) => number,
): Access[] {
  const { views } = frame;
  const at = views.findIndex((v) => v.id === view);
  const reads: Access[] = [];
  for (const image of new Set(images)) {
    const texture = frame.targets?.images?.get(image);
    const last = views.findLastIndex((v) => v.target === texture);
    if (last < 0) continue;
    const named = `image ${image} (Texture Handle ${handleOf(`icicle.image:${image}`)})`;
    const self = views[at] as CameraView;
    if (self.target === texture) {
      throw new Error(`View "${view}" samples ${named}, which it renders to.`);
    }
    if (last > at) {
      const writer = views[last] as CameraView;
      throw new Error(
        `View "${view}" samples ${named} before View "${writer.id}" renders it; give Camera ${writer.camera} a lower order than Camera ${self.camera}.`,
      );
    }
    reads.push([graph.published("icicle.image", `image-${image}`), "sampled"]);
  }
  return reads;
}
