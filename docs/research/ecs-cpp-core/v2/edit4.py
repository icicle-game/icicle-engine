import os
B=os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/")
def load(f): return open(B+f).read()
def save(f,s): open(B+f,"w").write(s)
def rep(s,a,b):
    assert s.count(a)==1,(s.count(a),a[:90]); return s.replace(a,b)
s=load("system.ts")
s=rep(s,'''  /** How many row ranges per Chunk to give its sliced Query, one by default. */
  readonly slicePartitions?: number;
}
''','''  /** How many row ranges per Chunk to give its sliced Query, one by default. */
  readonly slicePartitions?: number;
  /** Does what `run` would for each of the Slices [from, to), one after another. */
  readonly runSlices?: (
    params: ParamValues<P>,
    slices: readonly Slice[],
    from: number,
    to: number,
  ) => void;
}
''')
save("system.ts",s)
s=load("executor.ts")
s=rep(s,'''    for (let i = from; i < to; i++) this.system.run(this.params.values(slices[i]));
''','''    const { system, params } = this;
    if (system.runSlices && from < to) system.runSlices(params.values(), slices, from, to);
    else for (let i = from; i < to; i++) system.run(params.values(slices[i]));
''')
save("executor.ts",s)
s=load("task-worker.ts")
s=rep(s,'''    for (let i = m.from; i < m.to; i++) runOne(slices[i]);
''','''    else if (system.runSlices) system.runSlices(params.values(), slices, m.from, m.to);
    else for (let i = m.from; i < m.to; i++) runOne(slices[i]);
''')
save("task-worker.ts",s)
s=load("transform.ts")
a=s.index("const masksWritten = new WeakSet"); b=s.index("const propagate = defineSystem({")
s=s[:a]+s[b:]
a=s.index("    const { world } = candidates as unknown as QueryData;"); b=s.index("    // Each Slice owns the disjoint subtrees rooted in its Chunk.")
s=s[:a]+s[b:]
a=s.index("        if (kernels) {\n"); b=s.index("        const gc = chunk.column(GlobalTransform) as Column;\n        const gf")
s=s[:a]+s[b:]
s=rep(s,"const propagate = defineSystem({","const propagation = defineSystem({")
a=s.index("/** Transform, GlobalTransform, the `icicle.transform` System Set")
s=s[:a]+'''/** Words of `Runs` and `Piece` in native/ecs.cpp. */
const RUNS = 16;
const ANY = 7;
const PLACED = 8;
const PIECE = 4;

const propagate = {
  ...propagation,
  runSlices(
    params: Parameters<typeof propagation.run>[0],
    slices: readonly Slice[],
    from: number,
    to: number,
  ): void {
    const { candidates, movedRoots, movedChildren, reparented, orphaning } = params;
    const any = movedChildren.any() || reparented.any() || orphaning.any();
    if (!any && !movedRoots.any()) return;
    const sliced = candidates as unknown as QueryData;
    const { world } = sliced;
    const { kernels } = world;
    const runOne = (i: number): void => {
      sliced.only = slices[i];
      propagation.run(params);
    };
    if (!kernels) {
      for (let i = from; i < to; i++) runOne(i);
      return;
    }
    const { scratch } = kernels;
    const ran = (at: number, q: unknown): void => {
      const { lastRun } = q as QueryData;
      scratch[at] = lastRun === undefined ? 0 : 1;
      scratch[at + 1] = lastRun ?? 0;
    };
    scratch[0] = world.tick;
    ran(1, movedRoots);
    ran(3, movedChildren);
    ran(5, reparented);
    scratch[ANY] = any ? 1 : 0;
    scratch[PLACED] = 0;
    const room = Math.floor((scratch.length - RUNS) / PIECE);
    for (let at = from; at < to; ) {
      const count = Math.min(room, to - at);
      for (let i = 0; i < count; i++) {
        const slice = slices[at + i] as Slice;
        const to = RUNS + i * PIECE;
        scratch[to] = slice[1].id;
        scratch[to + 1] = slice[0].id;
        scratch[to + 2] = slice[2];
        scratch[to + 3] = slice[3];
      }
      for (let i = 0; i < count; i++) {
        const { scratchAt, stack, depth } = kernels;
        i = kernels.place(scratchAt + RUNS * 4, i, count, scratchAt, stack, depth);
        if (i === count) break;
        runOne(at + i);
      }
      at += count;
    }
    if (scratch[PLACED]) world.stamps(GlobalTransform).count++;
  },
};

'''+s[a:]
s=s.replace('import { HEADER } from "./kernels.ts";\n','')
s=rep(s,"  type RowLocation,\n  read,","  type RowLocation,\n  read,\n  type Slice,")
s=s.replace("    const anyChildDirty = movedChildren.any() || reparented.any() || orphaning.any();\n    if (!anyChildDirty","    const anyChildDirty = movedChildren.any() || reparented.any() || orphaning.any();\n    if (!anyChildDirty")
s=rep(s,"      slicePartitions: 8,","      slicePartitions: 32,")
save("transform.ts",s)
s=load("world.ts")
s=rep(s,"    st[H.rows] = rows;\n","    st[H.rows] = rows;\n    st.set(MASKS, H.masks);\n")
save("world.ts",s)
