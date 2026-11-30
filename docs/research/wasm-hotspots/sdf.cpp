// Prototype: bakeMeshSdf. Doubles throughout, so the arithmetic is the TypeScript one's.
#include <initializer_list>
#include <math.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <wasm_simd128.h>

#define EXPORT(n) __attribute__((export_name(#n))) extern "C"

EXPORT(alloc) void *alloc(size_t n) { return malloc(n); }
EXPORT(release) void release(void *p) { free(p); }

namespace {
using f64 = double;
inline f64 clampd(f64 v, f64 lo, f64 hi) { return v < lo ? lo : v > hi ? hi : v; }
inline f64 max0(f64 a, f64 b) { return a > b ? a : b; }
inline f64 min0(f64 a, f64 b) { return a < b ? a : b; }
/** ECMAScript Math.round. */
inline f64 jsround(f64 v) {
  f64 f = floor(v);
  return v - f >= 0.5 ? f + 1 : f;
}
/** V8's Math.hypot: scaled Kahan summation. */
inline f64 hypot3(f64 a, f64 b, f64 c) {
  a = fabs(a); b = fabs(b); c = fabs(c);
  f64 m = max0(a, max0(b, c));
  if (m == 0) return 0;
  f64 sum = 0, comp = 0;
  for (f64 v : {a, b, c}) {
    f64 n = v / m;
    f64 s = n * n - comp;
    f64 p = sum + s;
    comp = (p - sum) - s;
    sum = p;
  }
  return sqrt(sum) * m;
}
inline uint32_t uv8(f64 v) {
  if (!isfinite(v)) return 0;
  f64 r = v - trunc(v) + 1, w = v >= 0 && v <= 1 ? v : r - trunc(r);
  return (uint32_t)jsround(clampd(w, 0, 1) * 255) & 0xff;
}
inline uint32_t pack(f64 d, f64 maxDist, f64 u, f64 v) {
  f64 n = maxDist > 0 ? clampd(d / maxDist, -1, 1) : 0;
  return ((uint32_t)(int32_t)jsround(n * 32767) & 0xffff) | (uv8(u) << 16) | (uv8(v) << 24);
}

struct Node {
  float mn[3], mx[3];
  int32_t left, right, start, count;
};
struct Hit {
  f64 distSq, qx, qy, qz, w0, w1, w2;
  int32_t tri, feature;
};
struct Bake {
  int count = 0;
  float *verts, *uvs, *normals, *aabb, *centroid;
  uint32_t *weld, *edges, *order;
  Node *nodes;
  int nodeCount = 0;

