// Bakes the signed distance field of a triangle list. Distances are f64; four triangles at a time are
// ruled out by f32 bounds that rounding cannot make too large.
#include "import.h"

#include <initializer_list>
#include <math.h>

namespace {
constexpr f64 pi = 3.14159265358979323846;
constexpr f64 autoVoxel = 0.1;
constexpr f64 openEdgeThreshold = 0.2;
/** Thinner than this fraction of its longest axis, a closed Mesh has no inside worth telling apart. */
constexpr f64 flatRatio = 1e-3;
/** Half the thickness a surface without an inside is given, at most. */
constexpr f64 maxShell = 0.05;
/** The most triangles whose winding number decides what is inside. */
constexpr u32 maxWound = 512;
constexpr u32 none = 0xffffffff;

inline f64 clamp(f64 v, f64 lo, f64 hi) { return v < lo ? lo : v > hi ? hi : v; }
inline f64 larger(f64 a, f64 b) { return a > b ? a : b; }
inline f64 smaller(f64 a, f64 b) { return a < b ? a : b; }
/** Math.round. */
inline f64 jsRound(f64 v) {
  f64 down = floor(v);
  return v - down >= 0.5 ? down + 1 : down;
}
/** V8's Math.hypot: scaled, with Kahan's summation. */
inline f64 jsHypot(f64 a, f64 b, f64 c) {
  f64 v[3] = {fabs(a), fabs(b), fabs(c)};
  f64 most = larger(v[0], larger(v[1], v[2])), sum = 0, lost = 0;
  if (most == 0) return 0;
  for (f64 x : v) {
    f64 n = x / most, add = n * n - lost, next = sum + add;
    lost = (next - sum) - add;
    sum = next;
  }
  return sqrt(sum) * most;
}

u32 uvByte(f64 v) {
  if (!isfinite(v)) return 0;
  f64 positive = v - trunc(v) + 1, wrapped = v >= 0 && v <= 1 ? v : positive - trunc(positive);
  return (u32)jsRound(clamp(wrapped, 0, 1) * 255) & 255;
}
u32 voxel(f64 distance, f64 maxDistance, f64 u, f64 v) {
  i32 d = (i32)jsRound(clamp(distance / maxDistance, -1, 1) * 32767);
  return ((u32)d & 0xffff) | uvByte(u) << 16 | uvByte(v) << 24;
}

u64 mix(u64 h, u64 v) {
  h = (h ^ v) * 0x9e3779b97f4a7c15u;
  return h ^ h >> 32;
}
/** Gives `ids` a number per item: 0, 1, 2, … by first use of what `hash` and `same` tell apart. */
template <class Hash, class Same> u32 number(Array<u32> &ids, u64 expected, Hash hash, Same same) {
  u64 capacity = 16;
  while (capacity < expected * 2) capacity *= 2;
  Array<u32> slots(capacity);
  memset(slots.data, 0xff, slots.size * 4);
  u32 count = 0;
  for (u32 item = 0; item < ids.size; item++) {
    if ((u64)count * 2 >= slots.size) {
      Array<u32> old;
      old.size = slots.size;
      old.data = slots.release();
      slots.allocate((u64)old.size * 2);
      memset(slots.data, 0xff, slots.size * 4);
      for (size_t i = 0; i < old.size; i++) {
        if (old[i] == none) continue;
        size_t s = hash(old[i]) & (slots.size - 1);
        while (slots[s] != none) s = (s + 1) & (slots.size - 1);
        slots[s] = old[i];
      }
    }
    size_t s = hash(item) & (slots.size - 1);
    while (slots[s] != none && !same(slots[s], item)) s = (s + 1) & (slots.size - 1);
    if (slots[s] == none) {
      slots[s] = item;
      ids[item] = count++;
    } else ids[item] = ids[slots[s]];
  }
  return count;
}

/** A triangle's unit normal, rounded to f32; false for one without an area to speak of. */
bool faceNormal(const f32 *a, const f32 *b, const f32 *c, f64 n[3]) {
  f64 e[3], f[3];
  for (u32 k = 0; k < 3; k++) {
    e[k] = (f64)b[k] - a[k];
    f[k] = (f64)c[k] - a[k];
  }
  n[0] = e[1] * f[2] - e[2] * f[1];
  n[1] = e[2] * f[0] - e[0] * f[2];
  n[2] = e[0] * f[1] - e[1] * f[0];
  f64 length = jsHypot(n[0], n[1], n[2]);
  if (length < 1e-12) return false;
  for (u32 k = 0; k < 3; k++) n[k] /= length;
  return true;
}

struct Hit {
  f64 squared = INFINITY, q[3], w[3];
  u32 triangle = none;
  /** 0 the face, 1 to 3 the edges ab, bc and ca, 4 to 6 the vertices. */
  u32 feature = 0;
};

/** Takes the nearest point of triangle `t` at `o` when it is nearer, or as near and of a lower `t`. */
inline void closest(const f64 p[3], const f32 *o, u32 t, Hit &hit) {
  const f64 ax = o[0], ay = o[1], az = o[2], bx = o[3], by = o[4], bz = o[5], cx = o[6], cy = o[7], cz = o[8];
  const f64 abx = bx - ax, aby = by - ay, abz = bz - az, acx = cx - ax, acy = cy - ay, acz = cz - az;
  const f64 apx = p[0] - ax, apy = p[1] - ay, apz = p[2] - az;
  const f64 bpx = p[0] - bx, bpy = p[1] - by, bpz = p[2] - bz;
  const f64 cpx = p[0] - cx, cpy = p[1] - cy, cpz = p[2] - cz;
  const f64 d1 = abx * apx + aby * apy + abz * apz, d2 = acx * apx + acy * apy + acz * apz;
  const f64 d3 = abx * bpx + aby * bpy + abz * bpz, d4 = acx * bpx + acy * bpy + acz * bpz;
  const f64 d5 = abx * cpx + aby * cpy + abz * cpz, d6 = acx * cpx + acy * cpy + acz * cpz;
  const f64 va = d3 * d6 - d5 * d4, vb = d5 * d2 - d1 * d6, vc = d1 * d4 - d3 * d2;
  Hit h;
  if (d1 <= 0 && d2 <= 0) h = {0, {ax, ay, az}, {1, 0, 0}, t, 4};
  else if (d3 >= 0 && d4 <= d3) h = {0, {bx, by, bz}, {0, 1, 0}, t, 5};
  else if (vc <= 0 && d1 >= 0 && d3 <= 0) {
    const f64 v = d1 / (d1 - d3);
    h = {0, {ax + v * abx, ay + v * aby, az + v * abz}, {1 - v, v, 0}, t, 1};
  } else if (d6 >= 0 && d5 <= d6) h = {0, {cx, cy, cz}, {0, 0, 1}, t, 6};
  else if (vb <= 0 && d2 >= 0 && d6 <= 0) {
    const f64 w = d2 / (d2 - d6);
    h = {0, {ax + w * acx, ay + w * acy, az + w * acz}, {1 - w, 0, w}, t, 3};
  } else if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) {
    const f64 w = (d4 - d3) / (d4 - d3 + (d5 - d6));
    h = {0, {bx + w * (cx - bx), by + w * (cy - by), bz + w * (cz - bz)}, {0, 1 - w, w}, t, 2};
  } else {
    const f64 denominator = 1 / (va + vb + vc), v = vb * denominator, w = vc * denominator;
    h = {0, {ax + abx * v + acx * w, ay + aby * v + acy * w, az + abz * v + acz * w}, {1 - v - w, v, w}, t, 0};
  }
  const f64 dx = p[0] - h.q[0], dy = p[1] - h.q[1], dz = p[2] - h.q[2];
  h.squared = dx * dx + dy * dy + dz * dz;
  if (h.squared < hit.squared || (h.squared == hit.squared && t < hit.triangle)) hit = h;
}

