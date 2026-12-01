t=''
def sub(a,b,n=1):
    global t
    assert t.count(a)==n,(t.count(a),a); t=t.replace(a,b)
def cut(a,b,new=''):
    global t
    assert t.count(a)==1,(t.count(a),a); i=t.index(a); j=t.index(b,i); t=t[:i]+new+t[j:]
p='packages/core/native/ecs.cpp'; t=open(p).read()
cut('''// Places rows [from, to) of a Chunk of roots, if dirty''','''// ---- Chunks
''','''/** Rows [from, to) of a Chunk of an Archetype. */
struct Piece {
  u32 chunk, archetype, from, to;
};
struct Runs {
  u32 tick;
  u32 rootsRan, rootsLast, movedRan, movedLast, reparentedRan, reparentedLast, orphanedRan, orphanedLast;
  u32 any;     // whether a child may be dirty
  u32 placed;  // set when anything was
};
static inline void marked(u32 chunk, u32 tickAt, u32 tick) {
  u32 &mark = *at_<u32>(chunk + tickAt);
  // Threads that share its cache line need not write it again.
  if (mark != tick) mark = tick;
}

// Places the dirty nodes below row `row` of a Chunk, whose GlobalTransform is `parent`, all of them if
// `below`. False when `stack` is too short.
static inline bool placeBelow(const Header &h, Runs &r, f64 entity, const f32 *parent, u32 below, Visit *stack, u32 depthMax) {
  P<Location> *const locations = h.locations;
  Archetype *const archetypes = h.archetypes;
  Chunk *const chunks = h.chunks;
  const u32 shift = h.shift, mask = h.mask;
  const u32x4 m = {h.masks[0], h.masks[1], h.masks[2], h.masks[3]};
  const u32 index = (u32)(uint64_t)entity;
  u32 link = locations[index >> shift][index & mask].first, depth = 0;
  for (;;) {
    if (link == 0) {
      if (depth == 0) return true;
      const Visit &v = stack[--depth];
      link = v.link, parent = v.parent, below = v.dirty;
    }
    const Location &at = locations[(link - 1) >> shift][(link - 1) & mask];
    const Archetype &a = archetypes[at.archetype];
    u32 first = 0, moved = below;
    f32 *g = 0;
    if (a.transform && a.global) {
      const u32 c = chunks[at.chunk].base;
      if (!moved && a.childOfTick)
        moved = changed(c, a.transformTick, r.movedRan, r.movedLast) ||
                changed(c, a.childOfTick, r.reparentedRan, r.reparentedLast);
      g = at_<f32>(c + a.global) + at.row * 12;
      if (moved) {
        placeChild(parent, at_<f32>(c + a.transform) + at.row * 12, g, m);
        marked(c, a.globalTick, r.tick);
        r.placed = 1;
      }
      first = at.first;
    }
    const u32 next = at.next;
    if (first) {
      if (next) {
        if (depth == depthMax) return false;
        stack[depth++] = {next, {addressOf(parent)}, below};
      }
      link = first, parent = g, below = moved;
    } else
      link = next;
  }
}

// Places the Pieces' rows that have no parent with a Transform, if dirty, and the dirty nodes below them,
// marking what it wrote. False when `stack` is too short.
EXPORT("place")
u32 placePieces(u32 piecesAt, u32 n, u32 runsAt, u32 stackAt, u32 depthMax) {
  const Header &h = header();
  const Piece *pieces = at_<Piece>(piecesAt);
  Runs &r = *at_<Runs>(runsAt);
  Visit *const stack = at_<Visit>(stackAt);
  const u32x4 m = {h.masks[0], h.masks[1], h.masks[2], h.masks[3]};
  for (u32 at = 0; at < n; at++) {
    const Piece &p = pieces[at];
    const Archetype &a = h.archetypes[p.archetype];
    if (p.from >= p.to) continue;
    const u32 base = h.chunks[p.chunk].base;
    const f64 *entities = at_<f64>(base);
    const f32 *ts = at_<f32>(base + a.transform);
    f32 *gs = at_<f32>(base + a.global);
    if (a.childOf) {
      if (!r.any) continue;
      const u32 *parents = at_<u32>(base + a.childOf);
      for (u32 i = p.from; i < p.to; i++) {
        const u32 index = parents[i * 2];
        u32 orphaned = 0;
        if (index < h.indices) {
          const Location &parent = h.locations[index >> h.shift][index & h.mask];
          const Archetype &of = h.archetypes[parent.archetype];
          if (parent.generation == parents[i * 2 + 1] && of.global) {
            if (of.transform) continue;
            orphaned = changed(h.chunks[parent.chunk].base, of.globalTick, r.orphanedRan, r.orphanedLast);
          }
        }
        const u32 dirty = orphaned || changed(base, a.transformTick, r.movedRan, r.movedLast) ||
                          changed(base, a.childOfTick, r.reparentedRan, r.reparentedLast);
        if (dirty) {
          placeRoot(ts + i * 12, gs + i * 12, m);
          marked(base, a.globalTick, r.tick);
          r.placed = 1;
        }
        if (!placeBelow(h, r, entities[i], gs + i * 12, dirty, stack, depthMax)) return 0;
      }
      continue;
    }
    const u32 dirty = changed(base, a.transformTick, r.rootsRan, r.rootsLast);
    if (!dirty && !r.any) continue;
    if (dirty) {
      marked(base, a.globalTick, r.tick);
      r.placed = 1;
      u32 i = p.from;
      for (; i + 4 <= p.to; i += 4) placeRoots4(ts + i * 12, gs + i * 12, h.masks);
      for (; i < p.to; i++) placeRoot(ts + i * 12, gs + i * 12, m);
    }
    for (u32 i = p.from; i < p.to; i++)
      if (!placeBelow(h, r, entities[i], gs + i * 12, dirty, stack, depthMax)) return 0;
  }
  return 1;
}

''')
open(p,'w').write(t)
p='packages/core/src/kernels.ts'; t=open(p).read()
cut('''  /** Places the pieces from''','''  replay(code''','''  /** Places all the pieces; 0 when the stack is too short. */
  place(pieces: number, count: number, runs: number, stack: number, depth: number): number;
''')
sub('''export const THREAD_BYTES: number = 2 ** 16;''','''export const THREAD_BYTES: number = 2 ** 20;''')
open(p,'w').write(t)
p='packages/core/src/transform.ts'; t=open(p).read()
cut('''// Reused across Slices, calls and Steps, each''','''// Columns hold a value XORed''','''// Reused across calls, each of which leaves it empty: placing allocates nothing per node.
const rowLoc: RowLocation = { chunk: undefined, row: 0 };
/** The nodes still to visit, below `top`: their Entities, and their parents' places in `parentMatrices`, -1 without. */
let top = 0;
let stackEntities = new Float64Array(512);
let stackParents = new Int32Array(512);
/** The GlobalTransforms of the parents of the nodes still to visit, the first `parentCount`. */
let parentMatrices = new Float32Array(12 * 512);
let parentCount = 0;

function push(entity: Entity, parentSlot: number): void {
  if (top === stackEntities.length) {
    const grown = new Float64Array(top * 2);
    grown.set(stackEntities);
    stackEntities = grown;
    const parents = new Int32Array(top * 2);
    parents.set(stackParents);
    stackParents = parents;
  }
  stackEntities[top] = entity;
  stackParents[top] = parentSlot;
  top++;
}

const pushChild = (child: Entity): void => push(child, parentCount - 1);

function addParent(src: ArrayLike<number>, srcAt: number): void {
  const dst = parentCount++ * 12;
  if (parentMatrices.length < dst + 12) {
    const grown = new Float32Array(dst * 2 + 12);
    grown.set(parentMatrices);
    parentMatrices = grown;
  }
  for (let k = 0; k < 12; k++) parentMatrices[dst + k] = src[srcAt + k] as number;
}

''')
cut('''/**
 * Writes the local matrices of rows [from, to)''','''/** Composes row-major 3x4''')
