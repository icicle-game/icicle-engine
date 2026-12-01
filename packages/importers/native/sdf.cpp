// Bakes the signed distance field of a triangle list. Distances are f64, and so are the bounds that rule
// triangles out, which rounding cannot make too large.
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
template <class T> void exchange(T &a, T &b) {
  const T t = a;
  a = b;
  b = t;
}
/** Sorts with a heap, which takes no more than n log n of any order; `before` compares indices. */
template <class T, class Before> void sort(u32 start, u32 count, Array<T> &items, Before before) {
  auto sift = [&](u32 at, u32 end) {
    for (;;) {
      u32 child = 2 * at + 1;
      if (child >= end) return;
      if (child + 1 < end && before(start + child, start + child + 1)) child++;
      if (!before(start + at, start + child)) return;
      exchange(items[start + at], items[start + child]);
      at = child;
    }
  };
  for (u32 i = count / 2; i-- > 0;) sift(i, count);
  for (u32 i = count; i-- > 1;) {
    exchange(items[start], items[start + i]);
    sift(0, i);
  }
}

/** Gives `ids` a number per item: 0, 1, 2, … by first use of what `compare` tells apart. */
template <class Compare> u32 numberBySorting(Array<u32> &ids, Compare compare) {
  Array<u32> sorted(ids.size);
  for (u32 i = 0; i < sorted.size; i++) sorted[i] = i;
  sort(0, (u32)sorted.size, sorted, [&](u32 a, u32 b) {
    COUNT_WORK();
    const int way = compare(sorted[a], sorted[b]);
    return way ? way < 0 : sorted[a] < sorted[b];
  });
  // Each item's first, then each first's number.
  for (u32 i = 0; i < sorted.size; i++) {
    const bool same = i && !compare(sorted[i - 1], sorted[i]);
    ids[sorted[i]] = same ? ids[sorted[i - 1]] : sorted[i];
  }
  u32 count = 0;
  for (u32 item = 0; item < ids.size; item++) ids[item] = ids[item] == item ? count++ : ids[ids[item]];
  return count;
}
/** The same with a hash, unless so many items have the same that sorting takes less. */
template <class Hash, class Compare> u32 number(Array<u32> &ids, u64 expected, Hash hash, Compare compare) {
  u64 capacity = 16, collisions = 0;
  while (capacity < expected * 2) capacity *= 2;
  Array<u32> slots(capacity);
  memset(slots.data, 0xff, slots.size * 4);
  auto next = [&](size_t slot) {
    COUNT_WORK();
    collisions++;
    return (slot + 1) & (slots.size - 1);
  };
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
        while (slots[s] != none) s = next(s);
        slots[s] = old[i];
      }
    }
    size_t s = hash(item) & (slots.size - 1);
    while (slots[s] != none && compare(slots[s], item)) s = next(s);
    if (collisions > (u64)ids.size * 8) return numberBySorting(ids, compare);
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
  f64 squared = INFINITY, q[3] = {}, w[3] = {};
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