/** The winding number as the sum of the triangles' solid angles. */
f64 windingSum(const f64 p[3], const Array<f32> &vertices) {
  f64 sum = 0;
  for (size_t at = 0; at < vertices.size; at += 9) {
    f64 v[9];
    for (u32 k = 0; k < 9; k++) v[k] = vertices[at + k] - p[k % 3];
    const f64 *a = v, *b = v + 3, *c = v + 6;
    const f64 la = jsHypot(a[0], a[1], a[2]), lb = jsHypot(b[0], b[1], b[2]), lc = jsHypot(c[0], c[1], c[2]);
    if (la < 1e-12 || lb < 1e-12 || lc < 1e-12) continue;
    const f64 numerator = a[0] * (b[1] * c[2] - b[2] * c[1]) - a[1] * (b[0] * c[2] - b[2] * c[0]) +
                          a[2] * (b[0] * c[1] - b[1] * c[0]);
    const f64 denominator = la * lb * lc + (a[0] * b[0] + a[1] * b[1] + a[2] * b[2]) * lc +
                            (b[0] * c[0] + b[1] * c[1] + b[2] * c[2]) * la +
                            (c[0] * a[0] + c[1] * a[1] + c[2] * a[2]) * lb;
    sum += 2 * atan2(numerator, denominator);
  }
  return sum / (4 * pi);
}

