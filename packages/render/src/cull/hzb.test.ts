import type { GpuSession } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { createHzbBuilder, hzbDimensions } from "./hzb.ts";

test("hzbDimensions rounds arbitrary viewport sizes down to conservative powers of two with full mip chain", () => {
  expect(hzbDimensions(1, 1)).toEqual({ width: 1, height: 1, mipLevelCount: 1 });
  expect(hzbDimensions(64, 64)).toEqual({ width: 64, height: 64, mipLevelCount: 7 });
  expect(hzbDimensions(1280, 720)).toEqual({ width: 1024, height: 512, mipLevelCount: 11 });
  expect(hzbDimensions(1920, 1080)).toEqual({ width: 1024, height: 1024, mipLevelCount: 11 });
  expect(hzbDimensions(100, 3)).toEqual({ width: 64, height: 2, mipLevelCount: 7 });
});

test("createHzbBuilder caches mip views and bind groups per texture pair across frames", () => {
  const createBindGroup = vi.fn(
    (desc: GPUBindGroupDescriptor) => ({ desc }) as unknown as GPUBindGroup,
  );
  const device = {
    features: new Set<string>(),
    createBindGroupLayout: vi.fn(() => ({}) as GPUBindGroupLayout),
    createPipelineLayout: vi.fn(() => ({}) as GPUPipelineLayout),
    createBindGroup,
  } as unknown as GPUDevice;
  const session = {
    device,
    tier: "T2",
    pipelines: {
      compute: vi.fn((key: string) => ({ pipeline: { key } as unknown as GPUComputePipeline })),
      ready: vi.fn(async () => {}),
    },
  } as unknown as GpuSession;
  const fakeTexture = (width: number, height: number, mipLevelCount: number) =>
    ({
      width,
      height,
      mipLevelCount,
      createView: vi.fn(
        (desc?: GPUTextureViewDescriptor) => ({ desc }) as unknown as GPUTextureView,
      ),
    }) as unknown as GPUTexture & { createView: ReturnType<typeof vi.fn> };

  const pass = {
    setPipeline: vi.fn(),
    setBindGroup: vi.fn(),
    dispatchWorkgroups: vi.fn(),
  } as unknown as GPUComputePassEncoder;

  // Ensure GPUShaderStage.COMPUTE exists in unit tests without a GPU addon loaded.
  const prevStage = (globalThis as { GPUShaderStage?: unknown }).GPUShaderStage;
  (globalThis as { GPUShaderStage?: unknown }).GPUShaderStage ??= { COMPUTE: 4 };
  try {
    const hzb = createHzbBuilder(session);
    const depthA = fakeTexture(64, 64, 1);
    const depthB = fakeTexture(64, 64, 1);
    const hzbA = fakeTexture(64, 64, 4);
    const hzbB = fakeTexture(32, 32, 3);

    const setBindGroup = pass.setBindGroup as ReturnType<typeof vi.fn>;
    const setPipeline = pass.setPipeline as ReturnType<typeof vi.fn>;

    hzb.encode(pass, depthA, hzbA);
    // 1 mip0 bind group + 3 reduce bind groups = 4 total; 1 view per mip on hzbA + 1 on depthA.
    expect(createBindGroup).toHaveBeenCalledTimes(4);
    expect(depthA.createView).toHaveBeenCalledTimes(1);
    expect(hzbA.createView).toHaveBeenCalledTimes(4);
    const firstFrameGroups = setBindGroup.mock.calls.map((c) => c[1]);

    // Repeating with the same texture pair reuses the exact bind group instances.
    setBindGroup.mockClear();
    hzb.encode(pass, depthA, hzbA);
    expect(createBindGroup).toHaveBeenCalledTimes(4);
    expect(depthA.createView).toHaveBeenCalledTimes(1);
    expect(hzbA.createView).toHaveBeenCalledTimes(4);
    expect(setBindGroup.mock.calls.map((c) => c[1])).toEqual(firstFrameGroups);

    // Swapping only srcDepth recreates mip0 only and keeps the mip-reduction chain cached.
    hzb.encode(pass, depthB, hzbA);
    expect(createBindGroup).toHaveBeenCalledTimes(5);
    expect(depthB.createView).toHaveBeenCalledTimes(1);
    expect(hzbA.createView).toHaveBeenCalledTimes(4);

    // A new destination HZB texture allocates its own cached views/groups while reusing depthA's view.
    hzb.encode(pass, depthA, hzbB);
    expect(createBindGroup).toHaveBeenCalledTimes(8);
    expect(depthA.createView).toHaveBeenCalledTimes(1);
    expect(hzbB.createView).toHaveBeenCalledTimes(3);

    // A single-mip HZB runs mip0 only and skips the reduce pipeline.
    const hzb1 = fakeTexture(1, 1, 1);
    setPipeline.mockClear();
    hzb.encode(pass, depthA, hzb1);
    expect(createBindGroup).toHaveBeenCalledTimes(9);
    expect(hzb1.createView).toHaveBeenCalledTimes(1);
    expect(setPipeline).toHaveBeenCalledTimes(1);
  } finally {
    if (prevStage === undefined) delete (globalThis as { GPUShaderStage?: unknown }).GPUShaderStage;
  }
});
