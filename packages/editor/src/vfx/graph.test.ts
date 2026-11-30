import type { JsonObject } from "@icicle-engine/core";
import { expect, test } from "vitest";
import {
  autoPosition,
  connected,
  connectProblem,
  disconnected,
  framed,
  type GraphNode,
  graphOf,
  NODE_WIDTH,
  nodeAt,
  nodesIn,
  pinAt,
  pinPoint,
  toScreen,
  type Vec,
  wireAt,
  wireCurve,
  withCollision,
  withEmitter,
  withoutNodes,
  withParam,
  zoomAt,
} from "./graph.ts";

/** A fountain: `jet` sprays, `splash` spawns where a jet particle hits, `mist` where one dies. */
const fountain = (): JsonObject => ({
  format: "icicle.vfx@1",
  emitters: [
    { name: "jet", spawn: { rate: 40 }, update: { collision: { mode: "plane" } } },
    {
      name: "splash",
      spawn: { rate: 0, subEmitter: { source: 0, trigger: "onCollision", count: 2 } },
      update: { collision: { mode: "none" } },
    },
    {
      name: "mist",
      spawn: { rate: 0, subEmitter: { source: 0, trigger: "onDeath", count: 1 } },
      update: { collision: { mode: "none" } },
    },
  ],
});

const pin = (nodes: readonly GraphNode[], node: string, name: string) => {
  const found = nodes.find((n) => n.id === node)?.pins.find((p) => p.pin === name);
  if (!found) throw new Error(`No pin ${node}.${name}.`);
  return found;
};

test("each emitter is a chain of stage nodes, Collision only where it collides, and each sub-emitter an event wire into its Spawn", () => {
  const { nodes, wires } = graphOf(fountain());
  expect(nodes.map((n) => n.id)).toEqual([
    "0:spawn",
    "0:shape",
    "0:forces",
    "0:collision",
    "0:output",
    "1:spawn",
    "1:shape",
    "1:forces",
    "1:output",
    "2:spawn",
    "2:shape",
    "2:forces",
    "2:output",
  ]);
  expect(
    wires.map((w) => [`${w.from.node}.${w.from.pin}`, `${w.to.node}.${w.to.pin}`, w.type]),
  ).toEqual(
    expect.arrayContaining([
      ["0:forces.out", "0:collision.in", "particles"],
      ["0:collision.out", "0:output.in", "particles"],
      ["1:forces.out", "1:output.in", "particles"],
      ["0:collision.collision", "1:spawn.trigger", "event"],
      ["0:forces.death", "2:spawn.trigger", "event"],
    ]),
  );
  expect(wires).toHaveLength(4 + 3 + 3 + 2);
});

test("an event output connects only to another emitter's Spawn trigger, and never into a cycle", () => {
  const doc = fountain();
  const { nodes } = graphOf(doc);
  const death = pin(nodes, "1:forces", "death");
  expect(connectProblem(doc, death, pin(nodes, "1:shape", "in"))).toBe("type");
  expect(connectProblem(doc, death, pin(nodes, "1:spawn", "trigger"))).toBe("self");
  expect(connectProblem(doc, death, pin(nodes, "2:forces", "death"))).toBe("direction");
  expect(connectProblem(doc, pin(nodes, "0:shape", "out"), pin(nodes, "1:forces", "in"))).toBe(
    "fixed",
  );
  expect(
    connectProblem(doc, pin(nodes, "2:forces", "death"), pin(nodes, "1:spawn", "trigger")),
  ).toBeUndefined();
  // From the input end too.
  expect(
    connectProblem(doc, pin(nodes, "1:spawn", "trigger"), pin(nodes, "2:forces", "death")),
  ).toBeUndefined();
  // 0 triggers 1, so 1 triggering 0 would loop.
  expect(connectProblem(doc, death, pin(nodes, "0:spawn", "trigger"))).toBe("cycle");
});

test("connecting sets the target's sub-emitter, keeping its count, and disconnecting removes it", () => {
  const doc = fountain();
  const { nodes } = graphOf(doc);
  const next = connected(doc, pin(nodes, "2:forces", "death"), pin(nodes, "1:spawn", "trigger"));
  const spawn = (d: JsonObject, i: number) =>
    ((d.emitters as JsonObject[])[i] as { spawn: JsonObject }).spawn;
  expect(spawn(next, 1).subEmitter).toEqual({ source: 2, trigger: "onDeath", count: 2 });
  expect(spawn(doc, 1).subEmitter).toMatchObject({ source: 0 });
  expect(spawn(disconnected(next, 1), 1)).toEqual({ rate: 0 });
});