  int build(int start, int count) {
    Node n;
    float cmn[3], cmx[3];
    for (int k = 0; k < 3; k++) {
      n.mn[k] = cmn[k] = INFINITY;
      n.mx[k] = cmx[k] = -INFINITY;
    }
    for (int i = start; i < start + count; i++) {
      const float *b = aabb + order[i] * 6, *c = centroid + order[i] * 3;
      for (int k = 0; k < 3; k++) {
        if (b[k] < n.mn[k]) n.mn[k] = b[k];
        if (b[3 + k] > n.mx[k]) n.mx[k] = b[3 + k];
        if (c[k] < cmn[k]) cmn[k] = c[k];
        if (c[k] > cmx[k]) cmx[k] = c[k];
      }
    }
    int at = nodeCount++;
    n.left = n.right = -1;
    n.start = start;
    n.count = count;
    if (count <= 4) {
      nodes[at] = n;
      return at;
    }
    f64 ex = (f64)cmx[0] - cmn[0], ey = (f64)cmx[1] - cmn[1], ez = (f64)cmx[2] - cmn[2];
    int axis = ex >= ey && ex >= ez ? 0 : ey >= ez ? 1 : 2;
    f64 mid = 0.5 * ((f64)cmn[axis] + cmx[axis]);
    int i = start, j = start + count - 1;
    while (i <= j) {
      if (centroid[order[i] * 3 + axis] < mid) i++;
      else {
        uint32_t t = order[i];
        order[i] = order[j];
        order[j] = t;
        j--;
      }
    }
    int leftCount = i - start;
    if (leftCount == 0 || leftCount == count) {
      sort(order + start, count, axis);
      leftCount = count >> 1;
    }
    int left = build(start, leftCount);
    int right = build(start + leftCount, count - leftCount);
    n.left = left;
    n.right = right;
    n.start = n.count = 0;
    nodes[at] = n;
    return at;
  }
  bool less(uint32_t a, uint32_t b, int axis) const {
    f64 d = (f64)centroid[a * 3 + axis] - centroid[b * 3 + axis];
    return d != 0 ? d < 0 : a < b;
  }
  void sort(uint32_t *v, int n, int axis) {  // heap sort: total order, so any sort agrees
    for (int s = n / 2 - 1; s >= 0; s--) sift(v, s, n, axis);
    for (int e = n - 1; e > 0; e--) {
      uint32_t t = v[0];
      v[0] = v[e];
      v[e] = t;
      sift(v, 0, e, axis);
    }
  }
  void sift(uint32_t *v, int s, int n, int axis) {
    for (;;) {
      int c = 2 * s + 1;
      if (c >= n) return;
      if (c + 1 < n && less(v[c], v[c + 1], axis)) c++;
      if (!less(v[s], v[c], axis)) return;
      uint32_t t = v[s];
      v[s] = v[c];
      v[c] = t;
      s = c;
    }
  }