struct Box {
  f32 min[3] = {INFINITY, INFINITY, INFINITY}, max[3] = {-INFINITY, -INFINITY, -INFINITY};
  void add(u32 k, f32 low, f32 high) {
    if (low < min[k]) min[k] = low;
    if (high > max[k]) max[k] = high;
  }
  void addOutwards(u32 k, f64 low, f64 high) {
    const f32 down = (f32)low, up = (f32)high;
    add(k, down > low ? nextafterf(down, -INFINITY) : down, up < high ? nextafterf(up, INFINITY) : up);
  }
  f64 side(u32 k) const { return (f64)max[k] - min[k]; }
  f64 volume() const { return side(0) * side(1) * side(2); }
  f64 surface() const { return side(0) * side(1) + side(1) * side(2) + side(2) * side(0); }
};
/** Axes for boxes: along a triangle's longest side, along its normal and across both, from one of its corners. */
struct Frame {
  f64 side[3], normal[3];
  f32 from[3];
  u32 used = 0;
  f64 height(const f32 *p) const {
    return (p[0] - (f64)from[0]) * normal[0] + (p[1] - (f64)from[1]) * normal[1] + (p[2] - (f64)from[2]) * normal[2];
  }
  template <class T> void to(const T *p, f64 out[3]) const {
    out[0] = out[1] = out[2] = 0;
    for (u32 k = 0; k < 3; k++) {
      const u32 i = (k + 1) % 3, j = (k + 2) % 3;
      const f64 d = p[k] - (f64)from[k];
      out[0] += d * side[k];
      out[1] += d * normal[k];
      out[2] += d * (normal[i] * side[j] - normal[j] * side[i]);
    }
  }
};
/** Four children, each the index of a node or a leaf, and their boxes: in the frame, when it is used. */
struct Node {
  f32x4 min[3], max[3];
  Frame frame;
  i32 child[4];
};
constexpr i32 noChild = INT32_MIN;
/** A leaf is up to four triangles that follow each other in `order`. */
inline i32 leafOf(u32 start, u32 count) { return ~(i32)(start << 2 | (count - 1)); }

/** The triangles, in boxes of boxes. */
struct Tree {
  const Array<f32> &vertices;
  /** How far rounding can put a distance from what it is. */
  const f64 slack;
  Array<u32> order;
  /** By place in `order`: each coordinate of the triangle's corners. */
  Array<f32> corners[9];
  Array<Node> nodes;
  u32 nodeCount = 0;
  i32 root = noChild;
  /** The nodes and leaves that searches looked at. */
  mutable u64 looked = 0;
  /** While the tree grows: the triangles in order, or pieces of them. */
  struct Entry {
    Box box;
    u32 triangle;
  };
  Array<Entry> entries;

  /** So few are split so that leaves are full. */
  static constexpr u32 fewTriangles = 16;
  static constexpr u32 maxHalvings = 48;
  /** Each level below `maxHalvings` halves a count below 2^32, and each takes at most 3 entries more. */
  static constexpr u32 maxStack = (maxHalvings + 32) * 3 + 4;
  /** A frame is tried for nodes of few triangles, or whose boxes have this many times the surface of the node's. */
  static constexpr f64 crowded = 4;
  /** Triangles whose middles are this many times closer than they are large all but coincide. */
  static constexpr f64 coincident = 16;
  /** Pieces add at most this many entries per triangle, and no more than this many. */
  static constexpr u32 piecesPerTriangle = 3, mostPieces = 4'000'000;

  struct Part {
    u32 start, count;
    u32 end() const { return start + count; }
  };

  Tree(const Array<f32> &vertices, f64 slack) : vertices(vertices), slack(slack) {}

  /** Whether triangles are so thin that pieces of this length are cut of them. */
  bool cuts(f64 piece) const {
    for (u32 t = 0; t < vertices.size / 9; t++)
      if (piecesOf(corner(t, 0), piece) > 1) return true;
    return false;
  }
  /** `piece` is the length of the pieces that thin triangles are cut in, or more when that makes too many. */
  void grow(f64 piece) {
    const u32 triangles = (u32)(vertices.size / 9);
    const u64 most = triangles + (u64)smaller((f64)triangles * piecesPerTriangle + 1000, mostPieces);
    u64 all = 0;
    for (;; piece *= 1.5, all = 0) {
      for (u32 t = 0; t < triangles; t++) all += piecesOf(corner(t, 0), piece);
      if (all <= most) break;
    }
    const u32 count = (u32)all;
    entries.allocate(count);
    u32 at = 0;
    for (u32 t = 0; t < triangles; t++) {
      const u32 pieces = piecesOf(corner(t, 0), piece);
      for (u32 i = 0; i < pieces; i++) entries[at++] = {boxOf(corner(t, 0), i, pieces), t};
    }
    nodes.allocate(count / 7 + 4);
    Box box;
    f64 surface = 0;
    root = build({0, count}, 0, box, surface);
    order.allocate(count);
    for (u32 i = 0; i < count; i++) order[i] = entries[i].triangle;
    entries.clear();
    for (Array<f32> &each : corners) each.allocate((u64)count + 3, true);
    for (u32 i = 0; i < count; i++)
      for (u32 c = 0; c < 9; c++) corners[c][i] = corner(order[i], 0)[c];
  }

