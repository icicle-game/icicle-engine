// Kernels over the Pages, which are in this module's memory. They keep nothing of their own: the
// tables they read are what world.ts writes at HEADER, so any thread may run them on its own Slice.
#include <stdint.h>

using u32 = uint32_t;
using i32 = int32_t;
using f32 = float;
using f64 = double;

struct Location {
  u32 generation, archetype, chunk, row, first, last, prev, next;
};
// Byte offsets within a Chunk of columns and of their change ticks; 0 for one the Archetype lacks.
struct Archetype {
  u32 transform, global, transformTick, globalTick, childOfTick, pad[3];
};
struct Header {
  Location **locations;
  u32 shift, mask;
  u32 *chunks;  // the address of each Chunk
  Archetype *archetypes;
  u32 masks[4];  // rotation.w and scale are stored XORed with these
};
static Header &header() { return *reinterpret_cast<Header *>(1024); }

struct Visit {
  u32 link;
  const f32 *parent;
  u32 dirty;
};

static inline f64 masked(f32 v, u32 mask) {
  return __builtin_bit_cast(f32, __builtin_bit_cast(u32, v) ^ mask);
}

struct Local {
  f64 b0, b1, b2, b3, b4, b5, b6, b7, b8, b9, b10, b11;
};

static inline Local localOf(const f32 *t, const u32 *m) {
  const f64 x = t[4], y = t[5], z = t[6], w = masked(t[7], m[0]);
  const f64 sx = masked(t[8], m[1]), sy = masked(t[9], m[2]), sz = masked(t[10], m[3]);
  return {(1 - 2 * (y * y + z * z)) * sx, 2 * (x * y - w * z) * sy, 2 * (x * z + w * y) * sz, t[0],
          2 * (x * y + w * z) * sx, (1 - 2 * (x * x + z * z)) * sy, 2 * (y * z - w * x) * sz, t[1],
          2 * (x * z - w * y) * sx, 2 * (y * z + w * x) * sy, (1 - 2 * (x * x + y * y)) * sz, t[2]};
}

static inline void placeRoot(const f32 *t, f32 *out, const u32 *m) {
  const Local l = localOf(t, m);
  out[0] = l.b0, out[1] = l.b1, out[2] = l.b2, out[3] = l.b3;
  out[4] = l.b4, out[5] = l.b5, out[6] = l.b6, out[7] = l.b7;
  out[8] = l.b8, out[9] = l.b9, out[10] = l.b10, out[11] = l.b11;
}

static inline void placeChild(const f32 *p, const f32 *t, f32 *out, const u32 *m) {
  const Local l = localOf(t, m);
  for (int r = 0; r < 12; r += 4) {
    const f64 a0 = p[r], a1 = p[r + 1], a2 = p[r + 2], a3 = p[r + 3];
    out[r] = a0 * l.b0 + a1 * l.b4 + a2 * l.b8;
    out[r + 1] = a0 * l.b1 + a1 * l.b5 + a2 * l.b9;
    out[r + 2] = a0 * l.b2 + a1 * l.b6 + a2 * l.b10;
    out[r + 3] = a0 * l.b3 + a1 * l.b7 + a2 * l.b11 + a3;
  }
}

static inline bool changed(u32 chunk, u32 tickAt, u32 ran, u32 lastRun) {
  return !ran || (i32)(*reinterpret_cast<u32 *>(chunk + tickAt) - lastRun) > 0;
}

extern "C" {

// Places rows [from, to) of a Chunk of roots, if dirty, and the dirty nodes below them, marking what
// it wrote with `tick`. Returns how many nodes below it placed, or -1 when `stack` is too short: then
// it may be called again with a longer one.
[[clang::export_name("propagate")]] i32 propagate(u32 chunk, u32 archetype, u32 from, u32 to, u32 dirty, u32 tick, u32 movedRan,
              u32 movedLast, u32 reparentedRan, u32 reparentedLast, Visit *stack, u32 depthMax) {
  const Header h = header();
  const Archetype &own = h.archetypes[archetype];
  const f64 *entities = reinterpret_cast<f64 *>(chunk);
  const f32 *ts = reinterpret_cast<f32 *>(chunk + own.transform);
  f32 *gs = reinterpret_cast<f32 *>(chunk + own.global);
  if (dirty)
    for (u32 i = from; i < to; i++) placeRoot(ts + i * 12, gs + i * 12, h.masks);
  i32 placed = 0;
  for (u32 i = from; i < to; i++) {
    const u32 index = (u32)(uint64_t)entities[i];
    u32 link = h.locations[index >> h.shift][index & h.mask].first;
    const f32 *parent = gs + i * 12;
    u32 below = dirty, depth = 0;
    for (;;) {
      if (link == 0) {
        if (depth == 0) break;
        const Visit &v = stack[--depth];
        link = v.link, parent = v.parent, below = v.dirty;
      }
      const Location &at = h.locations[(link - 1) >> h.shift][(link - 1) & h.mask];
      const Archetype &a = h.archetypes[at.archetype];
      u32 first = 0, moved = below;
      f32 *g = 0;
      if (a.transform && a.global) {
        const u32 c = h.chunks[at.chunk];
        if (!moved && a.childOfTick)
          moved = changed(c, a.transformTick, movedRan, movedLast) ||
                  changed(c, a.childOfTick, reparentedRan, reparentedLast);
        g = reinterpret_cast<f32 *>(c + a.global) + at.row * 12;
        if (moved) {
          placeChild(parent, reinterpret_cast<f32 *>(c + a.transform) + at.row * 12, g, h.masks);
          u32 &mark = *reinterpret_cast<u32 *>(c + a.globalTick);
          if (mark != tick) mark = tick;
          placed++;
        }
        first = at.first;
      }
      const u32 next = at.next;
      if (first) {
        if (next) {
          if (depth == depthMax) return -1;
          stack[depth++] = {next, parent, below};
        }
        link = first, parent = g, below = moved;
      } else
        link = next;
    }
  }
  return placed;
}
}
