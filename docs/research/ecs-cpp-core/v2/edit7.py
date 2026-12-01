import os
B=os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/")
def load(f): return open(B+f).read()
def save(f,s): open(B+f,"w").write(s)
def rep(s,a,b):
    assert s.count(a)==1,(s.count(a),a[:90]); return s.replace(a,b)
w=load("world.ts")
w=rep(w,'''  readonly chunks: ChunkData[];
  /** What `structure`''','''  readonly chunks: ChunkData[];
  /** How many they are. */
  readonly chunkCount: number;
  /** What `structure`''')
w=rep(w,'''  get chunks(): ChunkData[] {
    const { table } = this;''','''  get chunkCount(): number {
    const { table } = this;
    return table ? (table[this.version + A.chunkCount - A.version] as number) : this.list.length;
  }
  get chunks(): ChunkData[] {
    const { table } = this;''')
save("world.ts",w)
q=load("query.ts")
q=rep(q,'''  slices(partitions?: number): readonly Slice[];
''','''  slices(partitions?: number): readonly Slice[];
  /** How many those are, which costs less than to list them. */
  sliceCount(partitions?: number): number;
  /** Those from `from` to `to`, that one excluded. */
  slicesIn(from: number, to: number, partitions?: number): readonly Slice[];
''')
a=q.index("      if (partitions === 1) {\n        const slices: Slice[] = [];"); b=q.index("      const matches = archetypes().flatMap")
q=q[:a]+'''      if (wholeChunks(partitions)) {
        sliced = { structure, partitions, slices: chunksIn(0, counted.chunks) };
        return sliced.slices;
      }
'''+q[b:]
q=rep(q,'''  const rows = new Map<AnyComponent, RowCopy>();
''','''  /** How many Archetypes that match have Chunks, and how many of those, and for what. */
  let counted = { structure: -1, archetypes: 0, chunks: 0 };
  /** Whether each Slice is a Chunk. */
  const wholeChunks = (partitions: number): boolean => {
    if (counted.structure !== world.structure) {
      counted = { structure: world.structure, archetypes: 0, chunks: 0 };
      for (const { archetype } of archetypes()) {
        const n = archetype.chunkCount;
        if (n > 0) counted.archetypes++;
        counted.chunks += n;
      }
    }
    return partitions === 1 || counted.archetypes >= ENOUGH_SLICES;
  };
  /** The Chunks from `from` to `to` in iteration order, as Slices. */
  const chunksIn = (from: number, to: number): Slice[] => {
    const slices: Slice[] = [];
    let at = 0;
    for (const { archetype } of archetypes()) {
      if (at >= to) break;
      const n = archetype.chunkCount;
      if (at + n > from) {
        const { chunks } = archetype;
        for (let i = Math.max(0, from - at); i < n && at + i < to; i++) {
          const chunk = chunks[i] as ChunkData;
          slices.push([archetype, chunk, 0, chunk.length]);
        }
      }
      at += n;
    }
    return slices;
  };

  const rows = new Map<AnyComponent, RowCopy>();
''')
q=rep(q,'''    only: undefined,
    *chunks() {''','''    sliceCount(partitions = 1) {
      return wholeChunks(partitions) ? counted.chunks : q.slices(partitions).length;
    },
    slicesIn(from, to, partitions = 1) {
      const { structure } = world;
      const known = sliced.structure === structure && sliced.partitions === partitions;
      if (!known && wholeChunks(partitions)) return chunksIn(from, to);
      return q.slices(partitions).slice(from, to);
    },
    only: undefined,
    *chunks() {''')
save("query.ts",q)
s=load("system.ts")
s=rep(s,'''   * Returns a sliced System's slices; none for any other System.
   */
  begin(): readonly Slice[];''','''   * Returns how many Slices a sliced System has; 0 for any other System.
   */
  begin(): number;
  /** The Slices from `from` to `to` of the run, that one excluded. */
  slicesIn(from: number, to: number): readonly Slice[];''')
s=rep(s,'''    windows: Readonly<Record<string, Window>>,
  ): readonly Slice[];''','''    windows: Readonly<Record<string, Window>>,
  ): void;''')
s=rep(s,'''  const slices = (): readonly Slice[] => {
    commands.length = logs.length = 0;
    shared?.empty();
    return sliced ? sliced.slices(s.slicePartitions) : [];
  };''','''  const forget = (): void => {
    commands.length = logs.length = 0;
    shared?.empty();
  };''')
assert s.count("      return slices();\n")==2
i=s.index("      return slices();\n")
s=s[:i]+"      forget();\n      return sliced ? sliced.sliceCount(s.slicePartitions) : 0;\n"+s[i+len("      return slices();\n"):]
s=s.replace("      return slices();\n","      forget();\n")
s=rep(s,"    lastRuns: () =>","    slicesIn: (from, to) => (sliced ? sliced.slicesIn(from, to, s.slicePartitions) : []),\n    lastRuns: () =>")
save("system.ts",s)
e=load("executor.ts")
e=rep(e,"  slices: readonly Slice[] = [];\n","  slices = 0;\n")
e=rep(e,"    return this.slices.length;\n  }\n  get count","    return this.slices;\n  }\n  get count")
e=rep(e,"    return this.sliced ? this.slices.length : 1;","    return this.sliced ? this.slices : 1;")
e=rep(e,"to < from || to > slices.length) {","to < from || to > slices) {")
e=rep(e,'''    if (system.runSlices && from < to) system.runSlices(params.values(), slices, from, to);
    else for (let i = from; i < to; i++) system.run(params.values(slices[i]));
''','''    if (from < to) {
      const mine = params.slicesIn(from, to);
      if (system.runSlices) system.runSlices(params.values(), mine);
      else for (const slice of mine) system.run(params.values(slice));
    }
''')
e=e.replace("(r as Run).slices.length","(r as Run).slices").replace("run.slices.length","run.slices")
e=e.replace("import { MAX_TICK_AGE, type Slice } from","import { MAX_TICK_AGE } from")
save("executor.ts",e)
t=load("task-worker.ts")
t=rep(t,"    const slices = params.resume(m.lastRuns, m.windows);\n","    params.resume(m.lastRuns, m.windows);\n    const slices = params.slicesIn(m.from, m.to);\n")
t=rep(t,"    else if (system.runSlices) system.runSlices(params.values(), slices, m.from, m.to);","    else if (system.runSlices) system.runSlices(params.values(), slices);")
t=t.replace("    else for (let i = m.from; i < m.to; i++) runOne(slices[i]);","    else for (const slice of slices) runOne(slice);")
save("task-worker.ts",t)
p=load("transform.ts")
a=p.index("  runSlices(\n"); b=p.index("    const { candidates, movedRoots,")
p=p[:a]+'''  runSlices(params: Parameters<typeof propagation.run>[0], slices: readonly Slice[]): void {
'''+p[b:]
p=p.replace("for (let i = from; i < to; i++) runOne(i);","for (let i = 0; i < slices.length; i++) runOne(i);").replace("    for (let at = from; at < to; ) {\n      const count = Math.min(room, to - at);","    for (let at = 0; at < slices.length; ) {\n      const count = Math.min(room, slices.length - at);")
save("transform.ts",p)
s=load("system.ts")
import re
s=re.sub(r"  /\*\* Does what `run` would for each of the Slices \[from, to\), one after another\. \*/\n  runSlices\?\([^;]*;\n","  /** Does what `run` would for each of the Slices, one after another. */\n  runSlices?(params: ParamValues<P>, slices: readonly Slice[]): void;\n",s)
save("system.ts",s)