  inline void closest(f64 px, f64 py, f64 pz, int t, Hit &out) const {
    const float *o = verts + t * 9;
    const f64 ax = o[0], ay = o[1], az = o[2], bx = o[3], by = o[4], bz = o[5], cx = o[6], cy = o[7], cz = o[8];
    const f64 abx = bx - ax, aby = by - ay, abz = bz - az, acx = cx - ax, acy = cy - ay, acz = cz - az;
    const f64 apx = px - ax, apy = py - ay, apz = pz - az;
    const f64 d1 = abx * apx + aby * apy + abz * apz, d2 = acx * apx + acy * apy + acz * apz;
    f64 qx, qy, qz, w0, w1, w2;
    int f;
    const f64 bpx = px - bx, bpy = py - by, bpz = pz - bz;
    const f64 d3 = abx * bpx + aby * bpy + abz * bpz, d4 = acx * bpx + acy * bpy + acz * bpz;
    const f64 cpx = px - cx, cpy = py - cy, cpz = pz - cz;
    const f64 d5 = abx * cpx + aby * cpy + abz * cpz, d6 = acx * cpx + acy * cpy + acz * cpz;
    if (d1 <= 0 && d2 <= 0) {
      qx = ax; qy = ay; qz = az; w0 = 1; w1 = w2 = 0; f = 4;
    } else if (d3 >= 0 && d4 <= d3) {
      qx = bx; qy = by; qz = bz; w0 = 0; w1 = 1; w2 = 0; f = 5;
    } else {
      const f64 vc = d1 * d4 - d3 * d2;
      if (vc <= 0 && d1 >= 0 && d3 <= 0) {
        const f64 v = d1 / (d1 - d3);
        qx = ax + v * abx; qy = ay + v * aby; qz = az + v * abz; w0 = 1 - v; w1 = v; w2 = 0; f = 1;
      } else if (d6 >= 0 && d5 <= d6) {
        qx = cx; qy = cy; qz = cz; w0 = 0; w1 = 0; w2 = 1; f = 6;
      } else {
        const f64 vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) {
          const f64 w = d2 / (d2 - d6);
          qx = ax + w * acx; qy = ay + w * acy; qz = az + w * acz; w0 = 1 - w; w1 = 0; w2 = w; f = 3;
        } else {
          const f64 va = d3 * d6 - d5 * d4;
          if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) {
            const f64 w = (d4 - d3) / (d4 - d3 + (d5 - d6));
            qx = bx + w * (cx - bx); qy = by + w * (cy - by); qz = bz + w * (cz - bz); w0 = 0; w1 = 1 - w; w2 = w; f = 2;
          } else {
            const f64 denom = 1 / (va + vb + vc), v = vb * denom, w = vc * denom;
            qx = ax + abx * v + acx * w; qy = ay + aby * v + acy * w; qz = az + abz * v + acz * w;
            w0 = 1 - v - w; w1 = v; w2 = w; f = 0;
          }
        }
      }
    }
    const f64 dx = px - qx, dy = py - qy, dz = pz - qz, d = dx * dx + dy * dy + dz * dz;
    if (d < out.distSq || (d == out.distSq && t < out.tri)) out = {d, qx, qy, qz, w0, w1, w2, t, f};
  }
  inline f64 boxSq(f64 px, f64 py, f64 pz, const Node &n) const {
    f64 dx = px < n.mn[0] ? n.mn[0] - px : px > n.mx[0] ? px - n.mx[0] : 0;
    f64 dy = py < n.mn[1] ? n.mn[1] - py : py > n.mx[1] ? py - n.mx[1] : 0;
    f64 dz = pz < n.mn[2] ? n.mn[2] - pz : pz > n.mx[2] ? pz - n.mx[2] : 0;
    return dx * dx + dy * dy + dz * dz;
  }
  /**
   * The winding number: the sum of 2 atan2(num, den), as the angle of the product of den + i num
   * and how often that product crossed the negative real axis. Two triangles at a time.
   */
  f64 winding(f64 px, f64 py, f64 pz) const {
    v128_t zr = wasm_f64x2_const_splat(1), zi = wasm_f64x2_const_splat(0), zero = zi;
    v128_t turns = wasm_i64x2_const_splat(0);
    const v128_t p[3] = {wasm_f64x2_splat(px), wasm_f64x2_splat(py), wasm_f64x2_splat(pz)};
    for (int t = 0; t < count; t += 2) {
      const float *o = verts + t * 9, *q = t + 1 < count ? o + 9 : nullptr;
      v128_t v[9];
      for (int k = 0; k < 9; k++) v[k] = wasm_f64x2_sub(wasm_f64x2_make(o[k], q ? q[k] : INFINITY), p[k % 3]);
      auto mul = [](v128_t a, v128_t b) { return wasm_f64x2_mul(a, b); };
      auto add = [](v128_t a, v128_t b) { return wasm_f64x2_add(a, b); };
      auto sub = [](v128_t a, v128_t b) { return wasm_f64x2_sub(a, b); };
      auto dot = [&](const v128_t *a, const v128_t *b) { return add(add(mul(a[0], b[0]), mul(a[1], b[1])), mul(a[2], b[2])); };
      const v128_t *A = v, *B = v + 3, *C = v + 6;
      v128_t la = wasm_f64x2_sqrt(dot(A, A)), lb = wasm_f64x2_sqrt(dot(B, B)), lc = wasm_f64x2_sqrt(dot(C, C));
      v128_t num = add(sub(mul(A[0], sub(mul(B[1], C[2]), mul(B[2], C[1]))), mul(A[1], sub(mul(B[0], C[2]), mul(B[2], C[0])))),
                       mul(A[2], sub(mul(B[0], C[1]), mul(B[1], C[0]))));
      v128_t den = add(add(add(mul(mul(la, lb), lc), mul(dot(A, B), lc)), mul(dot(B, C), la)), mul(dot(C, A), lb));
      // Scaled to unit length, so the product neither overflows nor vanishes.
      v128_t len = wasm_f64x2_sqrt(add(mul(num, num), mul(den, den)));
      v128_t ok = wasm_v128_and(wasm_f64x2_gt(len, wasm_f64x2_const_splat(1e-300)), wasm_f64x2_lt(len, wasm_f64x2_splat(INFINITY)));
      v128_t inv = wasm_f64x2_div(wasm_f64x2_const_splat(1), len);
      num = wasm_v128_and(mul(num, inv), ok);
      den = wasm_v128_bitselect(mul(den, inv), wasm_f64x2_const_splat(1), ok);
      v128_t nr = sub(mul(zr, den), mul(zi, num)), ni = add(mul(zr, num), mul(zi, den));
      v128_t was = wasm_f64x2_ge(zi, zero), is = wasm_f64x2_ge(ni, zero);
      v128_t up = wasm_v128_and(wasm_v128_andnot(was, is), wasm_f64x2_gt(num, zero));
      v128_t down = wasm_v128_and(wasm_v128_andnot(is, was), wasm_f64x2_lt(num, zero));
      turns = wasm_i64x2_add(wasm_i64x2_sub(turns, up), down);
      zr = nr;
      zi = ni;
    }
    f64 angle = 0;
    angle += atan2(wasm_f64x2_extract_lane(zi, 0), wasm_f64x2_extract_lane(zr, 0)) +
             2 * M_PI * wasm_i64x2_extract_lane(turns, 0);
    angle += atan2(wasm_f64x2_extract_lane(zi, 1), wasm_f64x2_extract_lane(zr, 1)) +
             2 * M_PI * wasm_i64x2_extract_lane(turns, 1);
    return 2 * angle / (4 * M_PI);
  }
};

