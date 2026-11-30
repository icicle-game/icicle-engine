# TS fix of animation apply: columns and one scratch, no Map/array/cursor per target. (run by mk-variants.py when ANIM is set)
p = "core/src/animation.ts"
s = read(p)
a = s.index("/** The System that writes the sampled, blended Channels")
b = s.index("/** Each Entity under `root`, depth first. */")
fast = """const firstOf = new WeakMap<AnimationClip, Map<number, number>>();
function firstChannels(clip: AnimationClip): Map<number, number> {
  let m = firstOf.get(clip);
  if (!m) {
    m = new Map();
    for (let i = clip.channels.length - 1; i >= 0; i--) m.set((clip.channels[i] as Channel).target, i);
    firstOf.set(clip, m);
  }
  return m;
}
const keyOf = new WeakMap<Channel, { k: number }>();
const value4 = new Float64Array(128 * 3);

/** `sample` into `value4`, its keyframe search starting from where the last one ended. */
function sampleInto(ch: Channel, t: number): void {
  const { times, values, stride } = ch;
  const last = times.length - 1;
  const cubic = ch.interpolation === "cubicSpline";
  let memo = keyOf.get(ch);
  if (!memo) keyOf.set(ch, (memo = { k: 0 }));
  let k = memo.k;
  if (!((times[k] as number) <= t && (k === last || (times[k + 1] as number) > t))) {
    let hi = last;
    k = 0;
    while (k < hi) {
      const mid = (k + hi + 1) >>> 1;
      if ((times[mid] as number) <= t) k = mid;
      else hi = mid - 1;
    }
    memo.k = k;
  }
  const base = (cubic ? 3 * k + 1 : k) * stride;
  if (k === last || t <= (times[0] as number) || ch.interpolation === "step") {
    for (let e = 0; e < stride; e++) value4[e] = values[base + e] as number;
    return;
  }
  const t0 = times[k] as number;
  const gap = (times[k + 1] as number) - t0;
  const u = (t - t0) / gap;
  if (cubic) {
    const u2 = u * u;
    const u3 = u * u * u;
    const h00 = 2 * u3 - 3 * u2 + 1;
    const h10 = u3 - 2 * u2 + u;
    const h01 = 3 * u2 - 2 * u3;
    const h11 = u3 - u2;
    for (let e = 0; e < stride; e++) {
      value4[e] =
        h00 * (values[base + e] as number) +
        h10 * gap * (values[base + stride + e] as number) +
        h01 * (values[base + 3 * stride + e] as number) +
        h11 * gap * (values[base + 2 * stride + e] as number);
    }
    if (ch.rotation) normalizeScratch(value4, 0);
    return;
  }
  const next = base + stride;
  if (ch.rotation) {
    let d = 0;
    for (let e = 0; e < 4; e++) d += (values[base + e] as number) * (values[next + e] as number);
    const sign = d < 0 ? -1 : 1;
    d = Math.abs(d);
    let wa = 1 - u;
    let wb = u;
    if (d < 0.9995) {
      const theta = Math.acos(d);
      wa = Math.sin(wa * theta) / Math.sin(theta);
      wb = Math.sin(wb * theta) / Math.sin(theta);
    }
    for (let e = 0; e < 4; e++)
      value4[e] = wa * (values[base + e] as number) + sign * wb * (values[next + e] as number);
    normalizeScratch(value4, 0);
    return;
  }
  for (let e = 0; e < stride; e++) {
    const v0 = values[base + e] as number;
    value4[e] = v0 + ((values[next + e] as number) - v0) * u;
  }
}

function normalizeScratch(q: Float64Array, at: number): void {
  const n = Math.hypot(q[at] as number, q[at + 1] as number, q[at + 2] as number, q[at + 3] as number);
  for (let e = 0; e < 4; e++) q[at + e] = (q[at + e] as number) / n;
}

/** The System that writes the sampled, blended Channels into one Component's fields. */
function applySystem(c: Component): PlacedSystem {
  const words = c.layout.size / 4;
  const sum = new Float64Array(words);
  const total = new Float64Array(words);
  const rotation = new Uint8Array(words);
  // A column holds each default as zero words: what its bits are XORed with.
  const zero = { f32: new Float32Array(words), u32: new Uint32Array(words), i32: new Int32Array(words) };
  const mask = new Uint32Array(words);
  const maskF = new Float32Array(mask.buffer);
  for (const [name, f] of Object.entries(c.fields)) {
    const v = f.read(zero, (c.layout.offsets[name] as number) / 4);
    const start = (c.layout.offsets[name] as number) / 4;
    if (typeof v === "number") maskF[start] = v;
    else if (Array.isArray(v)) v.forEach((x, i) => { if (typeof x === "number") maskF[start + i] = x; });
  }
  return defineSystem({
    id: `icicle.animation.apply.${c.id}`,
    on: PostUpdate,
    in: [AnimationSet],
    after: [advance],
    edit: "skip",
    params: {
      targets: parallelQuery([read(AnimationTarget), write(c)]),
      players: query([read(AnimationPlayer)]),
      data: assetData(AnimationClipKind),
    },
    run({ targets, players, data }) {
      let last = -1;
      let playing = false;
      const clips: AnimationClip[] = [];
      const firsts: Map<number, number>[] = [];
      const times: number[] = [];
      const weights: number[] = [];
      let used = 0;
      targets.forEachChunk((chunk, from, to) => {
        const tc = chunk.column(AnimationTarget) as Column;
        const vc = chunk.column(c) as Column;
        const { f32, u32, stride, at } = vc;
        for (let row = from; row < to; row++) {
          const tb = row * tc.stride;
          const player = AnimationTarget.fields.player.read(tc, tb + (tc.at.player as number)) as Entity;
          if (player !== last) {
            last = player;
            used = 0;
            const p = players.get(player)?.[0];
            playing = p !== undefined;
            if (p) {
              const { clip: handles, weight, time } = p;
              for (let s = 0; s < handles.length; s++) {
                const h = handles[s] as number;
                const clip = h === 0 || !((weight[s] as number) > 0) ? undefined : data.get(h);
                if (!clip) continue;
                clips[used] = clip;
                firsts[used] = firstChannels(clip);
                times[used] = time[s] as number;
                weights[used++] = weight[s] as number;
              }
            }
          }
          if (!playing) continue;
          const id = tc.u32[tb + (tc.at.id as number)] as number;
          let lo = words;
          let hi = 0;
          for (let s = 0; s < used; s++) {
            const { channels } = clips[s] as AnimationClip;
            const w = weights[s] as number;
            for (let i = (firsts[s] as Map<number, number>).get(id) ?? channels.length; channels[i]?.target === id; i++) {
              const ch = channels[i] as Channel;
              if (ch.component !== c.id) continue;
              sampleInto(ch, times[s] as number);
              const base = (at[ch.field] as number) + ch.start;
              if (hi === 0 && lo === words) {
                sum.fill(0);
                total.fill(0);
                rotation.fill(0);
              }
              let sign = 1;
              if (ch.rotation) {
                let dot = 0;
                for (let e = 0; e < 4; e++) dot += (value4[e] as number) * (sum[base + e] as number);
                if (dot < 0) sign = -1;
                rotation[base] = 1;
              }
              for (let e = 0; e < ch.stride; e++) {
                sum[base + e] = (sum[base + e] as number) + sign * w * (value4[e] as number);
                total[base + e] = (total[base + e] as number) + w;
              }
              if (base < lo) lo = base;
              if (base + ch.stride > hi) hi = base + ch.stride;
            }
          }
          const vb = row * stride;
          for (let k = lo; k < hi; k++) {
            if (total[k] === 0) continue;
            sum[k] = (sum[k] as number) / (total[k] as number);
            if (rotation[k] === 1) {
              for (let e = 1; e < 4; e++) sum[k + e] = (sum[k + e] as number) / (total[k + e] as number);
              normalizeScratch(sum, k);
              for (let e = 0; e < 4; e++) {
                f32[vb + k + e] = sum[k + e] as number;
                u32[vb + k + e] = (u32[vb + k + e] as number) ^ (mask[k + e] as number);
              }
              k += 3;
            } else {
              f32[vb + k] = sum[k] as number;
              u32[vb + k] = (u32[vb + k] as number) ^ (mask[k] as number);
            }
          }
        }
      });
    },
  });
}

"""
s = s[:a] + fast + s[b:]
s = s.replace('import type { World } from "./world.ts";', 'import type { Column, World } from "./world.ts";')
write("ts", p, s)