/**
 * The same without an arctangent per triangle, two at a time: the angle of the product of
 * (denominator + i numerator), and how often that product crossed the negative real axis.
 */
f64 windingProduct(const f64 p[3], const Array<f32> &vertices) {
  f64x2 re = {1, 1}, im = {0, 0};
  i64x2 turns = {0, 0};
  const size_t count = vertices.size / 9;
  for (size_t t = 0; t < count; t += 2) {
    // An odd triangle is wound twice and counted once.
    const f32 *first = &vertices[t * 9], *second = t + 1 < count ? first + 9 : first;
    f64x2 v[9];
    for (u32 k = 0; k < 9; k++) v[k] = (f64x2){first[k], second[k]} - p[k % 3];
    auto dot = [](const f64x2 *a, const f64x2 *b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; };
    auto root = [](f64x2 x) { return __builtin_elementwise_sqrt(x); };
    const f64x2 *a = v, *b = v + 3, *c = v + 6;
    const f64x2 la = root(dot(a, a)), lb = root(dot(b, b)), lc = root(dot(c, c));
    f64x2 y = a[0] * (b[1] * c[2] - b[2] * c[1]) - a[1] * (b[0] * c[2] - b[2] * c[0]) +
              a[2] * (b[0] * c[1] - b[1] * c[0]);
    f64x2 x = la * lb * lc + dot(a, b) * lc + dot(b, c) * la + dot(c, a) * lb;
    // To unit length, so the product neither overflows nor vanishes.
    const f64x2 length = root(x * x + y * y);
    i64x2 used = (la >= 1e-12) & (lb >= 1e-12) & (lc >= 1e-12) & (length > 0) & (length < INFINITY);
    if (t + 1 >= count) used &= (i64x2){-1, 0};
    x = (f64x2)((used & (i64x2)(x / length)) | (~used & (i64x2)(f64x2){1, 1}));
    y = (f64x2)(used & (i64x2)(y / length));
    const f64x2 nextRe = re * x - im * y, nextIm = re * y + im * x;
    const i64x2 was = im >= 0, is = nextIm >= 0;
    // A true lane is -1.
    turns += (is & ~was & (y < 0)) - (was & ~is & (y > 0));
    re = nextRe;
    im = nextIm;
  }
  f64 angle = 0;
  for (u32 k = 0; k < 2; k++) angle += atan2(im[k], re[k]) + 2 * pi * (f64)turns[k];
  return 2 * angle / (4 * pi);
}

bool wound(const f64 p[3], const Array<f32> &vertices) {
  f64 winding = windingProduct(p, vertices);
  // Half wound is a matter of rounding, so it is the sum that tells.
  if (fabs(winding - 0.5) < 1e-6) winding = windingSum(p, vertices);
  return winding > 0.5;
}

