import "./bun-unit-preload.ts";
import { createNodeGpu } from "@icicle-engine/host-node";

Object.defineProperty(navigator, "gpu", {
  value: createNodeGpu({
    adapter: process.env.ICICLE_GPU === "hardware" ? "hardware" : "software",
  }),
  configurable: true,
});