  const f32 *corner(u32 triangle, u32 c) const { return &vertices[((size_t)triangle * 3 + c) * 3]; }
  /** One, unless the triangle is thinner than a piece and its box is not. */
  static u32 piecesOf(const f32 *v, f64 piece) {
    Box box;
    for (u32 c = 0; c < 9; c++) box.add(c % 3, v[c], v[c]);
    const f64 x = box.side(0), y = box.side(1), z = box.side(2), longest = larger(x, larger(y, z));
    if (longest < 2 * piece || x + y + z - longest - smaller(x, smaller(y, z)) < piece) return 1;
    f64 normal = 0;
    for (u32 k = 0; k < 3; k++) {
      const u32 i = (k + 1) % 3, j = (k + 2) % 3;
      const f64 n = ((f64)v[3 + i] - v[i]) * ((f64)v[6 + j] - v[j]) - ((f64)v[3 + j] - v[j]) * ((f64)v[6 + i] - v[i]);
      normal += n * n;
    }
    return sqrt(normal) > piece * longest ? 1 : (u32)smaller(longest / piece, 64);
  }
  /** The box of the piece `i`, between two planes across the longest axis of the triangle's. */
  static Box boxOf(const f32 *v, u32 i, u32 pieces) {
    Box whole, box;
    for (u32 c = 0; c < 9; c++) whole.add(c % 3, v[c], v[c]);
    if (pieces == 1) return whole;
    u32 axis = whole.side(0) >= whole.side(1) ? 0 : 1;
    if (whole.side(2) > whole.side(axis)) axis = 2;
    const f64 step = whole.side(axis) / pieces, from = whole.min[axis] + i * step;
    const f64 ends[2] = {from, i + 1 == pieces ? whole.max[axis] : whole.min[axis] + (i + 1) * step};
    for (u32 c = 0; c < 3; c++) {
      const f32 *a = v + c * 3, *b = v + (c + 1) % 3 * 3;
      if (a[axis] >= ends[0] && a[axis] <= ends[1])
        for (u32 k = 0; k < 3; k++) box.add(k, a[k], a[k]);
      for (f64 end : ends) {
        if ((a[axis] < end) == (b[axis] < end)) continue;
        const f64 w = (end - a[axis]) / ((f64)b[axis] - a[axis]);
        for (u32 k = 0; k < 3; k++) {
          const f64 x = a[k] + w * ((f64)b[k] - a[k]);
          box.addOutwards(k, x, x);
        }
      }
    }
    return box;
  }
  /** Twice the middle of an entry's box. */
  f64 middle(u32 i, u32 k) const { return (f64)entries[i].box.min[k] + entries[i].box.max[k]; }

  /** Keeps the first of the triangles of the same corners: the others are as near, but come after it. */
  void distinct(Part &part) {
    auto compare = [&](u32 a, u32 b) {
      const int way = memcmp(corner(entries[a].triangle, 0), corner(entries[b].triangle, 0), 9 * sizeof(f32));
      return way ? way : memcmp(&entries[a].box, &entries[b].box, sizeof(Box));
    };
    sort(part.start, part.count, entries, [&](u32 a, u32 b) {
      const int way = compare(a, b);
      return way ? way < 0 : entries[a].triangle < entries[b].triangle;
    });
    u32 last = part.start;
    for (u32 i = part.start + 1; i < part.end(); i++)
      if (compare(last, i)) exchange(entries[++last], entries[i]);
    part.count = last + 1 - part.start;
  }