/** Four children, each the index of a node or a leaf. */
struct Node {
  f32x4 min[3], max[3];
  i32 child[4];
};
constexpr i32 noChild = INT32_MIN;
/** A leaf is up to four triangles that follow each other in `order`. */
inline i32 leafOf(u32 start, u32 count) { return ~(i32)(start << 2 | (count - 1)); }

/** The triangles, in boxes of boxes, moved to the origin and scaled so that f32 tells them apart. */
struct Tree {
  const Array<f32> &vertices;
  const f64 *center;
  f64 scale;
  Array<u32> order;
  Array<f32> centroids;
  Array<Node> nodes;
  u32 nodeCount = 0;
  i32 root = noChild;
  // By place in `order`: each triangle's box and plane.
  Array<f32> min[3], max[3], normal[3], offset;

  static constexpr u32 maxHalvings = 48;
  /** Each level below `maxHalvings` halves a count below 2^32, and each takes at most 3 entries more. */
  static constexpr u32 maxStack = (maxHalvings + 32) * 3 + 4;

  struct Box {
    f32 min[3] = {INFINITY, INFINITY, INFINITY}, max[3] = {-INFINITY, -INFINITY, -INFINITY};
    void add(const f32 *p) {
      for (u32 k = 0; k < 3; k++) {
        if (p[k] < min[k]) min[k] = p[k];
        if (p[k] > max[k]) max[k] = p[k];
      }
    }
  };
  struct Part {
    u32 start, count;
  };

  f32 scaled(f64 v, u32 k) const { return (f32)((v - center[k]) * scale); }

  Tree(const Array<f32> &vertices, const f64 center[3], f64 scale) : vertices(vertices), center(center), scale(scale) {
    u32 count = (u32)(vertices.size / 9);
    order.allocate(count);
    centroids.allocate((u64)count * 3);
    for (u32 t = 0; t < count; t++) {
      order[t] = t;
      const f32 *v = &vertices[(size_t)t * 9];
      for (u32 k = 0; k < 3; k++) centroids[(size_t)t * 3 + k] = (f32)(((f64)v[k] + v[3 + k] + v[6 + k]) / 3);
    }
    nodes.allocate(count / 8 + 4);
    root = count <= 4 ? leafOf(0, count) : build({0, count}, 0);
    centroids.clear();
    for (Array<f32> *each : {min, max, normal})
      for (u32 k = 0; k < 3; k++) each[k].allocate((u64)count + 3, true);
    offset.allocate((u64)count + 3, true);
    for (u32 i = 0; i < count; i++) {
      const f32 *v = &vertices[(size_t)order[i] * 9];
      Box box;
      for (u32 c = 0; c < 3; c++) box.add(v + c * 3);
      f64 n[3];
      faceNormal(v, v + 3, v + 6, n);
      f64 distance = 0, atB = 0, atC = 0;
      for (u32 k = 0; k < 3; k++) {
        min[k][i] = scaled(box.min[k], k);
        max[k][i] = scaled(box.max[k], k);
        distance += (f64)(f32)n[k] * (v[k] - center[k]);
        atB += (f64)(f32)n[k] * (v[3 + k] - center[k]);
        atC += (f64)(f32)n[k] * (v[6 + k] - center[k]);
      }
      // Rounding leaves a thin triangle no normal to speak of: it has no plane then, only a box.
      const bool planar = larger(fabs(atB - distance), fabs(atC - distance)) * scale < 1e-6;
      for (u32 k = 0; k < 3; k++) normal[k][i] = planar ? (f32)n[k] : 0;
      if (!planar) distance = 0;
      offset[i] = (f32)(distance * scale);
    }
  }

