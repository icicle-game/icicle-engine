import { ptr } from "bun:ffi";
import { describe, expect, test } from "bun:test";
import type { WebGpuSymbols } from "./ffi.ts";
import type { NativeGpuDevice } from "./index.ts";
import { createNativeGpu } from "./webgpu-classes.ts";

function fakeNativeDevice() {
  const cstrs: Uint8Array[] = [];
  const toPtr = (s: string) => {
    const b = new TextEncoder().encode(`${s}\0`);
    cstrs.push(b);
    return ptr(b);
  };

  let nextOp = 1n;
  const doneOps = new Set<bigint>();
  const failedOps = new Map<bigint, string>();
  const pollCalls: number[] = [];

  const adapterJson = JSON.stringify({
    handle: "0x10",
    info: { vendor: "test", architecture: "", device: "mock", description: "mock" },
    features: [],
    limits: {},
  });
  const deviceJson = JSON.stringify({
    handle: "0x20",
    stateHandle: "0x21",
    queueHandle: "0x30",
    timestampPeriod: 1,
    features: [],
    limits: {},
    info: { vendor: "test", architecture: "", device: "mock", description: "mock" },
  });

  const syms = {
    icicle_wgpu_create_instance: () => 1n,
    icicle_wgpu_instance_release: () => {},
    icicle_wgpu_request_adapter: () => toPtr(adapterJson),
    icicle_wgpu_adapter_release: () => {},
    icicle_wgpu_adapter_request_device: () => toPtr(deviceJson),
    icicle_wgpu_device_release: () => {},
    icicle_wgpu_device_destroy: () => {},
    icicle_wgpu_device_has_pending_events: () => 0,
    icicle_wgpu_device_poll: (_dev: bigint, wait: number) => {
      pollCalls.push(wait);
      return 1;
    },
    icicle_wgpu_queue_on_submitted_work_done: () => nextOp++,
    icicle_wgpu_device_create_buffer: () => 0x40n,
    icicle_wgpu_buffer_release: () => {},
    icicle_wgpu_buffer_destroy: () => {},
    icicle_wgpu_buffer_unmap: () => {},
    icicle_wgpu_buffer_map_async: () => nextOp++,
    icicle_wgpu_async_status: (op: bigint) => (failedOps.has(op) ? 2 : doneOps.has(op) ? 1 : 0),
    icicle_wgpu_async_poll: (op: bigint) => {
      const msg = failedOps.get(op);
      return toPtr(
        msg !== undefined
          ? JSON.stringify({ done: true, ok: false, status: 2, errorType: 0, message: msg })
          : '{"done":false}',
      );
    },
    icicle_wgpu_last_error: () => toPtr(""),
  } as unknown as WebGpuSymbols;

  const gpu = createNativeGpu(syms, []);
  const requestDevice = async () => {
    const adapter = await gpu.requestAdapter();
    if (!adapter) throw new Error("expected fake adapter");
    return (await adapter.requestDevice()) as NativeGpuDevice;
  };
  return { requestDevice, doneOps, failedOps, pollCalls };
}