/** Four children's boxes; a child is a wide node (>= 0) or ~leaf. */
struct Wide {
  v128_t mn[3], mx[3];
  int32_t child[4];
};
/** Four triangles' boxes and planes, a lower bound of the distance to each. */
struct Leaf {
  v128_t mn[3], mx[3], n[3], d;
  int32_t tri[4], count;
};
struct WideTree {
  Wide *w;
  Leaf *l;
  int wn = 0, ln = 0;
  const Bake *b;
  int leaf(const Node &n) {
    Leaf &f = l[ln];
    float mn[3][4], mx[3][4], nn[3][4], d[4];
    for (int i = 0; i < 4; i++) {
      int t = b->order[n.start + (i < n.count ? i : 0)];
      f.tri[i] = t;
      for (int k = 0; k < 3; k++) {
        mn[k][i] = i < n.count ? b->aabb[t * 6 + k] : INFINITY;
        mx[k][i] = i < n.count ? b->aabb[t * 6 + 3 + k] : INFINITY;
        nn[k][i] = b->normals[t * 3 + k];
      }
      const float *v = b->verts + t * 9;
      d[i] = (f64)nn[0][i] * v[0] + (f64)nn[1][i] * v[1] + (f64)nn[2][i] * v[2];
    }
    for (int k = 0; k < 3; k++) {
      f.mn[k] = wasm_v128_load(mn[k]);
      f.mx[k] = wasm_v128_load(mx[k]);
      f.n[k] = wasm_v128_load(nn[k]);
    }
    f.d = wasm_v128_load(d);
    f.count = n.count;
    return ~ln++;
  }
  int make(int at) {
    const Node &n = b->nodes[at];
    if (n.count > 0) return leaf(n);
    int kids[4], c = 0;
    for (int k : {n.left, n.right}) {
      const Node &m = b->nodes[k];
      if (m.count > 0) kids[c++] = k;
      else {
        kids[c++] = m.left;
        kids[c++] = m.right;
      }
    }
    int me = wn++;
    float mn[3][4], mx[3][4];
    int32_t child[4];
    for (int i = 0; i < 4; i++) {
      for (int k = 0; k < 3; k++) {
        mn[k][i] = i < c ? b->nodes[kids[i]].mn[k] : INFINITY;
        mx[k][i] = i < c ? b->nodes[kids[i]].mx[k] : INFINITY;
      }
      child[i] = i < c ? make(kids[i]) : 0;
    }
    for (int k = 0; k < 3; k++) {
      w[me].mn[k] = wasm_v128_load(mn[k]);
      w[me].mx[k] = wasm_v128_load(mx[k]);
    }
    memcpy(w[me].child, child, 16);
    return me;
  }
};
inline v128_t boxSq4(const v128_t *p, const v128_t *mn, const v128_t *mx) {
  v128_t z = wasm_f32x4_const_splat(0), s = z;
  for (int k = 0; k < 3; k++) {
    v128_t d = wasm_f32x4_pmax(wasm_f32x4_pmax(wasm_f32x4_sub(mn[k], p[k]), wasm_f32x4_sub(p[k], mx[k])), z);
    s = wasm_f32x4_add(s, wasm_f32x4_mul(d, d));
  }
  return s;
}

