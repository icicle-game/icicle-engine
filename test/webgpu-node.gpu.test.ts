import type {
  NativeGpu,
  NativeGpuCommandEncoder,
  NativeGpuDevice,
  NativeGpuTexture,
  NativeGpuTextureView,
} from "@icicle-engine/host-node";
import { describe, expect, test } from "vitest";

const gpu = navigator.gpu as NativeGpu;

describe("webgpu-node bindings", () => {
  test("accepts per-stage storage limits advertised by adapter.limits", async () => {
    const adapter = await gpu.requestAdapter();
    expect(adapter).not.toBeNull();
    if (!adapter) return;
    const device = await adapter.requestDevice({
      requiredLimits: {
        maxStorageBuffersInVertexStage: adapter.limits.maxStorageBuffersInVertexStage,
        maxStorageTexturesInVertexStage: adapter.limits.maxStorageTexturesInVertexStage,
        maxStorageBuffersInFragmentStage: adapter.limits.maxStorageBuffersInFragmentStage,
        maxStorageTexturesInFragmentStage: adapter.limits.maxStorageTexturesInFragmentStage,
      },
    });
    expect(device.limits.maxStorageBuffersInVertexStage).toBeGreaterThan(0);
    device.destroy();
  });

  test("handles internal error scope and textureBindingViewDimension without aborting", async () => {
    const adapter = await gpu.requestAdapter();
    if (!adapter) throw new Error("expected a WebGPU adapter");
    const device = await adapter.requestDevice();
    try {
      device.pushErrorScope("internal");
      expect(await device.popErrorScope()).toBeNull();

      const texture = device.createTexture({
        size: [4, 4],
        format: "rgba8unorm",
        usage: GPUTextureUsage.TEXTURE_BINDING,
      });
      expect(texture.textureBindingViewDimension).toBeUndefined();
      texture.destroy();
    } finally {
      device.destroy();
    }
  });

  test("rejects invalid mapAsync mode instead of aborting", async () => {
    const adapter = await gpu.requestAdapter();
    if (!adapter) throw new Error("expected a WebGPU adapter");
    const device = await adapter.requestDevice();
    try {
      const buffer = device.createBuffer({
        size: 16,
        usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST,
      });
      await expect(buffer.mapAsync(0)).rejects.toMatchObject({ name: "OperationError" });
      await expect(buffer.mapAsync(GPUMapMode.READ | GPUMapMode.WRITE)).rejects.toMatchObject({
        name: "OperationError",
      });
      buffer.destroy();
    } finally {
      device.destroy();
    }
  });

  test("rejects malformed native window handles with a JS error", () => {
    expect(() =>
      gpu.createCanvasContext({ kind: "x11", displayHandle: "not-hex", windowHandle: "1" }),
    ).toThrow();
    expect(() =>
      gpu.createCanvasContext({ kind: "x11", displayHandle: "0", windowHandle: "0" }),
    ).toThrow();
    expect(() =>
      gpu.createCanvasContext({ kind: "wayland", displayHandle: "1", windowHandle: "1" }),
    ).toThrow();
  });

  test("recovers from failed requestDevice and aborts pending buffer maps on device.destroy", async () => {
    const adapter = await gpu.requestAdapter();
    if (!adapter) throw new Error("expected a WebGPU adapter");
    await expect(
      adapter.requestDevice({ requiredLimits: { maxBindGroups: 999_999 } }),
    ).rejects.toThrow();

    const device = await adapter.requestDevice();
    const buffers = [0, 1, 2].map(() =>
      device.createBuffer({
        size: 16,
        usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST,
      }),
    );
    const encoder = device.createCommandEncoder();
    device.queue.submit([encoder.finish()]);
    const maps = buffers.map((b) =>
      b.mapAsync(GPUMapMode.READ).then(
        () => undefined,
        (e: unknown) => e,
      ),
    );
    device.destroy();
    for (const p of maps) {
      expect(await p).toMatchObject({ name: "AbortError" });
    }
    await expect(device.queue.onSubmittedWorkDone()).resolves.toBeUndefined();
    const lost = await device.lost;
    expect(lost.reason).toBe("destroyed");
  });

  test("dispatches uncapturederror without deadlocking on error sink", async () => {
    const adapter = await gpu.requestAdapter();
    if (!adapter) throw new Error("expected a WebGPU adapter");
    const device = await adapter.requestDevice();
    try {
      const seen = new Promise<string>((resolve) => {
        device.addEventListener("uncapturederror", (ev) => {
          ev.preventDefault();
          const error = (ev as unknown as { error: GPUError }).error;
          // Re-entering error scope inside the listener verifies error_sink lock was released.
          device.pushErrorScope("validation");
          void device.popErrorScope();
          resolve(error.message);
        });
      });
      // Trigger an uncaptured validation error by creating a buffer with invalid usage (0).
      device.createBuffer({ size: 16, usage: 0 });
      const message = await Promise.race([
        seen,
        new Promise<string>((_, reject) =>
          setTimeout(() => reject(new Error("uncapturederror timed out")), 3000),
        ),
      ]);
      expect(message.length).toBeGreaterThan(0);
    } finally {
      device.destroy();
    }
  });

  test("exposes native Vulkan device, texture, view handles and layout transitions", async () => {
    const adapter = await gpu.requestAdapter();
    if (!adapter) throw new Error("expected a WebGPU adapter");
    const device = (await adapter.requestDevice()) as NativeGpuDevice;
    const isHexHandle = (h: string) => /^0x[0-9a-f]+$/i.test(h) && BigInt(h) !== 0n;
    try {
      const handles = device.getNativeVulkanHandles();
      expect(handles).not.toBeNull();
      if (!handles) throw new Error("expected Vulkan handles");
      expect(isHexHandle(handles.instance)).toBe(true);
      expect(isHexHandle(handles.physicalDevice)).toBe(true);
      expect(isHexHandle(handles.device)).toBe(true);
      expect(isHexHandle(handles.queue)).toBe(true);
      expect(Number.isInteger(handles.queueFamilyIndex)).toBe(true);
      expect(handles.queueFamilyIndex).toBeGreaterThanOrEqual(0);
      expect(isHexHandle(handles.getInstanceProcAddr)).toBe(true);
      expect(isHexHandle(handles.getDeviceProcAddr)).toBe(true);

      const src = device.createTexture({
        size: [8, 8],
        format: "rgba16float",
        usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.RENDER_ATTACHMENT,
      }) as NativeGpuTexture;
      const dst = device.createTexture({
        size: [8, 8],
        format: "rgba16float",
        usage:
          GPUTextureUsage.STORAGE_BINDING |
          GPUTextureUsage.TEXTURE_BINDING |
          GPUTextureUsage.RENDER_ATTACHMENT,
      }) as NativeGpuTexture;
      const srcView = src.createView() as NativeGpuTextureView;
      const dstView = dst.createView() as NativeGpuTextureView;
      expect(isHexHandle(src.getNativeVulkanImage())).toBe(true);
      expect(isHexHandle(dst.getNativeVulkanImage())).toBe(true);
      expect(isHexHandle(srcView.getNativeVulkanImageView())).toBe(true);
      expect(isHexHandle(dstView.getNativeVulkanImageView())).toBe(true);
      expect(src.getNativeVulkanImage()).not.toBe(dst.getNativeVulkanImage());

      device.pushErrorScope("validation");
      const enc = device.createCommandEncoder() as NativeGpuCommandEncoder;
      enc.transitionTextures([src], [dst]);
      device.queue.submit([enc.finish()]);
      await device.queue.onSubmittedWorkDone();
      expect(await device.popErrorScope()).toBeNull();

      src.destroy();
      dst.destroy();
      expect(src.getNativeVulkanImage()).toBe("");
    } finally {
      device.destroy();
    }
    expect(device.getNativeVulkanHandles()).toBeNull();
  });

  test("per-frame render pass, bind group, view creation, and queue sync avoid JSON serialization", async () => {
    const adapter = await gpu.requestAdapter();
    if (!adapter) throw new Error("expected a WebGPU adapter");
    const device = await adapter.requestDevice();
    try {
      const tex = device.createTexture({
        size: [8, 8],
        format: "rgba8unorm",
        usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.TEXTURE_BINDING,
      });
      const depth = device.createTexture({
        size: [8, 8],
        format: "depth24plus",
        usage: GPUTextureUsage.RENDER_ATTACHMENT,
      });
      const ubo = device.createBuffer({
        size: 64,
        usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
      });
      const bgl = device.createBindGroupLayout({
        entries: [{ binding: 0, visibility: GPUShaderStage.VERTEX, buffer: { type: "uniform" } }],
      });

      let jsonCalls = 0;
      const origStringify = JSON.stringify;
      const origParse = JSON.parse;
      JSON.stringify = ((...a: Parameters<typeof JSON.stringify>) => {
        jsonCalls++;
        return origStringify(...a);
      }) as typeof JSON.stringify;
      JSON.parse = ((...a: Parameters<typeof JSON.parse>) => {
        jsonCalls++;
        return origParse(...a);
      }) as typeof JSON.parse;

      try {
        const view = tex.createView();
        const subView = tex.createView({ format: "rgba8unorm", dimension: "2d", mipLevelCount: 1 });
        const depthView = depth.createView();
        const bg = device.createBindGroup({
          layout: bgl,
          entries: [{ binding: 0, resource: { buffer: ubo, offset: 0, size: 64 } }],
        });
        expect(subView).toBeDefined();
        expect(bg).toBeDefined();
        const enc = device.createCommandEncoder();
        const pass = enc.beginRenderPass({
          colorAttachments: [
            {
              view,
              loadOp: "clear",
              storeOp: "store",
              clearValue: { r: 0.1, g: 0.2, b: 0.3, a: 1 },
            },
          ],
          depthStencilAttachment: {
            view: depthView,
            depthLoadOp: "clear",
            depthStoreOp: "store",
            depthClearValue: 1,
          },
        });
        pass.end();
        device.queue.submit([enc.finish()]);
        await device.queue.onSubmittedWorkDone();
      } finally {
        JSON.stringify = origStringify;
        JSON.parse = origParse;
      }

      expect(jsonCalls).toBe(0);
      ubo.destroy();
      depth.destroy();
      tex.destroy();
    } finally {
      device.destroy();
    }
  });

  test("retains the originating adapter while the device is alive across GC", async () => {
    let adapterRef: WeakRef<GPUAdapter> | undefined;
    const device = await (async () => {
      const adapter = await gpu.requestAdapter();
      if (!adapter) throw new Error("expected a WebGPU adapter");
      adapterRef = new WeakRef(adapter);
      return adapter.requestDevice();
    })();
    try {
      for (let i = 0; i < 4; i++) {
        Bun.gc(true);
        await new Promise((r) => setTimeout(r, 10));
      }
      expect(adapterRef?.deref()).toBeDefined();
    } finally {
      device.destroy();
    }
  });
});