  /** Splits more than four triangles in two; returns how many come first, all of them when that leaves four. */
  u32 split(Part &part, u32 depth) {
    f64 least[3], e[3], widest = 0;
    for (u32 k = 0; k < 3; k++) {
      f64 low = INFINITY, high = -INFINITY;
      Box all;
      for (u32 i = part.start; i < part.end(); i++) {
        low = smaller(low, middle(i, k));
        high = larger(high, middle(i, k));
        all.add(k, entries[i].box.min[k], entries[i].box.max[k]);
      }
      least[k] = low;
      e[k] = high - low;
      widest = larger(widest, all.side(k));
    }
    const u32 axis = e[0] >= e[1] && e[0] >= e[2] ? 0 : e[1] >= e[2] ? 1 : 2;
    /** Puts those below first; 0 when that leaves either half empty. */
    auto halve = [&](f64 half, auto value) {
      u32 left = part.start, right = part.end();
      while (left < right) {
        if (value(left) < half) left++;
        else exchange(entries[left], entries[--right]);
      }
      return left < part.end() ? left - part.start : 0;
    };
    if (e[axis] == 0) {
      distinct(part);
      if (part.count <= 4) return part.count;
    } else if (depth < maxHalvings && part.count > fewTriangles) {
      Frame frame;
      if (e[axis] * coincident < widest && tilt(part.start + part.count / 2, frame)) {
        // By how high above one of them their corners are, which tells planes apart.
        f64 half = 0, most = 0;
        u32 by = 0;
        for (u32 c = 0; c < 3; c++) {
          f64 low = INFINITY, high = -INFINITY;
          for (u32 i = part.start; i < part.end(); i++) {
            const f64 height = frame.height(corner(entries[i].triangle, c));
            low = smaller(low, height);
            high = larger(high, height);
          }
          if (high - low <= most) continue;
          most = high - low;
          half = 0.5 * (low + high);
          by = c;
        }
        const u32 first = halve(half, [&](u32 i) { return frame.height(corner(entries[i].triangle, by)); });
        if (first) return first;
      }
      const u32 first = halve(least[axis] + 0.5 * e[axis], [&](u32 i) { return middle(i, axis); });
      if (first) return first;
    }
    sort(part.start, part.count, entries, [&](u32 a, u32 b) {
      const f64 x = middle(a, axis), y = middle(b, axis);
      return x != y ? x < y : entries[a].triangle < entries[b].triangle;
    });
    return part.count > fewTriangles ? part.count / 2 : (part.count / 2 + 3) / 4 * 4;
  }
  void divide(Part part, u32 depth, u32 halvings, Part *parts, u32 &count) {
    const u32 first = halvings && part.count > 4 ? split(part, depth) : part.count;
    if (first == part.count) {
      parts[count++] = part;
      return;
    }
    divide({part.start, first}, depth + 1, halvings - 1, parts, count);
    divide({part.start + first, part.count - first}, depth + 1, halvings - 1, parts, count);
  }

  /** The frame of an entry's triangle; false when it is too thin for one. */
  bool tilt(u32 entry, Frame &frame) const {
    const f32 *v = corner(entries[entry].triangle, 0);
    f64 sides[3][3], squared[3] = {};
    for (u32 c = 0; c < 3; c++) {
      for (u32 k = 0; k < 3; k++) {
        sides[c][k] = (f64)v[(c + 1) % 3 * 3 + k] - v[c * 3 + k];
        squared[c] += sides[c][k] * sides[c][k];
      }
    }
    u32 longest = squared[0] >= squared[1] ? 0 : 1;
    if (squared[2] > squared[longest]) longest = 2;
    f64 *side = frame.side, *normal = frame.normal;
    f64 off = 0, unit = 0;
    for (u32 k = 0; k < 3; k++) {
      const u32 i = (k + 1) % 3, j = (k + 2) % 3;
      side[k] = sides[longest][k] / sqrt(squared[longest]);
      normal[k] = sides[0][i] * sides[1][j] - sides[0][j] * sides[1][i];
      unit += normal[k] * normal[k];
      frame.from[k] = v[longest * 3 + k];
    }
    for (u32 k = 0; k < 3; k++) {
      normal[k] /= sqrt(unit);
      off += side[k] * normal[k];
    }
    // As axes these only need to be at right angles.
    if (!(fabs(off) < 0.5)) return false;
    unit = 0;
    for (u32 k = 0; k < 3; k++) {
      normal[k] -= off * side[k];
      unit += normal[k] * normal[k];
    }
    for (u32 k = 0; k < 3; k++) normal[k] /= sqrt(unit);
    frame.used = 1;
    return true;
  }
  Box boxIn(const Frame &frame, Part part) const {
    f64 low[3] = {INFINITY, INFINITY, INFINITY}, high[3] = {-INFINITY, -INFINITY, -INFINITY}, at[3];
    for (u32 i = part.start; i < part.end(); i++) {
      for (u32 c = 0; c < 3; c++) {
        frame.to(corner(entries[i].triangle, c), at);
        for (u32 k = 0; k < 3; k++) {
          low[k] = smaller(low[k], at[k]);
          high[k] = larger(high[k], at[k]);
        }
      }
    }
    Box box;
    for (u32 k = 0; k < 3; k++) box.addOutwards(k, low[k], high[k]);
    return box;
  }

