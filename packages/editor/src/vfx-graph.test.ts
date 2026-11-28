import type { Optional } from "@icicle-engine/core/protocol-client";
import { expect, test } from "vitest";
import {
  addColorStop,
  addEmitter,
  addSizeStop,
  canConnectSubEmitter,
  computeDefaultGraphLayout,
  connectSubEmitter,
  defaultVfxDoc,
  disconnectSubEmitter,
  duplicateEmitter,
  edgeBezierPath,
  fitViewTransform,
  graphBounds,
  MAX_VFX_CURVE_STOPS,
  MAX_VFX_EMITTERS,
  moveNode,
  nodeIdOf,
  normalizeVfxDoc,
  removeColorStop,
  removeEmitter,
  removeSizeStop,
  serializeVfxDoc,
  updateColorStop,
  updateSizeStop,
  VFX_FORMAT_V1,
  VFX_STAGES,
} from "./vfx-graph.ts";

test("defaultVfxDoc produces a valid starter document that round-trips through normalize and serialize", () => {
  const doc = defaultVfxDoc();
  expect(doc.format).toBe(VFX_FORMAT_V1);
  expect(doc.emitters).toHaveLength(1);
  expect(doc.emitters[0]?.name).toBe("emitter_0");
  expect(doc.emitters[0]?.spawn.rate).toBe(10);

  const json = serializeVfxDoc(doc);
  expect(json.format).toBe(VFX_FORMAT_V1);
  expect(normalizeVfxDoc(json)).toEqual(doc);
});

test("normalizeVfxDoc fills schema defaults for sparse TOML/JSON documents and maps lit string values", () => {
  const doc = normalizeVfxDoc({
    format: "icicle.vfx@1",
    emitters: [
      {
        name: "sparks",
        render: { mode: "billboard", lit: "lit" },
      },
    ],
  });
  expect(doc.boundsHalfExtent).toEqual([2, 2, 2]);
  expect(doc.emitters).toHaveLength(1);
  const em = doc.emitters[0];
  if (!em) throw new Error("Expected normalized emitter");
  expect(em.name).toBe("sparks");
  expect(em.capacity).toBe(256);
  expect(em.simulationSpace).toBe("world");
  expect(em.duration).toBe(2.0);
  expect(em.looping).toBe(true);
  expect(em.spawn).toEqual({ rate: 10, bursts: [] });
  expect(em.shape).toEqual({
    kind: "point",
    radius: 0.5,
    angle: 0.5,
    thickness: 1,
    halfExtents: [0.5, 0.5, 0.5],
    offset: [0, 0, 0],
  });
  expect(em.init.lifetime).toEqual([0.5, 1]);
  expect(em.init.color).toEqual([1, 1, 1, 1]);
  expect(em.init.colorB).toBeUndefined();
  expect(em.update.collision.mode).toBe("none");
  expect(em.update.turbulence).toEqual({ strength: 0, frequency: 1, scrollSpeed: 0.5 });
  expect(em.render.lit).toBe(true);
  expect(em.render.blend).toBe("premultiplied");
  expect(em.render.flipbook).toEqual([1, 1]);
});

const must = <T>(v: Optional<T>): T => {
  if (v === undefined) throw new Error("Expected defined value");
  return v;
};

test("addEmitter, duplicateEmitter, and removeEmitter maintain unique names, max limit, and clean sub-emitter indices", () => {
  let doc = defaultVfxDoc();
  doc = must(addEmitter(doc, "smoke"));
  doc = must(addEmitter(doc));
  expect(doc.emitters.map((e) => e.name)).toEqual(["emitter_0", "smoke", "emitter_2"]);

  // Connect emitter_0 -> smoke -> emitter_2.
  doc = must(connectSubEmitter(doc, 0, 1, "onDeath")).doc;
  doc = must(connectSubEmitter(doc, 1, 2, "onCollision")).doc;
  expect(doc.emitters[1]?.spawn.subEmitter?.source).toBe(0);
  expect(doc.emitters[2]?.spawn.subEmitter?.source).toBe(1);

  // Removing smoke (index 1) clears emitter_2's dangling source reference.
  const afterRemove = must(removeEmitter(doc, 1));
  expect(afterRemove.emitters.map((e) => e.name)).toEqual(["emitter_0", "emitter_2"]);
  expect(afterRemove.emitters[1]?.spawn.subEmitter).toBeUndefined();

  // Removing index 0 when index 2 references index 1 decrements index 2's source to 0.
  const shiftTest = must(removeEmitter(doc, 0));
  expect(shiftTest.emitters.map((e) => e.name)).toEqual(["smoke", "emitter_2"]);
  expect(shiftTest.emitters[0]?.spawn.subEmitter).toBeUndefined();
  expect(shiftTest.emitters[1]?.spawn.subEmitter?.source).toBe(0);

  // Cannot remove the last remaining emitter.
  expect(removeEmitter(defaultVfxDoc(), 0)).toBeUndefined();

  // Duplicate creates a distinct emitter copy.
  const dup = must(duplicateEmitter(defaultVfxDoc(), 0));
  expect(dup.emitters).toHaveLength(2);
  expect(dup.emitters[1]?.name).toBe("emitter_0_copy");

  // Respects MAX_VFX_EMITTERS.
  let full = defaultVfxDoc();
  while (full.emitters.length < MAX_VFX_EMITTERS) full = must(addEmitter(full));
  expect(addEmitter(full)).toBeUndefined();
  expect(duplicateEmitter(full, 0)).toBeUndefined();
});