  bool before(u32 a, u32 b, u32 axis) const {
    f32 x = centroids[(size_t)a * 3 + axis], y = centroids[(size_t)b * 3 + axis];
    return x != y ? x < y : a < b;
  }
  void sift(u32 *heap, u32 at, u32 count, u32 axis) const {
    for (;;) {
      u32 child = 2 * at + 1;
      if (child >= count) return;
      if (child + 1 < count && before(heap[child], heap[child + 1], axis)) child++;
      if (!before(heap[at], heap[child], axis)) return;
      swap(heap[at], heap[child]);
      at = child;
    }
  }
  static void swap(u32 &a, u32 &b) {
    u32 t = a;
    a = b;
    b = t;
  }

  /** Splits more than four triangles in two; returns how many come first. */
  u32 split(Part part, u32 depth) {
    Box box;
    for (u32 i = 0; i < part.count; i++) box.add(&centroids[(size_t)order[part.start + i] * 3]);
    f64 e[3];
    for (u32 k = 0; k < 3; k++) e[k] = (f64)box.max[k] - box.min[k];
    u32 axis = e[0] >= e[1] && e[0] >= e[2] ? 0 : e[1] >= e[2] ? 1 : 2;
    f64 middle = 0.5 * ((f64)box.min[axis] + box.max[axis]);
    u32 *first = order.data + part.start, left = 0, right = part.count;
    while (left < right) {
      if (centroids[(size_t)first[left] * 3 + axis] < middle) left++;
      else swap(first[left], first[--right]);
    }
    if (left > 0 && left < part.count && depth < maxHalvings) return left;
    // Half of them, sorted: a heap takes no more than n log n of any order.
    for (u32 i = part.count / 2; i-- > 0;) sift(first, i, part.count, axis);
    for (u32 i = part.count; --i > 0;) {
      swap(first[0], first[i]);
      sift(first, 0, i, axis);
    }
    return part.count / 2;
  }

  i32 build(Part whole, u32 depth) {
    Part parts[4];
    u32 count = 0;
    auto halve = [&](Part part, u32 at) {
      u32 first = split(part, at);
      parts[count++] = {part.start, first};
      parts[count++] = {part.start + first, part.count - first};
    };
    u32 first = split(whole, depth);
    for (Part half : {Part{whole.start, first}, Part{whole.start + first, whole.count - first}}) {
      if (half.count > 4) halve(half, depth + 1);
      else parts[count++] = half;
    }
    if (nodeCount == nodes.size) nodes.grow((u64)nodes.size + nodes.size / 2);
    u32 me = nodeCount++;
    f32 low[3][4], high[3][4];
    i32 child[4];
    for (u32 i = 0; i < 4; i++) {
      Box box;
      child[i] = noChild;
      if (i < count) {
        Part part = parts[i];
        for (u32 k = 0; k < part.count; k++)
          for (u32 c = 0; c < 3; c++) box.add(&vertices[(size_t)order[part.start + k] * 9 + c * 3]);
        child[i] = part.count <= 4 ? leafOf(part.start, part.count) : build(part, depth + 2);
      }
      for (u32 k = 0; k < 3; k++) {
        low[k][i] = scaled(box.min[k], k);
        high[k][i] = scaled(box.max[k], k);
      }
    }
    Node &node = nodes[me];
    for (u32 k = 0; k < 3; k++) {
      node.min[k] = load<f32x4>(low[k]);
      node.max[k] = load<f32x4>(high[k]);
    }
    memcpy(node.child, child, sizeof child);
    return (i32)me;
  }

  static f32x4 squaredToBoxes(const f32x4 p[3], const f32x4 min[3], const f32x4 max[3]) {
    f32x4 sum = {};
    for (u32 k = 0; k < 3; k++) {
      f32x4 d = largest(largest(min[k] - p[k], p[k] - max[k]), (f32x4){});
      sum += d * d;
    }
    return sum;
  }