  /** Returns the child a part is, its box and the surface that the boxes of its triangles have. */
  i32 build(Part whole, u32 depth, Box &box, f64 &surface) {
    if (whole.count <= 4) {
      for (u32 i = whole.start; i < whole.end(); i++) {
        for (u32 k = 0; k < 3; k++) box.add(k, entries[i].box.min[k], entries[i].box.max[k]);
        surface += entries[i].box.surface();
      }
      return leafOf(whole.start, whole.count);
    }
    Part parts[4];
    u32 count = 0;
    divide(whole, depth, 2, parts, count);
    if (nodeCount == nodes.size) nodes.grow((u64)nodes.size + nodes.size / 2);
    const u32 me = nodeCount++;
    Box boxes[4], tilted[4];
    i32 child[4] = {noChild, noChild, noChild, noChild};
    f64 own = 0, volume = 0, tiltedVolume = 0;
    for (u32 i = 0; i < count; i++) {
      child[i] = build(parts[i], depth + 2, boxes[i], own);
      for (u32 k = 0; k < 3; k++) box.add(k, boxes[i].min[k], boxes[i].max[k]);
      volume += boxes[i].volume();
    }
    surface += own;
    Frame frame;
    if ((whole.count <= fewTriangles || own > crowded * box.surface()) && tilt(parts[count / 2].start, frame)) {
      for (u32 i = 0; i < count; i++) {
        tilted[i] = boxIn(frame, parts[i]);
        tiltedVolume += tilted[i].volume();
      }
      frame.used = tiltedVolume < volume;
    }
    Node &node = nodes[me];
    node.frame = frame;
    for (u32 i = 0; i < 4; i++) {
      const Box &best = frame.used ? tilted[i] : boxes[i];
      for (u32 k = 0; k < 3; k++) {
        node.min[k][i] = best.min[k];
        node.max[k][i] = best.max[k];
      }
    }
    memcpy(node.child, child, sizeof child);
    return (i32)me;
  }

  /** The nearest point so far, and what a triangle must not be beyond to have a nearer one. */
  struct Search {
    Hit hit;
    f64 most, behind;
    f64x2 toPoint[3];
    void narrow(const f64 p[3], f64 slack) {
      const f64 distance = sqrt(hit.squared), reach = distance + slack;
      most = reach * reach * (1 + 1e-12);
      behind = -slack * distance;
      for (u32 k = 0; k < 3; k++) toPoint[k] = (f64x2){} + (p[k] - hit.q[k]);
    }
  };

