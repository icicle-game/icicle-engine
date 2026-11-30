import type { JsonObject, Optional } from "@icicle-engine/core";

/**
 * The VFX Graph of a `.vfx.toml` document: each Emitter is a chain of stage nodes joined by particle
 * wires the format fixes, and each sub-emitter an event wire from the Emitter whose particles
 * trigger it into its Spawn node. Every edit is a new document; none changes the one it is given.
 */

export type NodeKind = "spawn" | "shape" | "forces" | "collision" | "output";
export type PinType = "particles" | "event";
export type Vec = readonly [number, number];

export interface PinRef {
  readonly node: string;
  readonly pin: string;
}

export interface PinInfo extends PinRef {
  readonly dir: "in" | "out";
  readonly type: PinType;
  /** Its row on its side of the card, from the top. */
  readonly row: number;
}

export interface GraphNode {
  /** `<emitter index>:<kind>`. */
  readonly id: string;
  readonly emitter: number;
  readonly kind: NodeKind;
  readonly pins: readonly PinInfo[];
}

export interface Wire {
  /** The input pin it ends at, `<node>.<pin>`: an input takes one wire. */
  readonly id: string;
  readonly from: PinRef;
  readonly to: PinRef;
  readonly type: PinType;
}

/** Why two pins cannot be wired. */
export type ConnectProblem = "direction" | "type" | "fixed" | "self" | "cycle";

/** The stages in the order particles go through them. */
export const STAGES: readonly NodeKind[] = ["spawn", "shape", "forces", "collision", "output"];

const particlesIn = { pin: "in", dir: "in", type: "particles", row: 0 } as const;
const particlesOut = { pin: "out", dir: "out", type: "particles", row: 0 } as const;
const PINS: Readonly<Record<NodeKind, readonly Omit<PinInfo, "node">[]>> = {
  spawn: [{ pin: "trigger", dir: "in", type: "event", row: 0 }, particlesOut],
  shape: [particlesIn, particlesOut],
  forces: [particlesIn, particlesOut, { pin: "death", dir: "out", type: "event", row: 1 }],
  collision: [particlesIn, particlesOut, { pin: "collision", dir: "out", type: "event", row: 1 }],
  output: [particlesIn],
};

type Doc = JsonObject;
interface SubEmitter {
  readonly source: number;
  readonly trigger: string;
}

const isObject = (v: unknown): v is JsonObject =>
  typeof v === "object" && v !== null && !Array.isArray(v);
/** The value at `path` under `value`. */
export const valueAt = (value: unknown, path: readonly string[]): unknown =>
  path.reduce<unknown>((v, k) => (isObject(v) ? v[k] : undefined), value);
export const emittersOf = (doc: Doc): readonly JsonObject[] =>
  Array.isArray(doc.emitters) ? (doc.emitters.filter(isObject) as JsonObject[]) : [];
const subOf = (emitter: unknown): Optional<SubEmitter> => {
  const sub = valueAt(emitter, ["spawn", "subEmitter"]);
  return isObject(sub) && typeof sub.source === "number"
    ? { source: sub.source, trigger: String(sub.trigger ?? "onDeath") }
    : undefined;
};
export const emitterOf = (node: string): number => Number(node.split(":", 1)[0]);
const kindOf = (node: string) => node.split(":")[1] as NodeKind;

/** Whether emitter `i` has a Collision node: it collides, or an emitter spawns on its collisions. */
function collides(doc: Doc, i: number): boolean {
  const all = emittersOf(doc);
  const mode = valueAt(all[i], ["update", "collision", "mode"]);
  return (
    (mode !== undefined && mode !== "none") ||
    all.some((e) => {
      const sub = subOf(e);
      return sub?.source === i && sub.trigger === "onCollision";
    })
  );
}

