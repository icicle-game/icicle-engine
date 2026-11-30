import type { FrameFeature } from "@icicle-engine/gpu";
import type { GlobalSdf } from "../gi/global-sdf.ts";

/** A Render Feature that records `globalSdf` alone, under the id the GI feature records it with. */
export const globalSdfFeature = (globalSdf: GlobalSdf): FrameFeature => ({
  id: "icicle.gi",
  scope: "frame",
  publishes: ["icicle.globalSdf", "icicle.globalSurface", "icicle.globalSdfUniforms"],
  setup(graph) {
    globalSdf.record(graph, true);
  },
});