  /** Which of the `count` triangles of a leaf may have a nearer point. */
  u32 open(u32 start, u32 count, const f64x2 p[3], const Search &search) const {
    u32 result = 0;
    for (u32 pair = 0; pair < count; pair += 2) {
      // Beyond are those whose box is, or whose corners are all behind the plane through the nearest
      // point so far that faces the point.
      f64x2 r[3][3], squared = {}, front[3] = {};
      for (u32 k = 0; k < 3; k++) {
        for (u32 c = 0; c < 3; c++) {
          r[c][k] = widen(corners[c * 3 + k].data + start + pair) - p[k];
          front[c] += r[c][k] * search.toPoint[k];
        }
        const f64x2 low = smallest(smallest(r[0][k], r[1][k]), r[2][k]), high = largest(largest(r[0][k], r[1][k]), r[2][k]);
        const f64x2 d = largest(largest(low, -high), (f64x2){});
        squared += d * d;
      }
      i64x2 beyond = squared > (f64x2){} + search.most;
      beyond |= largest(largest(front[0], front[1]), front[2]) < (f64x2){} + (search.behind - search.hit.squared);
      if (bits(beyond) == 3) continue;
      // Or whose plane is, less what rounding can make of it.
      f64x2 ab[3], ac[3], sides = {}, normal = {}, height = {};
      for (u32 k = 0; k < 3; k++) {
        ab[k] = r[1][k] - r[0][k];
        ac[k] = r[2][k] - r[0][k];
        sides += ab[k] * ab[k] + ac[k] * ac[k];
      }
      for (u32 k = 0; k < 3; k++) {
        const u32 i = (k + 1) % 3, j = (k + 2) % 3;
        const f64x2 n = ab[i] * ac[j] - ab[j] * ac[i];
        normal += n * n;
        height += n * r[0][k];
      }
      height = largest(largest(height, -height) - slack * sides, (f64x2){});
      beyond |= height * height > normal * search.most;
      result |= (~bits(beyond) & 3) << pair;
    }
    return result & ((1u << count) - 1);
  }

  /** The triangle nearest to `p`; `near` is any one, best one close by. */
  Hit nearest(const f64 p[3], u32 near) const {
    Search search;
    closest(p, corner(near, 0), near, search.hit);
    search.narrow(p, slack);
    f64x2 q[3];
    for (u32 k = 0; k < 3; k++) q[k] = (f64x2){} + p[k];
    i32 stack[maxStack];
    f64 bound[maxStack];
    u32 top = 0;
    stack[top] = root;
    bound[top++] = 0;
    u32 looks = 0;
    while (top) {
      top--;
      if (bound[top] > search.most) continue;
      COUNT_WORK();
      looks++;
      const i32 at = stack[top];
      if (at >= 0) {
        const Node &node = nodes[at];
        f64 tilted[3];
        if (node.frame.used) node.frame.to(p, tilted);
        f64x2 squared[2] = {};
        for (u32 k = 0; k < 3; k++) {
          const f64x2 from = node.frame.used ? (f64x2){} + tilted[k] : q[k];
          const f64x2 x = largest(largest(low(node.min[k]) - from, from - low(node.max[k])), (f64x2){});
          const f64x2 y = largest(largest(high(node.min[k]) - from, from - high(node.max[k])), (f64x2){});
          squared[0] += x * x;
          squared[1] += y * y;
        }
        // Not beyond, rather than within: a bound that is no number rules nothing out.
        u32 open = ~(bits(squared[0] > (f64x2){} + search.most) | bits(squared[1] > (f64x2){} + search.most) << 2) & 15;
        const u32 from = top;
        if (top + 4 > maxStack) fail("its triangles nest too deeply");
        while (open) {
          const u32 i = (u32)__builtin_ctz(open);
          open &= open - 1;
          if (node.child[i] == noChild) continue;
          // The nearest comes off first.
          const f64 d = squared[i / 2][i % 2];
          u32 k = top++;
          for (; k > from && bound[k - 1] < d; k--) {
            bound[k] = bound[k - 1];
            stack[k] = stack[k - 1];
          }
          bound[k] = d;
          stack[k] = node.child[i];
        }
        continue;
      }
      const u32 start = (u32)~at >> 2, count = ((u32)~at & 3) + 1;
      u32 some = open(start, count, q, search);
      while (some) {
        const u32 t = order[start + (u32)__builtin_ctz(some)];
        some &= some - 1;
        if (t == search.hit.triangle) continue;
        COUNT_WORK();
        closest(p, corner(t, 0), t, search.hit);
        if (search.hit.triangle == t) search.narrow(p, slack);
      }
    }
    looked += looks;
    return search.hit;
  }
};

