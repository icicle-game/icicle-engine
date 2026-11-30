// Prototype: per-frame kernels: clip sampling and blending, GlobalTransforms of flat Chunks, FNV-1a 64.
#include <math.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <wasm_simd128.h>

#define EXPORT(n) __attribute__((export_name(#n))) extern "C"
typedef double f64;

EXPORT(alloc) void *alloc(size_t n) { return malloc(n); }
EXPORT(release) void release(void *p) { free(p); }

// ---------------------------------------------------------------- clips
/** One Channel of a clip for the Component being applied. */
struct Channel {
  uint32_t target;
  int32_t keys, stride, base, flags;  // base: first word in the row; flags: 1 rotation, 2 step, 4 cubic
  int32_t times, values;              // into the clip's floats
  int32_t memo;
};
struct Clip {
  int32_t channels;
  Channel *ch;
  float *data;
  uint32_t mask;
  int32_t *slots;  // first Channel of a target, by hash; -1 none
};

static inline uint32_t mix(uint32_t h) {
  h *= 2654435761u;
  return h ^ h >> 15;
}
EXPORT(clip_index) void clip_index(Clip *c) {
  uint32_t cap = 8;
  while (cap < (uint32_t)c->channels * 2) cap *= 2;
  c->mask = cap - 1;
  c->slots = (int32_t *)malloc(cap * 4);
  memset(c->slots, 0xff, cap * 4);
  for (int i = 0; i < c->channels; i++) {
    if (i > 0 && c->ch[i - 1].target == c->ch[i].target) continue;
    uint32_t s = mix(c->ch[i].target) & c->mask;
    while (c->slots[s] >= 0) s = (s + 1) & c->mask;
    c->slots[s] = i;
  }
}

static inline f64 hypot4(f64 a, f64 b, f64 c, f64 d) {
  a = fabs(a); b = fabs(b); c = fabs(c); d = fabs(d);
  f64 m = a > b ? a : b;
  if (c > m) m = c;
  if (d > m) m = d;
  if (m == 0) return 0;
  f64 sum = 0, comp = 0, v[4] = {a, b, c, d};
  for (int i = 0; i < 4; i++) {
    f64 n = v[i] / m, s = n * n - comp, p = sum + s;
    comp = (p - sum) - s;
    sum = p;
  }
  return sqrt(sum) * m;
}
static inline void norm4(f64 *q) {
  f64 n = hypot4(q[0], q[1], q[2], q[3]);
  for (int e = 0; e < 4; e++) q[e] /= n;
}

static inline void sample(Channel &c, const float *data, f64 t, f64 *out) {
  const float *times = data + c.times, *values = data + c.values;
  const int last = c.keys - 1, stride = c.stride;
  const bool cubic = c.flags & 4;
  int k = c.memo;
  if (!(times[k] <= t && (k == last || times[k + 1] > t))) {
    int hi = last;
    k = 0;
    while (k < hi) {
      int mid = (k + hi + 1) >> 1;
      if (times[mid] <= t) k = mid;
      else hi = mid - 1;
    }
    c.memo = k;
  }
  const float *v = values + (cubic ? 3 * k + 1 : k) * stride;
  if (k == last || t <= times[0] || (c.flags & 2)) {
    for (int e = 0; e < stride; e++) out[e] = v[e];
    return;
  }
  f64 gap = (f64)times[k + 1] - times[k], u = (t - times[k]) / gap;
  if (cubic) {
    f64 u2 = u * u, u3 = u * u * u, h00 = 2 * u3 - 3 * u2 + 1, h10 = u3 - 2 * u2 + u, h01 = 3 * u2 - 2 * u3, h11 = u3 - u2;
    for (int e = 0; e < stride; e++)
      out[e] = h00 * v[e] + h10 * gap * v[stride + e] + h01 * v[3 * stride + e] + h11 * gap * v[2 * stride + e];
    if (c.flags & 1) norm4(out);
    return;
  }
  const float *n = v + stride;
  if (c.flags & 1) {
    f64 d = 0;
    for (int e = 0; e < 4; e++) d += (f64)v[e] * n[e];
    f64 sign = d < 0 ? -1 : 1, wa = 1 - u, wb = u;
    d = fabs(d);
    if (d < 0.9995) {
      f64 theta = acos(d), s = sin(theta);
      wa = sin(wa * theta) / s;
      wb = sin(wb * theta) / s;
    }
    for (int e = 0; e < 4; e++) out[e] = wa * v[e] + sign * wb * n[e];
    norm4(out);
    return;
  }
  for (int e = 0; e < stride; e++) out[e] = v[e] + ((f64)n[e] - v[e]) * u;
}

