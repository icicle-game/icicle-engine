import { createNodeGpu } from "@icicle-engine/host-node";

// The same test code then reaches the GPU through navigator.gpu in Node and in the browser.
Object.defineProperty(navigator, "gpu", {
  value: createNodeGpu({
    adapter: process.env.ICICLE_GPU === "hardware" ? "hardware" : "software",
  }),
  configurable: true,
});
