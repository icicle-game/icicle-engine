import { createNodeGpu } from "@icicle-engine/host-node";
import { afterAll } from "vitest";

// The same test code then reaches the GPU through navigator.gpu in Node and in the browser.
Object.defineProperty(navigator, "gpu", {
  value: createNodeGpu({
    adapter: process.env.ICICLE_GPU === "hardware" ? "hardware" : "software",
  }),
  configurable: true,
});

// Node will not exit while the Dawn GPU object is still referenced.
afterAll(() => {
  Reflect.deleteProperty(navigator, "gpu");
});