describe("shared non-blocking device async polling", () => {
  test("coalesces concurrent async ops into a single non-blocking device poll per tick in FIFO order", async () => {
    const { requestDevice, doneOps, pollCalls } = fakeNativeDevice();
    const device = await requestDevice();

    const order: string[] = [];
    const p1 = device.queue.onSubmittedWorkDone().then(() => order.push("work1"));
    const buf = device.createBuffer({ size: 16, usage: 1 });
    const p2 = buf.mapAsync(1).then(() => order.push("map1"));
    const p3 = device.queue.onSubmittedWorkDone().then(() => order.push("work2"));
    const p4 = device.queue.onSubmittedWorkDone().then(() => order.push("work3"));

    // Flush the initial microtask pass: all 4 ops share a single wait=0 device poll.
    await Promise.resolve();
    await Promise.resolve();
    expect(pollCalls).toEqual([0]);
    expect(order).toEqual([]);

    // Complete ops 1..4 and drive completion explicitly via device.poll().
    doneOps.add(1n);
    doneOps.add(2n);
    doneOps.add(3n);
    doneOps.add(4n);
    expect(device.poll()).toBe(true);
    expect(pollCalls).toEqual([0, 0]);
    expect(device.poll()).toBe(false);

    await Promise.all([p1, p2, p3, p4]);
    expect(order).toEqual(["work1", "map1", "work2", "work3"]);
    device.destroy();
  });

  test("timer polling calls device_poll(0) once per interval across multiple pending ops and stops once empty", async () => {
    const { requestDevice, doneOps, pollCalls } = fakeNativeDevice();
    const device = await requestDevice();

    const p1 = device.queue.onSubmittedWorkDone();
    const p2 = device.queue.onSubmittedWorkDone();
    const p3 = device.queue.onSubmittedWorkDone();
    const p4 = device.queue.onSubmittedWorkDone();

    // Wait briefly so at least one 1ms timer tick fires.
    await new Promise((r) => setTimeout(r, 8));
    // With 4 separate per-op timers, pollCalls would be ~4x higher (~25-32+); a single shared
    // timer stays at 1 poll per tick (well under 12 over 8ms) and never uses blocking wait=1.
    expect(pollCalls.every((w) => w === 0)).toBe(true);
    expect(pollCalls.length).toBeGreaterThanOrEqual(2);
    expect(pollCalls.length).toBeLessThanOrEqual(12);

    doneOps.add(1n);
    doneOps.add(2n);
    doneOps.add(3n);
    doneOps.add(4n);
    await Promise.all([p1, p2, p3, p4]);

    const afterDone = pollCalls.length;
    await new Promise((r) => setTimeout(r, 8));
    expect(pollCalls.length).toBe(afterDone);
    device.destroy();
  });

  test("device.destroy() aborts pending mapAsync and resolves pending onSubmittedWorkDone without further polls", async () => {
    const { requestDevice, pollCalls } = fakeNativeDevice();
    const device = await requestDevice();

    const buf = device.createBuffer({ size: 16, usage: 1 });
    const mapPromise = buf.mapAsync(1);
    const workPromise = device.queue.onSubmittedWorkDone();
    device.destroy();

    await expect(mapPromise).rejects.toThrow();
    await expect(workPromise).resolves.toBeUndefined();
    const countAfterDestroy = pollCalls.length;
    await new Promise((r) => setTimeout(r, 6));
    expect(pollCalls.length).toBe(countAfterDestroy);
  });

  test("explicit poll() followed by two microtask turns settles onSubmittedWorkDone consumers", async () => {
    const { requestDevice, doneOps } = fakeNativeDevice();
    const device = await requestDevice();

    let settled = false;
    void device.queue.onSubmittedWorkDone().then(() => {
      settled = true;
    });
    await Promise.resolve();
    doneOps.add(1n);
    expect(device.poll()).toBe(true);
    await Promise.resolve();
    await Promise.resolve();
    expect(settled).toBe(true);
    device.destroy();
  });

  test("buffer.unmap() while mapAsync is pending aborts the pending map with AbortError", async () => {
    const { requestDevice, doneOps } = fakeNativeDevice();
    const device = await requestDevice();

    const buf = device.createBuffer({ size: 16, usage: 1 });
    const pending = buf.mapAsync(1);
    buf.unmap();
    doneOps.add(1n);
    device.poll();
    await expect(pending).rejects.toMatchObject({ name: "AbortError" });
    device.destroy();
  });

  test("stale mapAsync completion after unmap() and a second mapAsync() does not corrupt the active map", async () => {
    const { requestDevice, doneOps, failedOps } = fakeNativeDevice();
    const device = await requestDevice();

    const buf = device.createBuffer({ size: 16, usage: 1 });
    const first = buf.mapAsync(1);
    buf.unmap();
    const second = buf.mapAsync(1);

    // First op succeeds late: must reject with AbortError without marking second mapped.
    doneOps.add(1n);
    device.poll();
    await expect(first).rejects.toMatchObject({ name: "AbortError" });
    expect(buf.mapState).toBe("pending");

    doneOps.add(2n);
    device.poll();
    await expect(second).resolves.toBeUndefined();
    expect(buf.mapState).toBe("mapped");

    // Stale failure path: third fails late after unmap() + fourth starts.
    buf.unmap();
    const third = buf.mapAsync(1);
    buf.unmap();
    const fourth = buf.mapAsync(1);
    failedOps.set(3n, "cancelled");
    device.poll();
    await expect(third).rejects.toMatchObject({ name: "AbortError" });
    expect(buf.mapState).toBe("pending");

    doneOps.add(4n);
    device.poll();
    await expect(fourth).resolves.toBeUndefined();
    expect(buf.mapState).toBe("mapped");
    device.destroy();
  });

  test("explicit 1ms poll() driving suppresses redundant internal timer device_poll calls", async () => {
    const { requestDevice, doneOps, pollCalls } = fakeNativeDevice();
    const device = await requestDevice();

    const p = device.queue.onSubmittedWorkDone();
    await Promise.resolve();
    await Promise.resolve();
    device.poll();
    const before = pollCalls.length;
    expect(before).toBe(2);

    let driven = 0;
    for (let i = 0; i < 6; i++) {
      await new Promise((r) => setTimeout(r, 1));
      device.poll();
      driven++;
    }
    // Internal fallback timer should not fire in lockstep with a caller polling every 1ms.
    expect(pollCalls.length).toBeLessThanOrEqual(before + driven + 1);

    doneOps.add(1n);
    device.poll();
    await p;
    device.destroy();
  });
});