struct KeyMap {  // open addressing over up to 3 doubles; ids by first insertion
  f64 *keys;
  int32_t *slots;
  uint32_t mask;
  int count = 0;
  void init(int max) {
    uint32_t cap = 16;
    while (cap < (uint32_t)max * 2) cap *= 2;
    mask = cap - 1;
    slots = (int32_t *)malloc(cap * 4);
    memset(slots, 0xff, cap * 4);
    keys = (f64 *)malloc((size_t)max * 24);
  }
  int id(f64 a, f64 b, f64 c) {
    uint32_t h = (uint32_t)(int64_t)a * 73856093u ^ (uint32_t)(int64_t)b * 19349663u ^ (uint32_t)(int64_t)c * 83492791u;
    h ^= h >> 15;
    for (uint32_t s = h & mask;; s = (s + 1) & mask) {
      int32_t i = slots[s];
      if (i < 0) {
        slots[s] = count;
        f64 *k = keys + count * 3;
        k[0] = a; k[1] = b; k[2] = c;
        return count++;
      }
      f64 *k = keys + i * 3;
      if (k[0] == a && k[1] == b && k[2] == c) return i;
    }
  }
  void done() {
    free(keys);
    free(slots);
  }
};
}  // namespace

/**
 * `resolution` < 0 is "auto". `head` gets min, max (6 f64), maxDist, then as i32 dims and flags.
 * Returns the voxels (dims product u32s), to release; null when there is no triangle.
 */
