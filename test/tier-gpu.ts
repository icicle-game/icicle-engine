/** The adapter features that lift a GPU Session above each tier. */
const above: Record<"T0" | "T1", readonly string[]> = {
  T0: [
    "indirect-first-instance",
    "multi-draw-indirect",
    "chromium-experimental-multi-draw-indirect",
    "chromium-experimental-sampling-resource-table",
  ],
  T1: [
    "multi-draw-indirect",
    "chromium-experimental-multi-draw-indirect",
    "chromium-experimental-sampling-resource-table",
  ],
};

/** `navigator.gpu` with the adapter's features above `tier` hidden, so an App's GPU Session runs at `tier`. */
export const gpuAt = (tier: keyof typeof above): GPU =>
  ({
    async requestAdapter(options?: GPURequestAdapterOptions) {
      const adapter = await navigator.gpu.requestAdapter(options);
      if (!adapter) return null;
      const features = new Set([...adapter.features].filter((f) => !above[tier].includes(f)));
      return new Proxy(adapter, {
        get(target, key) {
          if (key === "features") return features;
          const value = Reflect.get(target, key);
          return typeof value === "function" ? value.bind(target) : value;
        },
      });
    },
  }) as unknown as GPU;
