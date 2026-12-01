import os
B=os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/")
def load(f): return open(B+f).read()
def save(f,s): open(B+f,"w").write(s)
def rep(s,a,b):
    assert s.count(a)==1,(s.count(a),a[:90]); return s.replace(a,b)
p=os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/native/ecs.cpp"); s=open(p).read()
s=rep(s,"// ---- Chunks\n",'''/** Rows [from, to) of a Chunk of an Archetype. */
struct Piece {
  u32 chunk, archetype, from, to;
};
struct Runs {
  u32 tick;
  u32 rootsRan, rootsLast, movedRan, movedLast, reparentedRan, reparentedLast;
  u32 any;     // whether a child may be dirty
  u32 placed;  // set when anything was
};
// Places the Pieces whose Chunks are of roots from `at` on, up to the first that JavaScript has to do:
// one so deep that `stack` is too short, or of children, one of which has a parent that is no node.
EXPORT("place")
u32 placePieces(u32 piecesAt, u32 at, u32 n, u32 runsAt, u32 stack, u32 depthMax) {
  const Header &h = header();
  const Piece *pieces = at_<Piece>(piecesAt);
  Runs &r = *at_<Runs>(runsAt);
  for (; at < n; at++) {
    const Piece &p = pieces[at];
    const Archetype &a = h.archetypes[p.archetype];
    if (p.from >= p.to) continue;
    const u32 base = h.chunks[p.chunk].base;
    if (a.childOf) {
      if (!r.any) continue;
      const u32 *parents = at_<u32>(base + a.childOf);
      u32 i = p.from;
      for (; i < p.to; i++) {
        const u32 index = parents[i * 2];
        if (index >= h.indices) break;
        const Location &parent = h.locations[index >> h.shift][index & h.mask];
        const Archetype &of = h.archetypes[parent.archetype];
        if (parent.generation != parents[i * 2 + 1] || !of.transform || !of.global) break;
      }
      if (i < p.to) return at;
      continue;
    }
    const u32 dirty = changed(base, a.transformTick, r.rootsRan, r.rootsLast);
    if (!dirty && !r.any) continue;
    if (dirty) {
      u32 &mark = *at_<u32>(base + a.globalTick);
      if (mark != r.tick) mark = r.tick;
    }
    const i32 placed = propagate(base, p.archetype, p.from, p.to, dirty, r.tick, r.movedRan, r.movedLast,
                                 r.reparentedRan, r.reparentedLast, stack, depthMax);
    if (placed < 0) return at;
    if (dirty || placed > 0) r.placed = 1;
  }
  return n;
}

// ---- Chunks
''')
s=s.replace('EXPORT("propagate")\ni32 propagate(','static i32 propagate(')
open(p,"w").write(s)
# kernels
s=load("kernels.ts")
a=s.index("  propagate(\n    chunk: number,"); b=s.index("  replay(code: number")
s=s[:a]+'''  /** Places the pieces from `at` on; how far it got. */
  place(
    pieces: number,
    at: number,
    count: number,
    runs: number,
    stack: number,
    depth: number,
  ): number;
'''+s[b:]
s=rep(s,'''    propagate: exports.propagate as Kernels["propagate"],
''','''    place: exports.place as Kernels["place"],
''')
s=rep(s,'''  /** The first byte of this thread's stack for traversals, and how many nodes deep it goes. */
''','''  /** Words of this thread's own for anything, and their address. */
  readonly scratch: Uint32Array;
  readonly scratchAt: number;
  /** The first byte of this thread's stack for traversals, and how many nodes deep it goes. */
''')
a=s.index("  return {\n    memory,\n    stack"); b=s.index("    place: exports.place")
s=s[:a]+'''  const scratchAt = thread + CPP_BYTES;
  const stack = scratchAt + SCRATCH * 4;
  return {
    memory,
    scratch: new Uint32Array(memory.buffer, scratchAt, SCRATCH),
    scratchAt,
    stack,
    depth: Math.floor((THREAD_BYTES - CPP_BYTES - SCRATCH * 4) / 12),
'''+s[b:]
s=rep(s,"const CPP_BYTES = 2 ** 13;","const CPP_BYTES = 2 ** 13;\nconst SCRATCH = 2 ** 11;")
s=s.replace("/** Bytes of each thread's own memory: 8 KiB for C++, the rest for traversals. */","/** Bytes of each thread's own memory: 8 KiB for C++, as much for `scratch`, the rest for traversals. */")
save("kernels.ts",s)
# system.ts: batch
s=load("system.ts")
i=s.index("export interface System<"); print(s[i-200:i+1200])