EXPORT(sdf_bake)
uint32_t *sdf_bake(const float *positions, const uint32_t *indices, int indexCount, const float *uvs, int uvCount,
                   int resolution, f64 *head) {
  f64 mn[3] = {INFINITY, INFINITY, INFINITY}, mx[3] = {-INFINITY, -INFINITY, -INFINITY};
  for (int i = 0; i < indexCount; i++)
    for (int k = 0; k < 3; k++) {
      f64 v = positions[indices[i] * 3 + k];
      if (v < mn[k]) mn[k] = v;
      if (v > mx[k]) mx[k] = v;
    }
  if (!isfinite(mn[0])) return nullptr;
  f64 ex = mx[0] - mn[0], ey = mx[1] - mn[1], ez = mx[2] - mn[2];
  f64 maxExt = max0(max0(ex, ey), max0(ez, 1e-4)), minExt = min0(ex, min0(ey, ez));
  f64 targetRes = resolution < 0 ? clampd(jsround(maxExt / 0.1), 16, 48) : clampd(resolution, 4, 64);
  f64 weldScale = 1e5 / maxExt;
  int raw = indexCount / 3;
  Bake b;
  b.verts = (float *)malloc(raw * 36);
  b.uvs = (float *)calloc(raw * 6, 4);
  b.normals = (float *)malloc(raw * 12);
  b.aabb = (float *)malloc(raw * 24);
  b.centroid = (float *)malloc(raw * 12);
  b.weld = (uint32_t *)malloc(raw * 12);
  b.edges = (uint32_t *)malloc(raw * 12);
  KeyMap welds, edges;
  welds.init(raw * 3);
  edges.init(raw * 3);
  f64 *vn = (f64 *)calloc(raw * 9, 8), *en = (f64 *)calloc(raw * 9, 8);
  int32_t *ec = (int32_t *)calloc(raw * 3, 4);
  for (int t = 0; t < raw; t++) {
    uint32_t i0 = indices[t * 3], i1 = indices[t * 3 + 1], i2 = indices[t * 3 + 2];
    const float *pa = positions + i0 * 3, *pb = positions + i1 * 3, *pc = positions + i2 * 3;
    f64 ax = pa[0], ay = pa[1], az = pa[2], bx = pb[0], by = pb[1], bz = pb[2], cx = pc[0], cy = pc[1], cz = pc[2];
    f64 abx = bx - ax, aby = by - ay, abz = bz - az, acx = cx - ax, acy = cy - ay, acz = cz - az;
    f64 nx = aby * acz - abz * acy, ny = abz * acx - abx * acz, nz = abx * acy - aby * acx;
    f64 len = hypot3(nx, ny, nz);
    if (len < 1e-12) continue;
    f64 fx = nx / len, fy = ny / len, fz = nz / len;
    int k = b.count++;
    float *v = b.verts + k * 9;
    memcpy(v, pa, 12);
    memcpy(v + 3, pb, 12);
    memcpy(v + 6, pc, 12);
    if (uvs && (int)i0 * 2 + 1 < uvCount && (int)i1 * 2 + 1 < uvCount && (int)i2 * 2 + 1 < uvCount) {
      memcpy(b.uvs + k * 6, uvs + i0 * 2, 8);
      memcpy(b.uvs + k * 6 + 2, uvs + i1 * 2, 8);
      memcpy(b.uvs + k * 6 + 4, uvs + i2 * 2, 8);
    }
    b.normals[k * 3] = fx;
    b.normals[k * 3 + 1] = fy;
    b.normals[k * 3 + 2] = fz;
    float *bb = b.aabb + k * 6;
    bb[0] = min0(ax, min0(bx, cx)); bb[1] = min0(ay, min0(by, cy)); bb[2] = min0(az, min0(bz, cz));
    bb[3] = max0(ax, max0(bx, cx)); bb[4] = max0(ay, max0(by, cy)); bb[5] = max0(az, max0(bz, cz));
    b.centroid[k * 3] = (ax + bx + cx) / 3;
    b.centroid[k * 3 + 1] = (ay + by + cy) / 3;
    b.centroid[k * 3 + 2] = (az + bz + cz) / 3;
    int w[3] = {welds.id(jsround(ax * weldScale), jsround(ay * weldScale), jsround(az * weldScale)),
                welds.id(jsround(bx * weldScale), jsround(by * weldScale), jsround(bz * weldScale)),
                welds.id(jsround(cx * weldScale), jsround(cy * weldScale), jsround(cz * weldScale))};
    f64 l01 = hypot3(abx, aby, abz), l02 = hypot3(acx, acy, acz);
    f64 bcx = cx - bx, bcy = cy - by, bcz = cz - bz, l12 = hypot3(bcx, bcy, bcz);
    f64 a0 = acos(clampd((abx * acx + aby * acy + abz * acz) / (l01 * l02), -1, 1));
    f64 a1 = acos(clampd((-abx * bcx - aby * bcy - abz * bcz) / (l01 * l12), -1, 1));
    f64 a2 = max0(0, 3.14159265358979323846 - a0 - a1);
    f64 ang[3] = {a0, a1, a2};
    for (int c = 0; c < 3; c++) {
      b.weld[k * 3 + c] = w[c];
      vn[w[c] * 3] += fx * ang[c];
      vn[w[c] * 3 + 1] += fy * ang[c];
      vn[w[c] * 3 + 2] += fz * ang[c];
    }
    for (int c = 0; c < 3; c++) {
      int u = w[c], x = w[(c + 1) % 3];
      int e = edges.id(u < x ? u : x, u < x ? x : u, 0);
      b.edges[k * 3 + c] = e;
      ec[e]++;
      en[e * 3] += fx;
      en[e * 3 + 1] += fy;
      en[e * 3 + 2] += fz;
    }
  }
  int edgeCount = edges.count, open = 0;
  for (int i = 0; i < edgeCount; i++) open += ec[i] == 1;
  welds.done();
  edges.done();
  uint32_t *voxels = nullptr;
  if (b.count > 0) {
    f64 openRatio = edgeCount > 0 ? (f64)open / edgeCount : 1;
    f64 baseVoxel = maxExt / targetRes;
    bool single = minExt < 1e-3 * maxExt || openRatio > 0.2;
    f64 minAxis = min0(8, targetRes);
    int dx = (int)clampd(jsround((ex / maxExt) * targetRes), minAxis, targetRes);
    int dy = (int)clampd(jsround((ey / maxExt) * targetRes), minAxis, targetRes);
    int dz = (int)clampd(jsround((ez / maxExt) * targetRes), minAxis, targetRes);
    f64 shell = min0(0.5 * baseVoxel, 0.05);
    auto margin = [&](f64 e, int d) { return max0(max0((2 * e) / max0(d - 4, 1), single ? 2 * shell : 0), 1e-3); };
    f64 m[3] = {margin(ex, dx), margin(ey, dy), margin(ez, dz)};
    f64 p0[3], p1[3];
    for (int k = 0; k < 3; k++) {
      p0[k] = mn[k] - m[k];
      p1[k] = mx[k] + m[k];
      head[k] = p0[k];
      head[3 + k] = p1[k];
    }
    f64 sx = p1[0] - p0[0], sy = p1[1] - p0[1], sz = p1[2] - p0[2], maxDist = hypot3(sx, sy, sz);
    head[6] = maxDist;
    int32_t *hi = (int32_t *)(head + 7);
    hi[0] = dx; hi[1] = dy; hi[2] = dz; hi[3] = single ? 1 : 0;
    b.order = (uint32_t *)malloc(b.count * 4);
    for (int i = 0; i < b.count; i++) b.order[i] = i;
    b.nodes = (Node *)malloc((size_t)b.count * 2 * sizeof(Node));
    b.build(0, b.count);
    voxels = (uint32_t *)malloc((size_t)dx * dy * dz * 4);
    int stack[256];
    float dists[256];
    WideTree tree;
    tree.b = &b;
    tree.w = (Wide *)malloc(b.nodeCount * sizeof(Wide));
    tree.l = (Leaf *)malloc(b.nodeCount * sizeof(Leaf));
    int root = tree.make(0);
    f64 reach = 0;
    for (int k = 0; k < 3; k++) reach = max0(reach, max0(fabs(p0[k]), fabs(p1[k])));
    // How far f32 rounding can put a bound past the f64 distance it bounds.
    const f64 slack = reach * 2e-6;
    int32_t prev = -1;
    for (int iz = 0; iz < dz; iz++) {
      f64 pz = p0[2] + ((iz + 0.5) / dz) * sz;
      for (int iy = 0; iy < dy; iy++) {
        f64 py = p0[1] + ((iy + 0.5) / dy) * sy;
        for (int ix = 0; ix < dx; ix++) {
          f64 px = p0[0] + ((ix + 0.5) / dx) * sx;
          Hit h;
          h.distSq = INFINITY;
          h.tri = 0x7fffffff;
          // The triangle nearest the voxel before bounds this one's search.
          if (prev >= 0) b.closest(px, py, pz, prev, h);
          v128_t p[3] = {wasm_f32x4_splat((float)px), wasm_f32x4_splat((float)py), wasm_f32x4_splat((float)pz)};
          auto limit = [&] { f64 r = sqrt(h.distSq) + slack; return (float)(r * r * 1.00001); };
          float lim = limit();
          int sp = 0;
          stack[sp] = root;
          dists[sp++] = 0;
          while (sp > 0) {
            sp--;
            if (dists[sp] > lim) continue;
            int at = stack[sp];
            if (at >= 0) {
              const Wide &n = tree.w[at];
              v128_t d4 = boxSq4(p, n.mn, n.mx);
              float d[4];
              wasm_v128_store(d, d4);
              int m = wasm_i32x4_bitmask(wasm_f32x4_le(d4, wasm_f32x4_splat(lim)));
              int from = sp;
              while (m) {
                int i = __builtin_ctz(m);
                m &= m - 1;
                int k = sp++;
                while (k > from && dists[k - 1] < d[i]) {
                  dists[k] = dists[k - 1];
                  stack[k] = stack[k - 1];
                  k--;
                }
                dists[k] = d[i];
                stack[k] = n.child[i];
              }
            } else {
              const Leaf &f = tree.l[~at];
              v128_t d4 = boxSq4(p, f.mn, f.mx);
              v128_t e = wasm_f32x4_sub(wasm_f32x4_add(wasm_f32x4_add(wasm_f32x4_mul(f.n[0], p[0]), wasm_f32x4_mul(f.n[1], p[1])), wasm_f32x4_mul(f.n[2], p[2])), f.d);
              e = wasm_f32x4_pmax(wasm_f32x4_sub(wasm_f32x4_abs(e), wasm_f32x4_splat((float)slack)), wasm_f32x4_const_splat(0));
              d4 = wasm_f32x4_pmax(d4, wasm_f32x4_mul(e, e));
              int m = wasm_i32x4_bitmask(wasm_f32x4_le(d4, wasm_f32x4_splat(lim)));
              while (m) {
                int i = __builtin_ctz(m);
                m &= m - 1;
                b.closest(px, py, pz, f.tri[i], h);
              }
              lim = limit();
            }
          }
          prev = h.tri;
          f64 dist = sqrt(h.distSq), sd;
          if (single) sd = dist - shell;
          else {
            f64 x, y, z;
            int t = h.tri;
            if (h.feature == 0) {
              x = b.normals[t * 3]; y = b.normals[t * 3 + 1]; z = b.normals[t * 3 + 2];
            } else {
              const f64 *s = h.feature <= 3 ? en + b.edges[t * 3 + h.feature - 1] * 3 : vn + b.weld[t * 3 + h.feature - 4] * 3;
              x = s[0]; y = s[1]; z = s[2];
            }
            f64 side = (px - h.qx) * x + (py - h.qy) * y + (pz - h.qz) * z;
            if (b.count <= 512 && (openRatio > 0 || fabs(side) <= 1e-6 * dist * hypot3(x, y, z)))
              sd = b.winding(px, py, pz) > 0.5 ? -dist : dist;
            else sd = side < 0 ? -dist : dist;
          }
          const float *uv = b.uvs + h.tri * 6;
          f64 u = h.w0 * uv[0] + h.w1 * uv[2] + h.w2 * uv[4], v = h.w0 * uv[1] + h.w1 * uv[3] + h.w2 * uv[5];
          voxels[(iz * dy + iy) * dx + ix] = pack(sd, maxDist, u, v);
        }
      }
    }
    free(b.order);
    free(b.nodes);
    free(tree.w);
    free(tree.l);
  }
  for (void *p : {(void *)b.verts, (void *)b.uvs, (void *)b.normals, (void *)b.aabb, (void *)b.centroid, (void *)b.weld,
                  (void *)b.edges, (void *)vn, (void *)en, (void *)ec})
    free(p);
  return voxels;
}