/** A player's slots: clip pointers (0 none), times and weights. */
struct Player {
  Clip *clip[4];
  float time[4], weight[4];
};

/** Applies clips to `rows` rows of a column: players[r] indexes the player table (-1 none), ids are the targets. */
EXPORT(anim_apply)
void anim_apply(float *column, int strideWords, const uint32_t *defaults, int rows, const int32_t *players, const uint32_t *ids, int idStride, const Player *table) {
  f64 sum[128], total[128], val[384];
  uint8_t rot[128];
  for (int r = 0; r < rows; r++) {
    if (players[r] < 0) continue;
    const Player &p = table[players[r]];
    const uint32_t id = ids[r * idStride];
    int lo = strideWords, hi = 0;
    for (int s = 0; s < 4; s++) {
      Clip *c = p.clip[s];
      if (!c || !(p.weight[s] > 0)) continue;
      f64 w = p.weight[s];
      int i = -1;
      for (uint32_t h = mix(id) & c->mask;; h = (h + 1) & c->mask) {
        i = c->slots[h];
        if (i < 0 || c->ch[i].target == id) break;
      }
      if (i < 0) continue;
      for (; i < c->channels && c->ch[i].target == id; i++) {
        Channel &ch = c->ch[i];
        sample(ch, c->data, p.time[s], val);
        if (hi == 0) {
          memset(sum, 0, sizeof(f64) * strideWords);
          memset(total, 0, sizeof(f64) * strideWords);
          memset(rot, 0, strideWords);
        }
        f64 sign = 1;
        const int b = ch.base;
        if (ch.flags & 1) {
          f64 dot = 0;
          for (int e = 0; e < 4; e++) dot += val[e] * sum[b + e];
          if (dot < 0) sign = -1;
          rot[b] = 1;
        }
        for (int e = 0; e < ch.stride; e++) {
          sum[b + e] += sign * w * val[e];
          total[b + e] += w;
        }
        if (b < lo) lo = b;
        if (b + ch.stride > hi) hi = b + ch.stride;
      }
    }
    float *row = column + r * strideWords;
    for (int k = lo; k < hi; k++) {
      if (total[k] == 0) continue;
      int n = rot[k] ? 4 : 1;
      for (int e = 0; e < n; e++) sum[k + e] /= total[k + e];
      if (n == 4) norm4(sum + k);
      for (int e = 0; e < n; e++) {
        float f = (float)sum[k + e];
        uint32_t u;
        memcpy(&u, &f, 4);
        u ^= defaults[k + e];
        memcpy(row + k + e, &u, 4);
      }
      k += n - 1;
    }
  }
}

// ---------------------------------------------------------------- GlobalTransforms of root rows
/** Writes rows [0, n) of GlobalTransform (12 words each) from Transform (12 words each, XORed with the defaults). */
EXPORT(local_matrices) void local_matrices(const uint32_t *t, float *g, int n) {
  const uint32_t one = 0x3f800000;
  for (int i = 0; i < n; i++, t += 12, g += 12) {
    uint32_t b[3] = {t[8] ^ one, t[9] ^ one, t[10] ^ one}, wb = t[7] ^ one;
    float q[4], s[3], tr[3];
    memcpy(tr, t, 12);
    memcpy(q, t + 4, 12);
    memcpy(q + 3, &wb, 4);
    memcpy(s, b, 12);
    const f64 x = q[0], y = q[1], z = q[2], w = q[3], sx = s[0], sy = s[1], sz = s[2];
    g[0] = (1 - 2 * (y * y + z * z)) * sx;
    g[1] = 2 * (x * y - w * z) * sy;
    g[2] = 2 * (x * z + w * y) * sz;
    g[3] = tr[0];
    g[4] = 2 * (x * y + w * z) * sx;
    g[5] = (1 - 2 * (x * x + z * z)) * sy;
    g[6] = 2 * (y * z - w * x) * sz;
    g[7] = tr[1];
    g[8] = 2 * (x * z - w * y) * sx;
    g[9] = 2 * (y * z + w * x) * sy;
    g[10] = (1 - 2 * (x * x + y * y)) * sz;
    g[11] = tr[2];
  }
}

// ---------------------------------------------------------------- FNV-1a 64
static uint64_t state;
EXPORT(fnv_reset) void fnv_reset() { state = 0xcbf29ce484222325ull; }
EXPORT(fnv_bytes) void fnv_bytes(const uint8_t *p, int n) {
  uint64_t h = state;
  for (int i = 0; i < n; i++) h = (h ^ p[i]) * 0x100000001b3ull;
  state = h;
}
EXPORT(fnv_low) uint32_t fnv_low() { return (uint32_t)state; }
EXPORT(fnv_high) uint32_t fnv_high() { return (uint32_t)(state >> 32); }