test("deleting a Collision node turns collision off and drops the sub-emitters it triggered; deleting a Spawn removes its emitter and renumbers the sources after it", () => {
  const doc = fountain();
  const off = withoutNodes(doc, ["0:collision"]);
  expect(graphOf(off).nodes.some((n) => n.kind === "collision")).toBe(false);
  expect((off.emitters as JsonObject[])[1]).toMatchObject({ spawn: { rate: 0 } });
  expect(((off.emitters as JsonObject[])[1] as { spawn: JsonObject }).spawn.subEmitter).toBe(
    undefined,
  );

  const chained = withParam(doc, 2, ["spawn", "subEmitter", "source"], 1);
  const gone = withoutNodes(chained, ["0:spawn", "0:shape"]);
  expect((gone.emitters as JsonObject[]).map((e) => e.name)).toEqual(["splash", "mist"]);
  expect((gone.emitters as JsonObject[])[0]).not.toHaveProperty("spawn.subEmitter");
  expect((gone.emitters as JsonObject[])[1]).toMatchObject({
    spawn: { subEmitter: { source: 0, trigger: "onDeath" } },
  });
  // A Shape, Forces or Output node alone is part of its emitter and stays.
  expect(withoutNodes(doc, ["1:shape", "1:output"])).toEqual(doc);
  // The last emitter stays: an effect has one at least.
  expect(withoutNodes(withoutNodes(gone, ["0:spawn"]), ["0:spawn"]).emitters).toHaveLength(1);
});

test("adding an emitter names it apart from the others; adding Collision turns on plane collision", () => {
  const doc = withEmitter(withEmitter(fountain()));
  expect((doc.emitters as JsonObject[]).map((e) => e.name)).toEqual([
    "jet",
    "splash",
    "mist",
    "emitter_3",
    "emitter_4",
  ]);
  expect((withCollision(doc, 1).emitters as JsonObject[])[1]).toMatchObject({
    name: "splash",
    update: { collision: { mode: "plane" } },
  });
});

test("zooming keeps the graph point under the cursor where it is, within 25% to 200%", () => {
  const view = { x: 40, y: -20, zoom: 1 };
  const at: Vec = [300, 140];
  const under = (v: typeof view): Vec => [(at[0] - v.x) / v.zoom, (at[1] - v.y) / v.zoom];
  const zoomed = zoomAt(view, at, 1.5);
  expect(zoomed.zoom).toBe(1.5);
  expect(under(zoomed)[0]).toBeCloseTo(260);
  expect(under(zoomed)[1]).toBeCloseTo(160);
  expect(zoomAt(view, at, 10).zoom).toBe(2);
  expect(zoomAt(view, at, 0.01).zoom).toBe(0.25);
});

test("pins, nodes and wires are found under a graph point", () => {
  const { nodes, wires } = graphOf(fountain());
  const at = (id: string) => autoPosition(id);
  const spawn = nodes[0] as GraphNode;
  const out = pin(nodes, "0:spawn", "out");
  const [px, py] = pinPoint(at(spawn.id), out);
  expect(px).toBe(at(spawn.id)[0] + NODE_WIDTH);
  expect(pinAt(nodes, at, [px + 4, py - 3], 6)).toEqual(out);
  expect(pinAt(nodes, at, [px + 12, py], 6)).toBeUndefined();
  expect(nodeAt(nodes, at, [at("0:shape")[0] + 10, at("0:shape")[1] + 10])?.id).toBe("0:shape");
  expect(nodeAt(nodes, at, [at("0:shape")[0] - 10, at("0:shape")[1]])).toBeUndefined();

  const a: Vec = [0, 0];
  const b: Vec = [200, 100];
  const curve = wireCurve(a, b);
  expect(curve[0]).toEqual(a);
  expect(curve[2]).toEqual([100, 50]);
  expect(curve[4]).toEqual(b);
  const curves = [{ id: "w", points: curve }];
  expect(wireAt(curves, [101, 50], 4)).toBe("w");
  expect(wireAt(curves, [150, 40], 4)).toBeUndefined();
  expect(wires.every((w) => w.id === `${w.to.node}.${w.to.pin}`)).toBe(true);
});

test("framing shows every card at 100%, centered when they fit and from the top left node when not", () => {
  const { nodes } = graphOf(fountain());
  const at = (id: string) => autoPosition(id);
  const fits = framed(nodes, at, [4000, 2000]);
  expect(fits.zoom).toBe(1);
  for (const node of nodes) {
    const [x, y] = toScreen(fits, at(node.id));
    expect(x).toBeGreaterThanOrEqual(32);
    expect(y).toBeGreaterThanOrEqual(64);
    expect(x + NODE_WIDTH).toBeLessThanOrEqual(4000 - 32);
  }
  // Too big for the view: still 100%, where the text reads, the top left node clear of the tools.
  const big = framed(nodes, at, [900, 300]);
  expect(big.zoom).toBe(1);
  expect(toScreen(big, at("0:spawn"))).toEqual([32, 64]);
});

test("a box selects the nodes it touches", () => {
  const { nodes } = graphOf(fountain());
  const at = (id: string) => autoPosition(id);
  const [x, y] = at("0:shape");
  expect(nodesIn(nodes, at, [x - 4, y - 4, x + 8, y + 8])).toEqual(["0:shape"]);
  const [fx, fy] = at("1:forces");
  expect(nodesIn(nodes, at, [x, y, fx + 1, fy + 1]).sort()).toEqual(
    ["0:shape", "0:forces", "1:shape", "1:forces"].sort(),
  );
});