export function graphOf(doc: Doc): { nodes: GraphNode[]; wires: Wire[] } {
  const nodes: GraphNode[] = [];
  const wires: Wire[] = [];
  const all = emittersOf(doc);
  const wire = (from: PinRef, to: PinRef, type: PinType) =>
    wires.push({ id: `${to.node}.${to.pin}`, from, to, type });
  all.forEach((emitter, i) => {
    const kinds = STAGES.filter((k) => k !== "collision" || collides(doc, i));
    kinds.forEach((kind, k) => {
      const id = `${i}:${kind}`;
      nodes.push({ id, emitter: i, kind, pins: PINS[kind].map((p) => ({ ...p, node: id })) });
      if (k > 0)
        wire({ node: `${i}:${kinds[k - 1]}`, pin: "out" }, { node: id, pin: "in" }, "particles");
    });
    const sub = subOf(emitter);
    if (sub && sub.source !== i && sub.source >= 0 && sub.source < all.length) {
      const from =
        sub.trigger === "onCollision"
          ? { node: `${sub.source}:collision`, pin: "collision" }
          : { node: `${sub.source}:forces`, pin: "death" };
      wire(from, { node: `${i}:spawn`, pin: "trigger" }, "event");
    }
  });
  return { nodes, wires };
}

/** Whether emitter `to` is `from` or spawns, through sub-emitters, from it. */
function reaches(doc: Doc, from: number, to: number): boolean {
  const all = emittersOf(doc);
  const seen = new Set<number>();
  const queue = [from];
  for (let head = 0; head < queue.length; head++) {
    const at = queue[head] as number;
    if (at === to) return true;
    if (seen.has(at)) continue;
    seen.add(at);
    all.forEach((e, j) => {
      if (subOf(e)?.source === at) queue.push(j);
    });
  }
  return false;
}

/** The two pins as output then input. */
const ends = (a: PinInfo, b: PinInfo): readonly [PinInfo, PinInfo] =>
  a.dir === "out" ? [a, b] : [b, a];

/** Why `a` and `b`, either way round, cannot be wired; nothing when they can. */
export function connectProblem(doc: Doc, a: PinInfo, b: PinInfo): Optional<ConnectProblem> {
  if (a.dir === b.dir) return "direction";
  const [out, inp] = ends(a, b);
  if (out.type !== inp.type) return "type";
  if (out.type === "particles") return "fixed";
  const source = emitterOf(out.node);
  const target = emitterOf(inp.node);
  if (source === target) return "self";
  if (reaches(doc, target, source)) return "cycle";
  return undefined;
}

/** A copy being edited in place. */
type Draft = Record<string, unknown>;

const edited = (doc: Doc, edit: (emitters: Draft[]) => void): Doc => {
  const next = structuredClone(doc) as Draft;
  if (Array.isArray(next.emitters)) edit(next.emitters as Draft[]);
  return next as JsonObject;
};

/** `object` with `value` at `path`, making the objects on the way. */
function setIn(object: Draft, path: readonly string[], value: unknown) {
  let at = object;
  for (const key of path.slice(0, -1)) {
    if (!isObject(at[key])) at[key] = {};
    at = at[key] as Draft;
  }
  at[path.at(-1) as string] = value;
}

function dropSub(emitter: Optional<Draft>) {
  const spawn = emitter?.spawn;
  if (isObject(spawn)) delete (spawn as Draft).subEmitter;
}

/** The document with emitter `i`'s value at `path` set. */
export function withParam(
  doc: Doc,
  i: number,
  path: readonly string[],
  value: JsonObject[string],
): Doc {
  return edited(doc, (all) => {
    const emitter = all[i];
    if (emitter) setIn(emitter, path, value);
  });
}

/** The document with the event pins `a` and `b` wired, replacing what the input took before. */
export function connected(doc: Doc, a: PinInfo, b: PinInfo): Doc {
  const [out, inp] = ends(a, b);
  const was = valueAt(emittersOf(doc)[emitterOf(inp.node)], ["spawn", "subEmitter"]);
  return withParam(doc, emitterOf(inp.node), ["spawn", "subEmitter"], {
    ...(isObject(was) ? was : {}),
    source: emitterOf(out.node),
    trigger: out.pin === "collision" ? "onCollision" : "onDeath",
  });
}

/** The document without the wire into emitter `i`'s Spawn. */
export const disconnected = (doc: Doc, i: number): Doc => edited(doc, (all) => dropSub(all[i]));

/** The emitters `withoutNodes` takes away for the nodes `ids`: their Spawns', all but one at most. */
export function removedEmitters(doc: Doc, ids: readonly string[]): Set<number> {
  const removed = new Set(ids.filter((id) => kindOf(id) === "spawn").map(emitterOf));
  if (removed.size >= emittersOf(doc).length) removed.delete(Math.min(...removed));
  return removed;
}

/** Whether `withoutNodes` changes anything for node `id`. */
export const deletable = (id: string): boolean =>
  kindOf(id) === "spawn" || kindOf(id) === "collision";

