import { expect, test } from "vitest";
import type { GpuSession } from "./gpu-session.ts";
import {
  createRenderGraph,
  type GraphTexture,
  type RenderFeature,
  type View,
} from "./render-graph.ts";

declare module "./render-graph.ts" {
  interface PublishedResources {
    "test.color": GraphTexture;
  }
}

interface FakeTexture {
  label: string;
  format: GPUTextureFormat;
  width: number;
  height: number;
  usage: number;
  destroyed: boolean;
  createView(): { texture: FakeTexture };
  destroy(): void;
}

/** A session whose device records what the graph creates and encodes instead of touching a GPU. */
function fakeSession() {
  const log: string[] = [];
  const created: FakeTexture[] = [];
  const createdBuffers: { label: string; size: number; usage: number }[] = [];
  const passEncoder = (label: string) => ({
    draw: () => log.push(`draw in ${label}`),
    dispatchWorkgroups: () => log.push(`dispatch in ${label}`),
    end: () => log.push(`end ${label}`),
  });
  const attachment = (a: GPURenderPassColorAttachment | GPURenderPassDepthStencilAttachment) => {
    const texture = (a.view as unknown as { texture: FakeTexture }).texture;
    const ops =
      "loadOp" in a
        ? `${a.loadOp}/${a.storeOp}`
        : `${a.depthLoadOp ?? "-"}/${a.depthStoreOp ?? "-"}`;
    return `${texture.label} ${ops}`;
  };
  const encoder = {
    beginRenderPass(d: GPURenderPassDescriptor) {
      const attachments = [...d.colorAttachments, d.depthStencilAttachment]
        .filter((a) => a != null)
        .map(attachment);
      log.push(`render ${d.label} [${attachments.join(", ")}]`);
      return passEncoder(String(d.label));
    },
    beginComputePass(d: GPUComputePassDescriptor) {
      log.push(`compute ${d.label}`);
      return passEncoder(String(d.label));
    },
    copyTextureToBuffer: () => log.push("copyTextureToBuffer"),
    finish: () => ({}),
  };
  const device = {
    createCommandEncoder: () => encoder,
    queue: { submit: () => log.push("submit") },
  };
  const session = {
    device,
    tier: "T1",
    createTexture(d: GPUTextureDescriptor & { label: string }) {
      const [width, height] = d.size as number[];
      const texture = fakeTexture(d.label, d.format, width ?? 1, height ?? 1, d.usage);
      created.push(texture);
      return texture;
    },
    createBuffer(d: GPUBufferDescriptor & { label: string }) {
      const buffer = { label: d.label, size: d.size, usage: d.usage, destroy() {} };
      createdBuffers.push(buffer);
      return buffer;
    },
  } as unknown as GpuSession;
  return { session, log, created, createdBuffers };
}

function fakeTexture(
  label: string,
  format: GPUTextureFormat,
  width: number,
  height: number,
  usage: number,
): FakeTexture {
  const texture: FakeTexture = {
    label,
    format,
    width,
    height,
    usage,
    destroyed: false,
    createView: () => ({ texture }),
    destroy() {
      texture.destroyed = true;
    },
  };
  return texture;
}

const canvas = (): GPUTexture =>
  fakeTexture("canvas", "rgba8unorm", 8, 4, 0x10 | 0x01) as unknown as GPUTexture;

const view = (features: string[], target = canvas()): View => ({
  id: "main",
  path: { id: "test.path", features },
  target,
});

test("a frame runs each enabled feature's passes in order, one GPU pass each, in one submit", () => {
  const { session, log } = fakeSession();
  const scene: RenderFeature = {
    id: "test.scene",
    publishes: ["test.color"],
    setup(graph) {
      const color = graph.createTexture("color", { format: "rgba16float" });
      graph.publish("test.color", color);
      graph.rasterPass("scene", { color: [color] }, (pass) => pass.draw(3));
    },
  };
  const blit: RenderFeature = {
    id: "test.blit",
    setup(graph, view) {
      const color = graph.published("test.color");
      graph.rasterPass("blit", { color: [view.target], reads: [[color, "sampled"]] }, (pass) =>
        pass.draw(3),
      );
    },
  };
  const graph = createRenderGraph(session, { features: [scene, blit] });
  graph.render([view(["test.scene", "test.blit"])]);
  expect(log).toEqual([
    "render main/scene [main/color clear/store]",
    "draw in main/scene",
    "end main/scene",
    "render main/blit [canvas load/store]",
    "draw in main/blit",
    "end main/blit",
    "submit",
  ]);
});

test("passes no Graph Output depends on are culled: not encoded, their resources not allocated", () => {
  const { session, log, created } = fakeSession();
  const feature: RenderFeature = {
    id: "test.scene",
    setup(graph, view) {
      const debug = graph.createTexture("debug", { format: "rgba8unorm" });
      const color = graph.createTexture("color", { format: "rgba8unorm" });
      graph.rasterPass("debug", { color: [debug] }, () => log.push("debug ran"));
      graph.rasterPass("scene", { color: [color] }, () => {});
      graph.rasterPass("present", { color: [view.target], reads: [[color, "sampled"]] }, () => {});
    },
  };
  const graph = createRenderGraph(session, { features: [feature] });
  graph.render([view(["test.scene"])]);
  expect(log.filter((l) => l.startsWith("render") || l.endsWith("ran"))).toEqual([
    "render main/scene [main/color clear/store]",
    "render main/present [canvas load/store]",
  ]);
  expect(created.map((t) => t.label)).toEqual(["main/color"]);
  const snapshot = graph.snapshot();
  expect(snapshot.passes.find((p) => p.id === "main/debug")?.culled).toBe(
    "no Graph Output depends on its writes",
  );
  expect(snapshot.resources.find((r) => r.name === "main/debug")?.lifetime).toBeNull();
});