  /** The triangle nearest to `p`; `near` is any one, best one close by. */
  Hit nearest(const f64 p[3], u32 near) const {
    // How far f32 rounding can put a bound past what it bounds: every coordinate is below 2.
    constexpr f32 slack = 4e-6f;
    Hit hit;
    closest(p, &vertices[(size_t)near * 9], near, hit);
    f32x4 q[3];
    for (u32 k = 0; k < 3; k++) q[k] = (f32x4){} + scaled(p[k], k);
    auto limit = [&] {
      f64 reach = sqrt(hit.squared) * scale + slack;
      return (f32)(reach * reach * 1.00001);
    };
    f32 most = limit();
    i32 stack[maxStack];
    f32 bound[maxStack];
    u32 top = 0;
    stack[top] = root;
    bound[top++] = 0;
    while (top) {
      top--;
      if (bound[top] > most) continue;
      i32 at = stack[top];
      if (at >= 0) {
        const Node &node = nodes[at];
        f32x4 d = squaredToBoxes(q, node.min, node.max);
        // Not beyond, rather than within: a bound that is no number rules nothing out.
        u32 open = ~bits(d > (f32x4){} + most) & 15;
        u32 from = top;
        if (top + 4 > maxStack) fail("its triangles nest too deeply");
        while (open) {
          u32 i = (u32)__builtin_ctz(open);
          open &= open - 1;
          if (node.child[i] == noChild) continue;
          // The nearest comes off first.
          u32 k = top++;
          for (; k > from && bound[k - 1] < d[i]; k--) {
            bound[k] = bound[k - 1];
            stack[k] = stack[k - 1];
          }
          bound[k] = d[i];
          stack[k] = node.child[i];
        }
        continue;
      }
      u32 start = (u32)~at >> 2, count = ((u32)~at & 3) + 1;
      f32x4 low[3], high[3], plane = {};
      for (u32 k = 0; k < 3; k++) {
        low[k] = load<f32x4>(min[k].data + start);
        high[k] = load<f32x4>(max[k].data + start);
        plane += load<f32x4>(normal[k].data + start) * q[k];
      }
      plane -= load<f32x4>(offset.data + start);
      f32x4 above = largest(plane, -plane) - slack;
      above = largest(above, (f32x4){});
      f32x4 d = largest(squaredToBoxes(q, low, high), above * above);
      u32 open = ~bits(d > (f32x4){} + most) & ((1u << count) - 1);
      while (open) {
        u32 t = order[start + (u32)__builtin_ctz(open)];
        open &= open - 1;
        closest(p, &vertices[(size_t)t * 9], t, hit);
      }
      most = limit();
    }
    return hit;
  }
};

struct Result {
  f64 min[3], max[3], maxDistance;
  u32 size[3], flags;
  u32 *voxels;
};
Result result;
}  // namespace

/**
 * `resolution` 0 is one voxel per 10 cm within 16 to 48. Null when no triangle has an area; otherwise
 * the result, whose voxels the caller releases.
 */