/**
 * The document without the nodes `ids`: a Collision node turns collision off, with the
 * sub-emitters its collisions spawned; a Spawn node takes its emitter, except the last one, and the
 * sub-emitters it triggered. The other stages are part of their emitter and stay.
 */
export function withoutNodes(doc: Doc, ids: readonly string[]): Doc {
  const collisions = new Set(ids.filter((id) => kindOf(id) === "collision").map(emitterOf));
  const removed = removedEmitters(doc, ids);
  return edited(doc, (all) => {
    for (const c of collisions) {
      const emitter = all[c];
      if (emitter) setIn(emitter, ["update", "collision", "mode"], "none");
      for (const e of all) {
        const sub = subOf(e);
        if (sub?.source === c && sub.trigger === "onCollision") dropSub(e);
      }
    }
    const kept = all.filter((_, i) => !removed.has(i));
    for (const e of kept) {
      const sub = subOf(e);
      if (!sub) continue;
      if (removed.has(sub.source)) dropSub(e);
      else {
        const below = [...removed].filter((r) => r < sub.source).length;
        setIn(e, ["spawn", "subEmitter", "source"], sub.source - below);
      }
    }
    all.splice(0, all.length, ...kept);
  });
}

/** The document with a new emitter at the end, named apart from the others. */
export function withEmitter(doc: Doc): Doc {
  const names = new Set(emittersOf(doc).map((e) => e.name));
  let n = emittersOf(doc).length;
  while (names.has(`emitter_${n}`)) n++;
  const name = `emitter_${n}`;
  const next = structuredClone(doc) as Draft;
  next.emitters = [...emittersOf(next as JsonObject), { name }];
  return next as JsonObject;
}

/** The document with emitter `i` colliding with a plane. */
export const withCollision = (doc: Doc, i: number): Doc =>
  withParam(doc, i, ["update", "collision", "mode"], "plane");

// Geometry, in graph units: logical pixels at 100%.

export const NODE_WIDTH = 176;
export const HEADER = 32;
export const ROW = 20;
const SUMMARY = 20;
const PAD = 8;
const COLUMN = NODE_WIDTH + 56;
const LANE = HEADER + 2 * ROW + SUMMARY + PAD + 48;
export const MIN_ZOOM = 0.25;
export const MAX_ZOOM = 2;

/** Graph to screen: `screen = graph × zoom + (x, y)`. */
export interface View {
  readonly x: number;
  readonly y: number;
  readonly zoom: number;
}

export const toGraph = (v: View, [x, y]: Vec): Vec => [(x - v.x) / v.zoom, (y - v.y) / v.zoom];
export const toScreen = (v: View, [x, y]: Vec): Vec => [x * v.zoom + v.x, y * v.zoom + v.y];

/** The view zoomed by `factor`, within 25% to 200%, about the screen point `at`. */
export function zoomAt(view: View, at: Vec, factor: number): View {
  const zoom = Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, view.zoom * factor));
  const k = zoom / view.zoom;
  return { zoom, x: at[0] - (at[0] - view.x) * k, y: at[1] - (at[1] - view.y) * k };
}

/** A card's pin rows, its summary line under them. */
export const pinRows = (node: GraphNode): number => Math.max(...node.pins.map((p) => p.row)) + 1;
export const nodeHeight = (node: GraphNode): number => HEADER + pinRows(node) * ROW + SUMMARY + PAD;

/** Where a node stands until it is moved: a lane per emitter, a column per stage. */
export function autoPosition(id: string): Vec {
  return [STAGES.indexOf(kindOf(id)) * COLUMN, emitterOf(id) * LANE];
}

export function pinPoint(at: Vec, pin: PinInfo): Vec {
  return [at[0] + (pin.dir === "in" ? 0 : NODE_WIDTH), at[1] + HEADER + (pin.row + 0.5) * ROW];
}

type At = (id: string) => Vec;

/** The topmost pin within `radius` of `p`. */
export function pinAt(
  nodes: readonly GraphNode[],
  at: At,
  p: Vec,
  radius: number,
): Optional<PinInfo> {
  for (const node of [...nodes].reverse()) {
    for (const pin of node.pins) {
      const [x, y] = pinPoint(at(node.id), pin);
      if (Math.hypot(p[0] - x, p[1] - y) <= radius) return pin;
    }
  }
  return undefined;
}

