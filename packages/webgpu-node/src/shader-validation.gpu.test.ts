import { describe, expect, test } from "bun:test";

describe("webgpu-node shader module validation with runtime checks disabled", () => {
  test("still reports WGSL parse and type errors via compilation info and rejects pipeline creation", async () => {
    const adapter = await navigator.gpu.requestAdapter();
    if (!adapter) throw new Error("expected WebGPU adapter");
    const device = await adapter.requestDevice();
    try {
      const broken = device.createShaderModule({
        label: "broken.wgsl",
        code: "@compute @workgroup_size(1) fn main() { let x: u32 = nope; }",
      });
      const info = await broken.getCompilationInfo();
      expect(info.messages.some((m) => m.type === "error")).toBe(true);
      await expect(
        device.createComputePipelineAsync({
          layout: "auto",
          compute: { module: broken, entryPoint: "main" },
        }),
      ).rejects.toThrow();

      const valid = device.createShaderModule({
        label: "valid.wgsl",
        code: "@compute @workgroup_size(1) fn main() {}",
      });
      const validInfo = await valid.getCompilationInfo();
      expect(validInfo.messages.filter((m) => m.type === "error")).toEqual([]);
      const pipe = await device.createComputePipelineAsync({
        layout: "auto",
        compute: { module: valid, entryPoint: "main" },
      });
      expect(pipe).toBeDefined();
    } finally {
      device.destroy();
    }
  });
});
