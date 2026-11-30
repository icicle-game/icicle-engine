# WASM animation apply, in wt-wasm, from the TS fix's frame (run by mk-variants.py after mk-anim.py).
p = "core/src/animation.ts"
s = open(f"{H}wt-ts/packages/{p}").read()
a = s.index("    run({ targets, players, data }) {\n      let last = -1;")
b = s.index("/** Each Entity under `root`, depth first. */")
s = s[:a] + """    run({ targets, players, data }) {
      const rowsOf = new Map<Entity, number>();
      const table: number[] = [];
      let count = 0;
      const playerRow = (e: Entity): number => {
        let row = rowsOf.get(e);
        if (row !== undefined) return row;
        const p = players.get(e)?.[0];
        row = -1;
        if (p) {
          row = count++;
          const { clip, weight, time } = p;
          for (let s = 0; s < 4; s++) table.push(clipAt(c, data.get(clip[s] as number), clip[s] as number), time[s] as number, weight[s] as number);
        }
        rowsOf.set(e, row);
        return row;
      };
      targets.forEachChunk((chunk, from, to) => {
        const tc = chunk.column(AnimationTarget) as Column;
        const vc = chunk.column(c) as Column;
        const n = to - from;
        const at = scratchFor(n, words);
        let last = -1;
        let row = -1;
        for (let i = 0; i < n; i++) {
          const tb = (from + i) * tc.stride + (tc.at.player as number);
          const e = AnimationTarget.fields.player.read(tc, tb) as Entity;
          if (e !== last) {
            last = e;
            row = playerRow(e);
          }
          I32[(at.players >> 2) + i] = row;
          U32[(at.ids >> 2) + i] = tc.u32[(from + i) * tc.stride + (tc.at.id as number)] as number;
        }
        for (let i = 0; i < count; i++) {
          for (let s = 0; s < 4; s++) {
            const k = (i * 4 + s) * 3;
            I32[(at.table >> 2) + i * 12 + s] = table[k] as number;
            F32[(at.table >> 2) + i * 12 + 4 + s] = table[k + 1] as number;
            F32[(at.table >> 2) + i * 12 + 8 + s] = table[k + 2] as number;
          }
        }
        U32.set(mask, at.mask >> 2);
        const view = vc.u32.subarray(from * vc.stride, to * vc.stride);
        U32.set(view, at.column >> 2);
        X.anim_apply(at.column, vc.stride, at.mask, n, at.players, at.ids, 1, at.table);
        view.set(U32.subarray(at.column >> 2, (at.column >> 2) + view.length));
      });
    },
  });
}

const { frame: X } = await import("./frame-wasm.ts");
let U32 = new Uint32Array(X.memory.buffer);
let I32 = new Int32Array(X.memory.buffer);
let F32 = new Float32Array(X.memory.buffer);
const views = () => {
  if (U32.buffer === X.memory.buffer) return;
  U32 = new Uint32Array(X.memory.buffer);
  I32 = new Int32Array(X.memory.buffer);
  F32 = new Float32Array(X.memory.buffer);
};
const scratch = { players: X.alloc(1024), ids: X.alloc(1024), table: X.alloc(48 * 4096), mask: X.alloc(1024), column: X.alloc(256 * 512) };
views();
function scratchFor(_n: number, _words: number) {
  return scratch;
}
const uploaded = new Map<Component, WeakMap<AnimationClip, number>>();
/** The clip's Channels of `c` in WASM memory. */
function clipAt(c: Component, clip: Optional<AnimationClip>, handle: number): number {
  if (!clip || handle === 0) return 0;
  let by = uploaded.get(c);
  if (!by) uploaded.set(c, (by = new WeakMap()));
  let at = by.get(clip);
  if (at !== undefined) return at;
  const chs = clip.channels.filter((ch) => ch.component === c.id);
  const floats = chs.reduce((n, ch) => n + ch.times.length + ch.values.length, 0);
  const ch = X.alloc(chs.length * 32);
  const data = X.alloc(floats * 4);
  at = X.alloc(20) as number;
  views();
  let f = 0;
  chs.forEach((k, i) => {
    const o = (ch >> 2) + i * 8;
    U32[o] = k.target;
    I32[o + 1] = k.times.length;
    I32[o + 2] = k.stride;
    I32[o + 3] = (c.layout.offsets[k.field] as number) / 4 + k.start;
    I32[o + 4] = (k.rotation ? 1 : 0) | (k.interpolation === "step" ? 2 : 0) | (k.interpolation === "cubicSpline" ? 4 : 0);
    I32[o + 5] = f;
    F32.set(k.times, (data >> 2) + f);
    f += k.times.length;
    I32[o + 6] = f;
    F32.set(k.values, (data >> 2) + f);
    f += k.values.length;
    I32[o + 7] = 0;
  });
  I32[at >> 2] = chs.length;
  I32[(at >> 2) + 1] = ch;
  I32[(at >> 2) + 2] = data;
  X.clip_index(at);
  views();
  by.set(clip, at);
  return at;
}

""" + s[b:]
write("wasm", p, s)
g = open(f"{H}wt-wasm/packages/importers/src/geometry-wasm.ts").read()
write("wasm", "core/src/frame-wasm.ts", g.replace("geometry", "frame"))
os.system(f"cp {H}wasm/frame.wasm {H}wt-wasm/packages/core/src/")