/** The topmost node whose card holds `p`. */
export function nodeAt(nodes: readonly GraphNode[], at: At, p: Vec): Optional<GraphNode> {
  return [...nodes].reverse().find((node) => {
    const [x, y] = at(node.id);
    return p[0] >= x && p[0] < x + NODE_WIDTH && p[1] >= y && p[1] < y + nodeHeight(node);
  });
}

/** The nodes whose cards meet the box from corner `[x0, y0]` to `[x1, y1]`. */
export function nodesIn(
  nodes: readonly GraphNode[],
  at: At,
  [x0, y0, x1, y1]: readonly [number, number, number, number],
): string[] {
  const [left, right] = [Math.min(x0, x1), Math.max(x0, x1)];
  const [top, bottom] = [Math.min(y0, y1), Math.max(y0, y1)];
  return nodes
    .filter((node) => {
      const [x, y] = at(node.id);
      return x <= right && x + NODE_WIDTH >= left && y <= bottom && y + nodeHeight(node) >= top;
    })
    .map((n) => n.id);
}

/**
 * The view at 100%, where card text reads, that shows every node centered with a margin that
 * clears the floating tools; when they do not fit, the view from the top left node instead.
 */
export function framed(nodes: readonly GraphNode[], at: At, [width, height]: Vec): View {
  if (nodes.length === 0) return { x: 0, y: 0, zoom: 1 };
  const boxes = nodes.map((n) => {
    const [x, y] = at(n.id);
    return [x, y, x + NODE_WIDTH, y + nodeHeight(n)] as const;
  });
  const left = Math.min(...boxes.map((b) => b[0]));
  const top = Math.min(...boxes.map((b) => b[1]));
  const right = Math.max(...boxes.map((b) => b[2]));
  const bottom = Math.max(...boxes.map((b) => b[3]));
  // Above, the tools and an emitter's name over its first card.
  const [side, above] = [32, 64];
  const [spanX, spanY] = [right - left, bottom - top];
  if (spanX > width - 2 * side || spanY > height - above - side) {
    return { zoom: 1, x: side - left, y: above - top };
  }
  return {
    zoom: 1,
    x: (width - spanX) / 2 - left,
    y: above + (height - above - side - spanY) / 2 - top,
  };
}

/**
 * A wire from output `a` to input `b` as two quadratic Beziers, start, control, middle, control,
 * end: it leaves and enters level, the halves meeting smoothly at the middle.
 */
export function wireCurve(a: Vec, b: Vec): Vec[] {
  const d = Math.max(40, Math.abs(b[0] - a[0]) / 2);
  return [a, [a[0] + d, a[1]], [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2], [b[0] - d, b[1]], b];
}

const distanceToSegment = (p: Vec, a: Vec, b: Vec) => {
  const dx = b[0] - a[0];
  const dy = b[1] - a[1];
  const length = dx * dx + dy * dy;
  const t =
    length === 0 ? 0 : Math.max(0, Math.min(1, ((p[0] - a[0]) * dx + (p[1] - a[1]) * dy) / length));
  return Math.hypot(p[0] - (a[0] + t * dx), p[1] - (a[1] + t * dy));
};

/** How far `p` is from a chain of quadratic Beziers, sampled 16 steps a curve. */
function distanceToCurve(points: readonly Vec[], p: Vec): number {
  let best = Number.POSITIVE_INFINITY;
  for (let i = 0; i + 2 < points.length; i += 2) {
    const [p0, c, p1] = [points[i], points[i + 1], points[i + 2]] as [Vec, Vec, Vec];
    let last = p0;
    for (let s = 1; s <= 16; s++) {
      const t = s / 16;
      const u = 1 - t;
      const next: Vec = [
        u * u * p0[0] + 2 * u * t * c[0] + t * t * p1[0],
        u * u * p0[1] + 2 * u * t * c[1] + t * t * p1[1],
      ];
      best = Math.min(best, distanceToSegment(p, last, next));
      last = next;
    }
  }
  return best;
}

/** The wire nearest `p` within `tolerance`. */
export function wireAt(
  curves: readonly { readonly id: string; readonly points: readonly Vec[] }[],
  p: Vec,
  tolerance: number,
): Optional<string> {
  let found: Optional<string>;
  let best = tolerance;
  for (const { id, points } of curves) {
    const d = distanceToCurve(points, p);
    if (d <= best) {
      best = d;
      found = id;
    }
  }
  return found;
}