/** Of so many nodes and leaves looked at for a point, a second tree may save more than it takes. */
constexpr f64 manyLooks = 32;
/** Every so many-th voxel along each axis tells how many those are. */
constexpr u32 sampleStep = 6;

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
        u32 k = 0;
        while (k < 2 && place(a, k) == place(b, k)) k++;
        return (place(a, k) > place(b, k)) - (place(a, k) < place(b, k));
      });
  auto ends = [&](u32 side) {
    u32 a = weld[side], b = weld[side % 3 == 2 ? side - 2 : side + 1];
    return a < b ? (u64)a << 32 | b : (u64)b << 32 | a;
  };
  const u32 edgeCount = number(
      edge, (u64)count * 3 / 2, [&](u32 side) { return mix(0, ends(side)); },
      [&](u32 a, u32 b) { return (ends(a) > ends(b)) - (ends(a) < ends(b)); });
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
  f64 farthest = 0, span[3];
  for (u32 k = 0; k < 3; k++) {
    result.size[k] = (u32)clamp(jsRound(e[k] / longest * target), fewest, target);
    // Two voxels beyond each face, per axis, so a thin axis keeps voxels inside the Mesh.
    const f64 margin = larger(larger(2 * e[k] / larger((f64)result.size[k] - 4, 1), single ? 2 * shell : 0), 1e-3);
    result.min[k] = low[k] - margin;
    result.max[k] = high[k] + margin;
    span[k] = result.max[k] - result.min[k];
    farthest = larger(farthest, larger(fabs(result.min[k]), fabs(result.max[k])));
  }
  result.maxDistance = jsHypot(span[0], span[1], span[2]);
  result.flags = single;

  const u32 nx = result.size[0], ny = result.size[1], nz = result.size[2];
  auto middleOf = [&](u32 ix, u32 iy, u32 iz, f64 p[3]) {
    p[0] = result.min[0] + ((ix + 0.5) / nx) * span[0];
    p[1] = result.min[1] + ((iy + 0.5) / ny) * span[1];
    p[2] = result.min[2] + ((iz + 0.5) / nz) * span[2];
  };
  /** What is looked at for a voxel whose nearest triangle is close to the last one's. */
  auto looksOf = [&](const Tree &tree) {
    u64 looks = 0;
    u32 near = 0, points = 0;
    for (u32 iz = 0; iz < nz; iz += sampleStep) {
      for (u32 iy = 0; iy < ny; iy += sampleStep) {
        for (u32 ix = 0; ix < nx; ix += sampleStep, points++) {
          f64 p[3];
          middleOf(ix, iy, iz, p);
          const u32 t = tree.nearest(p, near).triangle;
          if (t == none) continue;
          near = t;
          const u64 before = tree.looked;
          tree.nearest(p, near);
          looks += tree.looked - before;
        }
      }
    }
    return (f64)looks / points;
  };
  // Pieces of thin triangles that lie about are apart where the whole ones are not; those of a surface
  // are no more apart, and more to look at.
  Tree whole(vertices, farthest * 0x1p-46), cut(vertices, whole.slack);
  whole.grow(INFINITY);
  bool pieces = false;
  if (cut.cuts(longest / target)) {
    const f64 looks = looksOf(whole);
    if (looks > manyLooks) {
      cut.grow(longest / target);
      pieces = looksOf(cut) < looks;
    }
  }
  const Tree &tree = pieces ? cut : whole;
  Array<u32> voxels((u64)nx * ny * nz);
  u32 near = 0;
  for (u32 iz = 0; iz < nz; iz++) {
    for (u32 iy = 0; iy < ny; iy++) {
      for (u32 ix = 0; ix < nx; ix++) {
        f64 p[3];
        middleOf(ix, iy, iz, p);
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