EXPORT(sdf_bake)
Result *sdf_bake(const f32 *positions, u32 positionCount, const u32 *indices, u32 indexCount, const f32 *uvs,
                 u32 uvCount, u32 resolution) {
  f64 low[3] = {INFINITY, INFINITY, INFINITY}, high[3] = {-INFINITY, -INFINITY, -INFINITY};
  for (u32 i = 0; i < indexCount; i++) {
    if (indices[i] >= positionCount) fail("its index % is past the last vertex", indices[i]);
    const f32 *p = positions + (size_t)indices[i] * 3;
    for (u32 k = 0; k < 3; k++) {
      if (!isfinite(p[k])) fail("the position of its vertex % is not a finite number", indices[i]);
      if (p[k] < low[k]) low[k] = p[k];
      if (p[k] > high[k]) high[k] = p[k];
    }
  }
  f64 e[3];
  for (u32 k = 0; k < 3; k++) e[k] = high[k] - low[k];
  const f64 longest = larger(larger(e[0], e[1]), larger(e[2], 1e-4)), shortest = smaller(e[0], smaller(e[1], e[2]));
  const f64 target = resolution ? clamp(resolution, 4, 64) : clamp(jsRound(longest / autoVoxel), 16, 48);

  // The triangles that have an area, with the index of each in the list.
  Array<f32> vertices;
  Array<u32> source;
  u32 count = 0;
  for (bool counting : {true, false}) {
    u32 next = 0;
    for (u32 t = 0; t < indexCount / 3; t++) {
      const f32 *corner[3];
      for (u32 c = 0; c < 3; c++) corner[c] = positions + (size_t)indices[(size_t)t * 3 + c] * 3;
      f64 n[3];
      if (!faceNormal(corner[0], corner[1], corner[2], n)) continue;
      if (!counting) {
        for (u32 c = 0; c < 3; c++) memcpy(&vertices[((size_t)next * 3 + c) * 3], corner[c], 12);
        source[next] = t;
      }
      next++;
    }
    if (!next) return nullptr;
    if (!counting) break;
    count = next;
    vertices.allocate((u64)count * 9);
    source.allocate(count);
  }

  // Corners are one vertex where they round to one place, so split normals leave no open edges.
  const f64 weldScale = 1e5 / longest;
  Array<u32> weld((u64)count * 3), edge((u64)count * 3);
  auto place = [&](u32 corner, u32 k) { return jsRound(vertices[(size_t)corner * 3 + k] * weldScale) + 0.0; };
  const u32 vertexCount = number(
      weld, (u64)count * 3 / 4,
      [&](u32 corner) {
        u64 h = 0;
        for (u32 k = 0; k < 3; k++) {
          f64 v = place(corner, k);
          u64 bits;
          memcpy(&bits, &v, 8);
          h = mix(h, bits);
        }
        return h;
      },
      [&](u32 a, u32 b) {
        return place(a, 0) == place(b, 0) && place(a, 1) == place(b, 1) && place(a, 2) == place(b, 2);
      });
  auto ends = [&](u32 side) {
    u32 a = weld[side], b = weld[side % 3 == 2 ? side - 2 : side + 1];
    return a < b ? (u64)a << 32 | b : (u64)b << 32 | a;
  };
  const u32 edgeCount = number(
      edge, (u64)count * 3 / 2, [&](u32 side) { return mix(0, ends(side)); },
      [&](u32 a, u32 b) { return ends(a) == ends(b); });
  u32 open = 0;
  {
    Array<u32> uses(edgeCount, true);
    for (u32 i = 0; i < edge.size; i++) uses[edge[i]]++;
    for (u32 i = 0; i < edgeCount; i++) open += uses[i] == 1;
  }
  const f64 openRatio = (f64)open / edgeCount;
  const bool single = shortest < flatRatio * longest || openRatio > openEdgeThreshold;

  // The directions away from an edge, and, weighted by angle, from a vertex.
  Array<f64> vertexNormals(single ? 0 : (u64)vertexCount * 3, true), edgeNormals(single ? 0 : (u64)edgeCount * 3, true);
  if (single) {
    weld.clear();
    edge.clear();
  }
  for (u32 t = 0; !single && t < count; t++) {
    const f32 *v = &vertices[(size_t)t * 9];
    f64 n[3], ab[3], ac[3], bc[3];
    faceNormal(v, v + 3, v + 6, n);
    for (u32 k = 0; k < 3; k++) {
      ab[k] = (f64)v[3 + k] - v[k];
      ac[k] = (f64)v[6 + k] - v[k];
      bc[k] = (f64)v[6 + k] - v[3 + k];
    }
    const f64 lab = jsHypot(ab[0], ab[1], ab[2]), lac = jsHypot(ac[0], ac[1], ac[2]), lbc = jsHypot(bc[0], bc[1], bc[2]);
    f64 angle[3];
    angle[0] = acos(clamp((ab[0] * ac[0] + ab[1] * ac[1] + ab[2] * ac[2]) / (lab * lac), -1, 1));
    angle[1] = acos(clamp((-ab[0] * bc[0] - ab[1] * bc[1] - ab[2] * bc[2]) / (lab * lbc), -1, 1));
    angle[2] = larger(0, pi - angle[0] - angle[1]);
    for (u32 c = 0; c < 3; c++) {
      for (u32 k = 0; k < 3; k++) {
        vertexNormals[(size_t)weld[(size_t)t * 3 + c] * 3 + k] += n[k] * angle[c];
        edgeNormals[(size_t)edge[(size_t)t * 3 + c] * 3 + k] += n[k];
      }
    }
  }

  const f64 fewest = smaller(8, target), shell = smaller(0.5 * (longest / target), maxShell);
  f64 reach = 0, span[3], center[3];
  for (u32 k = 0; k < 3; k++) {
    result.size[k] = (u32)clamp(jsRound(e[k] / longest * target), fewest, target);
    // Two voxels beyond each face, per axis, so a thin axis keeps voxels inside the Mesh.
    const f64 margin = larger(larger(2 * e[k] / larger((f64)result.size[k] - 4, 1), single ? 2 * shell : 0), 1e-3);
    result.min[k] = low[k] - margin;
    result.max[k] = high[k] + margin;
    span[k] = result.max[k] - result.min[k];
    center[k] = result.min[k] + 0.5 * span[k];
    reach = larger(reach, span[k]);
  }
  result.maxDistance = jsHypot(span[0], span[1], span[2]);
  result.flags = single;

  const Tree tree(vertices, center, ldexp(1, -ilogb(reach)));
  const u32 nx = result.size[0], ny = result.size[1], nz = result.size[2];
  Array<u32> voxels((u64)nx * ny * nz);
  u32 near = 0;
  for (u32 iz = 0; iz < nz; iz++) {
    for (u32 iy = 0; iy < ny; iy++) {
      for (u32 ix = 0; ix < nx; ix++) {
        const f64 p[3] = {result.min[0] + ((ix + 0.5) / nx) * span[0], result.min[1] + ((iy + 0.5) / ny) * span[1],
                          result.min[2] + ((iz + 0.5) / nz) * span[2]};
        u32 &out = voxels[((size_t)iz * ny + iy) * nx + ix];
        const Hit hit = tree.nearest(p, near);
        if (hit.triangle == none) {
          out = voxel(result.maxDistance, result.maxDistance, 0, 0);
          continue;
        }
        const u32 t = near = hit.triangle;
        const f64 distance = sqrt(hit.squared);
        f64 value = distance - shell;
        if (!single) {
          f64 n[3];
          if (hit.feature == 0) {
            const f32 *v = &vertices[(size_t)t * 9];
            faceNormal(v, v + 3, v + 6, n);
            for (u32 k = 0; k < 3; k++) n[k] = (f32)n[k];
          } else {
            const f64 *from = hit.feature <= 3 ? &edgeNormals[(size_t)edge[(size_t)t * 3 + hit.feature - 1] * 3]
                                               : &vertexNormals[(size_t)weld[(size_t)t * 3 + hit.feature - 4] * 3];
            memcpy(n, from, sizeof n);
          }
          const f64 side = (p[0] - hit.q[0]) * n[0] + (p[1] - hit.q[1]) * n[1] + (p[2] - hit.q[2]) * n[2];
          const bool doubtful = openRatio > 0 || fabs(side) <= 1e-6 * distance * jsHypot(n[0], n[1], n[2]);
          const bool inside = count <= maxWound && doubtful ? wound(p, vertices) : side < 0;
          value = inside ? -distance : distance;
        }
        f64 uv[2] = {0, 0};
        const u32 *corners = indices + (size_t)source[t] * 3;
        bool covered = uvs;
        for (u32 c = 0; c < 3; c++) covered = covered && corners[c] < uvCount;
        for (u32 k = 0; covered && k < 2; k++)
          uv[k] = hit.w[0] * uvs[(size_t)corners[0] * 2 + k] + hit.w[1] * uvs[(size_t)corners[1] * 2 + k] +
                  hit.w[2] * uvs[(size_t)corners[2] * 2 + k];
        out = voxel(value, result.maxDistance, uv[0], uv[1]);
      }
    }
  }
  result.voxels = voxels.release();
  return &result;
}