cut('''/** Composes row-major 3x4''','''/** A Query that reads''','''/** Writes the GlobalTransform of a row of a Transform column under row-major 3x4 `parents[p..]`, none for p < 0, to `out[at..]`. */
function placeRow(
  t: Column,
  row: number,
  parents: Float32Array,
  p: number,
  out: Float32Array,
  at: number,
): void {
  // Read in place, as loading the row first costs more than placing it.
  const { f32, i32 } = t;
  const b = row * t.stride;
  maskedBits[0] = (i32[b + ROTATION + 3] as number) ^ rotationW;
  maskedBits[1] = (i32[b + SCALE] as number) ^ scaleX;
  maskedBits[2] = (i32[b + SCALE + 1] as number) ^ scaleY;
  maskedBits[3] = (i32[b + SCALE + 2] as number) ^ scaleZ;
  const x = f32[b + ROTATION] as number;
  const y = f32[b + ROTATION + 1] as number;
  const z = f32[b + ROTATION + 2] as number;
  const w = masked[0] as number;
  const sx = masked[1] as number;
  const sy = masked[2] as number;
  const sz = masked[3] as number;
  const b0 = (1 - 2 * (y * y + z * z)) * sx;
  const b1 = 2 * (x * y - w * z) * sy;
  const b2 = 2 * (x * z + w * y) * sz;
  const b3 = f32[b + TRANSLATION] as number;
  const b4 = 2 * (x * y + w * z) * sx;
  const b5 = (1 - 2 * (x * x + z * z)) * sy;
  const b6 = 2 * (y * z - w * x) * sz;
  const b7 = f32[b + TRANSLATION + 1] as number;
  const b8 = 2 * (x * z - w * y) * sx;
  const b9 = 2 * (y * z + w * x) * sy;
  const b10 = (1 - 2 * (x * x + y * y)) * sz;
  const b11 = f32[b + TRANSLATION + 2] as number;
  if (p < 0) {
    out[at] = b0;
    out[at + 1] = b1;
    out[at + 2] = b2;
    out[at + 3] = b3;
    out[at + 4] = b4;
    out[at + 5] = b5;
    out[at + 6] = b6;
    out[at + 7] = b7;
    out[at + 8] = b8;
    out[at + 9] = b9;
    out[at + 10] = b10;
    out[at + 11] = b11;
    return;
  }
  for (let r = 0; r < 12; r += 4) {
    const a0 = parents[p + r] as number;
    const a1 = parents[p + r + 1] as number;
    const a2 = parents[p + r + 2] as number;
    const a3 = parents[p + r + 3] as number;
    out[at + r] = a0 * b0 + a1 * b4 + a2 * b8;
    out[at + r + 1] = a0 * b1 + a1 * b5 + a2 * b9;
    out[at + r + 2] = a0 * b2 + a1 * b6 + a2 * b10;
    out[at + r + 3] = a0 * b3 + a1 * b7 + a2 * b11 + a3;
  }
}

''')
sub('''  if (parentSlot >= 0) {
    placeChild(transforms, row, parentMatrices, parentSlot * 12, out, at);
  } else placeRoots(transforms, globals, row, row + 1);
  // Children compose with the stored f32 values, just as when only the children are dirty.
  if (hierarchy.hasChildren(entity)) pushChildrenOf(hierarchy, entity, out, at, true);
''','''  placeRow(transforms, row, parentMatrices, parentSlot * 12, out, at);
  if (!hierarchy.hasChildren(entity)) return;
  // Children compose with the stored f32 values, as propagation has them.
  addParent(out, at);
  hierarchy.forEachChild(entity, pushChild);
''')
sub('''  push(e, parent ? 0 : -1, true);
  while (top > 0) {
    const i = pop();
    placeNode(stackEntities[i] as Entity, stackParents[i] as number, nodes, hierarchy);
  }
  endTraversal();
}''','''  push(e, parent ? 0 : -1);
  while (top > 0) {
    const parentSlot = stackParents[--top] as number;
    // Those left were pushed before it, so no parent since added is theirs.
    parentCount = parentSlot + 1;
    placeNode(stackEntities[top] as Entity, parentSlot, nodes, hierarchy);
  }
  rowLoc.chunk = lastChunk = lastTransforms = lastGlobals = undefined;
  if (stackEntities.length > 2 ** 14) {
    stackEntities = new Float64Array(512);
    stackParents = new Int32Array(512);
  }
  if (parentMatrices.length > 12 * 2 ** 12) parentMatrices = new Float32Array(12 * 512);
}''')
cut('''const propagation = defineSystem({''','''/** Transform, GlobalTransform, the `icicle.transform`''','''/** Words of `Runs` and `Piece` in native/ecs.cpp. */
const RUNS = 16;
const ANY = 9;
const PLACED = 10;
const PIECE = 4;

// Each Slice owns the disjoint subtrees rooted in its Chunk. Rows written outside it can share
// a GlobalTransform column, but all Slices stamp that column with the same tick.
const propagate = defineSystem({
  id: "icicle.transform.propagate",
  on: PostUpdate,
  in: [TransformSet],
  before: [PoseSet],
  params: {
    candidates: parallelQuery([opt(ChildOf)], {
      with: [Transform, GlobalTransform],
      slicePartitions: 32,
    }),
    // Says what is read and written; native/ecs.cpp finds the rows itself.
    transforms: query([read(Transform), write(GlobalTransform)]),
    movedRoots: query([], { without: [ChildOf], changed: [Transform] }),
    movedChildren: query([], { with: [ChildOf], changed: [Transform] }),
    reparented: query([], { changed: [ChildOf] }),
    // An Entity that lost its Transform keeps its GlobalTransform, freshly copied on the move.
    orphaning: query([], { without: [Transform], changed: [GlobalTransform] }),
    hierarchy: hierarchy(),
  },
  run(params) {
    const { only, slices } = params.candidates as unknown as QueryData;
    propagateSlices(params, only ? [only] : slices());
  },
});

function propagateSlices(
  params: Parameters<typeof propagate.run>[0],
  slices: readonly Slice[],
): void {
  const { candidates, movedRoots, movedChildren, reparented, orphaning } = params;
  const any = movedChildren.any() || reparented.any() || orphaning.any();
  if (!any && !movedRoots.any()) return;
  const { world } = candidates as unknown as QueryData;
  const { scratch, scratchAt, stack, depth, place } = world.kernels;
  const ran = (at: number, q: unknown): void => {
    const { lastRun } = q as QueryData;
    scratch[at] = lastRun === undefined ? 0 : 1;
    scratch[at + 1] = lastRun ?? 0;
  };
  scratch[0] = world.tick;
  ran(1, movedRoots);
  ran(3, movedChildren);
  ran(5, reparented);
  ran(7, orphaning);
  scratch[ANY] = any ? 1 : 0;
  scratch[PLACED] = 0;
  const room = Math.floor((scratch.length - RUNS) / PIECE);
  for (let at = 0; at < slices.length; at += room) {
    const count = Math.min(room, slices.length - at);
    for (let i = 0; i < count; i++) {
      const slice = slices[at + i] as Slice;
      const to = RUNS + i * PIECE;
      scratch[to] = slice[1].id;
      scratch[to + 1] = slice[0].id;
      scratch[to + 2] = slice[2];
      scratch[to + 3] = slice[3];
    }
    if (!place(scratchAt + RUNS * 4, count, scratchAt, stack, depth)) {
      throw new RangeError(
        `The Hierarchy is too deep: over ${depth} Entities above one another have a sibling after them.`,
      );
    }
  }
  if (scratch[PLACED]) world.stamps(GlobalTransform).count++;
}

''')
sub("register: [GlobalTransform, Transform, TransformSet, PoseSet, propagate],","register: [\n    GlobalTransform,\n    Transform,\n    TransformSet,\n    PoseSet,\n    Object.assign(propagate, { runSlices: propagateSlices }),\n  ],")
sub("import { ChildOf, type Hierarchy }","import { ChildOf, type Hierarchy }")
open(p,'w').write(t)