test("connectSubEmitter rejects self-links and cycles, and topologically reorders when linking from a later emitter to an earlier one", () => {
  let doc = defaultVfxDoc();
  doc = must(addEmitter(doc, "burst"));
  doc = must(addEmitter(doc, "trails"));

  // Self-loop rejected.
  expect(canConnectSubEmitter(doc, 0, 0)).toBe(false);
  expect(connectSubEmitter(doc, 0, 0, "onDeath")).toBeUndefined();

  // Link trails (2) -> emitter_0 (0): acyclic, reorders so source precedes target.
  expect(canConnectSubEmitter(doc, 2, 0)).toBe(true);
  const linked = must(
    connectSubEmitter(doc, 2, 0, "onCollision", { count: 4, inheritVelocity: 0.5 }),
  );
  expect(linked.fromIndex).toBeLessThan(linked.toIndex);
  const child = must(linked.doc.emitters[linked.toIndex]);
  expect(child.name).toBe("emitter_0");
  expect(child.spawn.subEmitter).toEqual({
    source: linked.fromIndex,
    trigger: "onCollision",
    count: 4,
    inheritVelocity: 0.5,
    inheritColor: false,
  });
  expect(linked.doc.emitters[linked.fromIndex]?.name).toBe("trails");

  // Link emitter_0 -> burst, then try linking burst -> trails (would form 3-cycle).
  const burstIdx = linked.doc.emitters.findIndex((e) => e.name === "burst");
  const chain = must(connectSubEmitter(linked.doc, linked.toIndex, burstIdx, "onDeath"));
  const trailsAfter = chain.doc.emitters.findIndex((e) => e.name === "trails");
  const burstAfter = chain.doc.emitters.findIndex((e) => e.name === "burst");
  expect(canConnectSubEmitter(chain.doc, burstAfter, trailsAfter)).toBe(false);
  expect(connectSubEmitter(chain.doc, burstAfter, trailsAfter, "onDeath")).toBeUndefined();

  // Disconnect clears subEmitter cleanly.
  const disconnected = disconnectSubEmitter(chain.doc, burstAfter);
  expect(disconnected.emitters[burstAfter]?.spawn.subEmitter).toBeUndefined();
});

test("sizeOverLife and colorOverLife stop helpers clamp, sort ascending by t, and cap at MAX_VFX_CURVE_STOPS", () => {
  let sizes = addSizeStop([], 0, 1);
  sizes = addSizeStop(sizes, 1, 0);
  sizes = addSizeStop(sizes, 0.5, 2);
  expect(sizes).toEqual([
    [0, 1],
    [0.5, 2],
    [1, 0],
  ]);

  sizes = updateSizeStop(sizes, 0, 0.8, -5);
  expect(sizes).toEqual([
    [0.5, 2],
    [0.8, 0],
    [1, 0],
  ]);
  expect(removeSizeStop(sizes, 1)).toEqual([
    [0.5, 2],
    [1, 0],
  ]);

  let cappedSizes = sizes;
  for (let i = 0; i < 12; i++) cappedSizes = addSizeStop(cappedSizes);
  expect(cappedSizes).toHaveLength(MAX_VFX_CURVE_STOPS);

  let colors = addColorStop([], 0, [1, 0, 0, 1]);
  colors = addColorStop(colors, 1, [0, 0, 1, 0]);
  colors = updateColorStop(colors, 1, 0.25, [0, 1, 0, 0.5]);
  expect(colors).toEqual([
    [0, 1, 0, 0, 1],
    [0.25, 0, 1, 0, 0.5],
  ]);
  expect(removeColorStop(colors, 0)).toEqual([[0.25, 0, 1, 0, 0.5]]);

  let cappedColors = colors;
  for (let i = 0; i < 12; i++) cappedColors = addColorStop(cappedColors);
  expect(cappedColors).toHaveLength(MAX_VFX_CURVE_STOPS);
});

test("computeDefaultGraphLayout builds stage nodes, stage edges, sub-emitter edges, custom positions, bounds, and fit-to-view", () => {
  let doc = defaultVfxDoc();
  doc = must(addEmitter(doc, "sparks"));
  doc = must(connectSubEmitter(doc, 0, 1, "onDeath")).doc;

  const base = computeDefaultGraphLayout(doc);
  expect(base.nodes).toHaveLength(2 * VFX_STAGES.length);
  const stageEdges = base.edges.filter((e) => e.kind === "stage");
  const subEdges = base.edges.filter((e) => e.kind !== "stage");
  expect(stageEdges).toHaveLength(2 * (VFX_STAGES.length - 1));
  expect(subEdges).toHaveLength(1);
  expect(subEdges[0]).toMatchObject({
    kind: "onDeath",
    fromNodeId: nodeIdOf(0, "update"),
    toNodeId: nodeIdOf(1, "spawn"),
    fromEmitter: 0,
    toEmitter: 1,
  });

  // Moving a node updates its coordinates and attached edges.
  const movedPositions = moveNode(base.positions, nodeIdOf(1, "spawn"), { x: 420, y: 360 });
  const moved = computeDefaultGraphLayout(doc, movedPositions);
  const spawnNode = must(moved.nodes.find((n) => n.id === nodeIdOf(1, "spawn")));
  expect({ x: spawnNode.x, y: spawnNode.y }).toEqual({ x: 420, y: 360 });
  expect(moved.edges.find((e) => e.kind === "onDeath")?.x2).toBe(420);

  // Bounds, fitViewTransform, and Bezier path helper.
  const bounds = graphBounds(moved.nodes);
  expect(bounds.width).toBeGreaterThan(0);
  expect(bounds.height).toBeGreaterThan(0);
  const fit = fitViewTransform(bounds, 800, 500);
  expect(fit.scale).toBeGreaterThanOrEqual(0.25);
  expect(fit.scale).toBeLessThanOrEqual(2);
  expect(edgeBezierPath(10, 20, 200, 120)).toMatch(/^M 10 20 C /);
});
