// Prototype: buildSectionDag of cluster-dag.ts with meshoptimizer linked in: one call per Section,
// positions and indices in, Clusters out, no copy per group.
#include <initializer_list>
#include <math.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#include "meshoptimizer.h"

#define EXPORT(n) __attribute__((export_name(#n))) extern "C"
using f64 = double;

namespace {
template <class T> struct Vec {
  T *data = nullptr;
  int n = 0, cap = 0;
  ~Vec() { free(data); }
  Vec() = default;
  Vec(const Vec &) = delete;
  T &operator[](int i) { return data[i]; }
  const T &operator[](int i) const { return data[i]; }
  void reserve(int c) {
    if (c <= cap) return;
    cap = c > cap * 2 ? c : cap * 2;
    data = (T *)realloc(data, (size_t)cap * sizeof(T));
  }
  void push(const T &v) {
    reserve(n + 1);
    data[n++] = v;
  }
  void resize(int c) {
    reserve(c);
    n = c;
  }
};

inline f64 hypot3(f64 a, f64 b, f64 c) {
  a = fabs(a); b = fabs(b); c = fabs(c);
  f64 m = a > b ? a : b;
  if (c > m) m = c;
  if (m == 0) return 0;
  f64 sum = 0, comp = 0;
  for (f64 v : {a, b, c}) {
    f64 n = v / m, s = n * n - comp, p = sum + s;
    comp = (p - sum) - s;
    sum = p;
  }
  return sqrt(sum) * m;
}

/** One Cluster as JS reads it: 26 words. */
struct Cluster {
  uint32_t vOff, tOff, vCount, tCount;  // tOff in bytes, into the shared arrays
  float cull[4], cone[4], lod[4], parent[4];
  float lodError, parentError;
  int32_t level, leaf, root, created, parentGroup, pad;  // 28 words
};

struct Dag {
  Vec<Cluster> clusters;
  Vec<uint32_t> verts;
  Vec<uint8_t> tris;
  int leafCount = 0;
};
Dag *dag = nullptr;

uint32_t expand(uint32_t v) {
  uint32_t x = v & 0x3ff;
  x = (x | (x << 16)) & 0x030000ff;
  x = (x | (x << 8)) & 0x0300f00f;
  x = (x | (x << 4)) & 0x030c30c3;
  return (x | (x << 2)) & 0x09249249;
}
uint32_t quant(f64 v) {
  f64 q = floor(v * 1023);
  return (uint32_t)(q < 0 ? 0 : q > 1023 ? 1023 : q);
}

struct Builder {
  const float *pos;
  int vertexCount;
  const uint32_t *remap;
  const uint8_t *cross;
  Vec<meshopt_Meshlet> ml;
  Vec<uint32_t> mv;
  Vec<uint8_t> mt;
  // Compacting a group: the group's vertices, in order of first use.
  uint32_t *local;
  Vec<uint32_t> verts;
  Vec<float> lpos;
  Vec<uint32_t> lidx;
  Vec<uint8_t> llock;

  void compact(const uint32_t *idx, int count) {
    verts.n = 0;
    lidx.resize(count);
    for (int i = 0; i < count; i++) {
      uint32_t v = idx[i];
      if (local[v] == ~0u) {
        local[v] = verts.n;
        verts.push(v);
      }
      lidx[i] = local[v];
    }
    lpos.resize(verts.n * 3);
    for (int i = 0; i < verts.n; i++) memcpy(&lpos[i * 3], pos + verts[i] * 3, 12);
    for (int i = 0; i < verts.n; i++) local[verts[i]] = ~0u;
  }

  /** Appends the Clusters of a triangle list; `lod` null for leaves. */
  void clusters(const uint32_t *idx, int count, int level, const float *lod, float lodError, int created) {
    if (count == 0) return;
    compact(idx, count);
    size_t bound = meshopt_buildMeshletsBound(count, 128, 64);
    ml.resize((int)bound);
    mv.resize(count);
    mt.resize(count);
    int n = (int)meshopt_buildMeshletsFlex(ml.data, mv.data, mt.data, lidx.data, count, lpos.data, verts.n, 12, 128, 64, 128, 0.25f, 2.0f);
    for (int i = 0; i < n; i++) {
      const meshopt_Meshlet &m = ml[i];
      meshopt_optimizeMeshlet(&mv[m.vertex_offset], &mt[m.triangle_offset], m.triangle_count, m.vertex_count);
      meshopt_Bounds b = meshopt_computeMeshletBounds(&mv[m.vertex_offset], &mt[m.triangle_offset], m.triangle_count, lpos.data, verts.n, 12);
      Cluster c;
      memset(&c, 0, sizeof c);
      c.vOff = dag->verts.n;
      c.tOff = dag->tris.n;
      c.vCount = m.vertex_count;
      c.tCount = m.triangle_count;
      dag->verts.resize(c.vOff + c.vCount);
      for (unsigned k = 0; k < m.vertex_count; k++) dag->verts[c.vOff + k] = verts[mv[m.vertex_offset + k]];
      dag->tris.resize(c.tOff + c.tCount * 3);
      memcpy(&dag->tris[c.tOff], &mt[m.triangle_offset], c.tCount * 3);
      memcpy(c.cull, b.center, 12);
      c.cull[3] = b.radius;
      memcpy(c.cone, b.cone_axis, 12);
      c.cone[3] = b.cone_cutoff;
      memcpy(c.lod, lod ? lod : c.cull, 16);
      memcpy(c.parent, c.lod, 16);
      c.lodError = lodError;
      c.parentError = -1;
      c.level = level;
      c.leaf = lod == nullptr;
      c.root = 1;
      c.created = created;
      dag->clusters.push(c);
    }
  }
};

struct Pair {
  int32_t owner, next;
};

/** partitionClusters: groups as runs of `out` ending at `ends`. */
void partition(Builder &b, const Vec<int> &frontier, Vec<int> &out, Vec<int> &ends) {
  const int n = frontier.n;
  out.n = ends.n = 0;
  if (n <= 4) {
    for (int i = 0; i < n; i++) out.push(i);
    ends.push(n);
    return;
  }
  auto F = [&](int i) -> Cluster & { return dag->clusters[frontier[i]]; };
  // Edges by canonical positions, each with the list of Clusters that own it.
  int tris = 0;
  for (int i = 0; i < n; i++) tris += F(i).tCount;
  uint32_t cap = 64;
  while (cap < (uint32_t)tris * 4) cap *= 2;
  struct Slot {
    uint32_t a, b;
    int32_t head, tail;
  };
  Slot *slots = (Slot *)malloc((size_t)cap * sizeof(Slot));
  memset(slots, 0xff, (size_t)cap * sizeof(Slot));
  Vec<Pair> owners;
  owners.reserve(tris * 3);
  Vec<uint32_t> keys;  // directed pairs (u, v) to count
  struct Adj {
    int32_t to, w;
  };
  for (int fi = 0; fi < n; fi++) {
    Cluster &c = F(fi);
    const uint32_t *v = &dag->verts[c.vOff];
    const uint8_t *t = &dag->tris[c.tOff];
    for (unsigned i = 0; i < c.tCount * 3; i += 3) {
      uint32_t p[3] = {b.remap[v[t[i]]], b.remap[v[t[i + 1]]], b.remap[v[t[i + 2]]]};
      for (int e = 0; e < 3; e++) {
        uint32_t x = p[e], y = p[(e + 1) % 3];
        if (x == y) continue;
        if (x > y) {
          uint32_t s = x;
          x = y;
          y = s;
        }
        uint32_t h = x * 2654435761u ^ y * 1597334677u;
        h ^= h >> 16;
        for (uint32_t s = h & (cap - 1);; s = (s + 1) & (cap - 1)) {
          Slot &k = slots[s];
          if (k.head < 0) k = {x, y, -1, -1};
          else if (k.a != x || k.b != y) continue;
          if (k.tail >= 0 && owners[k.tail].owner == fi) break;  // seen in this Cluster
          int at = owners.n;
          owners.push({fi, -1});
          if (k.head < 0) k.head = at;
          else owners[k.tail].next = at;
          k.tail = at;
          break;
        }
      }
    }
  }
  // Adjacency with counts: count pairs per Cluster, then merge equal ones.
  int32_t *deg = (int32_t *)calloc(n + 1, 4);
  for (uint32_t s = 0; s < cap; s++)
    for (int i = slots[s].head; i >= 0; i = owners[i].next)
      for (int j = owners[i].next; j >= 0; j = owners[j].next) {
        deg[owners[i].owner]++;
        deg[owners[j].owner]++;
      }
  int32_t *start = (int32_t *)malloc((n + 1) * 4);
  start[0] = 0;
  for (int i = 0; i < n; i++) start[i + 1] = start[i] + deg[i];
  int32_t *to = (int32_t *)malloc((size_t)(start[n] + 1) * 4);
  int32_t *fill = (int32_t *)malloc(n * 4);
  memcpy(fill, start, n * 4);
  for (uint32_t s = 0; s < cap; s++)
    for (int i = slots[s].head; i >= 0; i = owners[i].next)
      for (int j = owners[i].next; j >= 0; j = owners[j].next) {
        to[fill[owners[i].owner]++] = owners[j].owner;
        to[fill[owners[j].owner]++] = owners[i].owner;
      }
  free(slots);
  Adj *adj = (Adj *)malloc((size_t)(start[n] + 1) * sizeof(Adj));
  int32_t *adjAt = (int32_t *)malloc((n + 1) * 4);
  int32_t *mark = (int32_t *)malloc(n * 4);
  memset(mark, 0xff, n * 4);
  int total = 0;
  for (int i = 0; i < n; i++) {
    adjAt[i] = total;
    for (int k = start[i]; k < start[i + 1]; k++) {
      int v = to[k];
      if (mark[v] >= adjAt[i]) adj[mark[v]].w++;
      else {
        mark[v] = total;
        adj[total++] = {v, 1};
      }
    }
  }
  adjAt[n] = total;
  free(to);
  free(fill);

  f64 mn[3] = {INFINITY, INFINITY, INFINITY}, mx[3] = {-INFINITY, -INFINITY, -INFINITY};
  for (int i = 0; i < n; i++)
    for (int k = 0; k < 3; k++) {
      f64 v = F(i).cull[k];
      if (v < mn[k]) mn[k] = v;
      if (v > mx[k]) mx[k] = v;
    }
  f64 ext[3];
  for (int k = 0; k < 3; k++) ext[k] = mx[k] - mn[k] > 1e-6 ? mx[k] - mn[k] : 1e-6;
  f64 diag = hypot3(mx[0] - mn[0], mx[1] - mn[1], mx[2] - mn[2]);
  if (!(diag > 1e-6)) diag = 1e-6;
  // Morton order, by a radix-free sort on (code, index) packed in 64 bits.
  uint64_t *code = (uint64_t *)malloc(n * 8);
  for (int i = 0; i < n; i++) {
    const float *c = F(i).cull;
    uint32_t m = expand(quant((c[0] - mn[0]) / ext[0])) << 2 | expand(quant((c[1] - mn[1]) / ext[1])) << 1 | expand(quant((c[2] - mn[2]) / ext[2]));
    code[i] = (uint64_t)m << 32 | (uint32_t)i;
  }
  qsort(code, n, 8, [](const void *a, const void *b) {
    uint64_t x = *(const uint64_t *)a, y = *(const uint64_t *)b;
    return x < y ? -1 : x > y ? 1 : 0;
  });
  int32_t *order = (int32_t *)malloc(n * 4), *rank = (int32_t *)malloc(n * 4);
  for (int i = 0; i < n; i++) {
    order[i] = (int32_t)(code[i] & 0xffffffff);
    rank[order[i]] = i;
  }
  free(code);

  uint8_t *assigned = (uint8_t *)calloc(n, 1);
  int32_t *degree = (int32_t *)malloc(n * 4);
  for (int i = 0; i < n; i++) degree[i] = adjAt[i + 1] - adjAt[i];
  int32_t *shared = (int32_t *)calloc(n, 4);
  Vec<int> cands;
  Vec<int> members, gEnds;
  int remaining = n, firstOpen = 0;
  auto take = [&](int i) {
    members.push(i);
    assigned[i] = 1;
    remaining--;
    for (int k = adjAt[i]; k < adjAt[i + 1]; k++) degree[adj[k].to]--;
  };
  while (remaining > 0) {
    while (assigned[order[firstOpen]]) firstOpen++;
    int seed = -1, best = 0x7fffffff;
    for (int oi = firstOpen; oi < n; oi++) {
      int i = order[oi];
      if (assigned[i]) continue;
      if (degree[i] < best) {
        best = degree[i];
        seed = i;
        if (best <= 1) break;
      }
    }
    int from = members.n;
    take(seed);
    f64 sum[3] = {F(seed).cull[0], F(seed).cull[1], F(seed).cull[2]};
    while (members.n - from < 4 && remaining > 0) {
      int size = members.n - from;
      f64 cx = sum[0] / size, cy = sum[1] / size, cz = sum[2] / size;
      cands.n = 0;
      for (int g = from; g < members.n; g++)
        for (int k = adjAt[members[g]]; k < adjAt[members[g] + 1]; k++) {
          int v = adj[k].to;
          if (assigned[v]) continue;
          if (shared[v] == 0) cands.push(v);
          shared[v] += adj[k].w;
        }
      int pick = -1;
      if (cands.n > 0) {
        f64 bestScore = -INFINITY;
        for (int k = 0; k < cands.n; k++) {
          int v = cands[k];
          const float *p = F(v).cull;
          f64 score = 1000.0 * shared[v] - hypot3(p[0] - cx, p[1] - cy, p[2] - cz) / diag;
          if (score > bestScore || (score == bestScore && v < pick)) {
            bestScore = score;
            pick = v;
          }
        }
        for (int k = 0; k < cands.n; k++) shared[cands[k]] = 0;
      } else {
        f64 bestDist = INFINITY;
        for (int oi = firstOpen; oi < n; oi++) {
          int v = order[oi];
          if (assigned[v]) continue;
          const float *p = F(v).cull;
          f64 d = hypot3(p[0] - cx, p[1] - cy, p[2] - cz);
          if (d < bestDist || (d == bestDist && rank[v] < rank[pick])) {
            bestDist = d;
            pick = v;
          }
        }
      }
      take(pick);
      for (int k = 0; k < 3; k++) sum[k] += F(pick).cull[k];
    }
    gEnds.push(members.n);
  }

  // Absorb singleton groups into their best neighboring group.
  const int groups = gEnds.n;
  bool merge = false;
  int big = 0, single = 0;
  if (groups > 1) {
    for (int g = 0; g < groups; g++) (gEnds[g] - (g ? gEnds[g - 1] : 0) == 1 ? single : big)++;
    merge = big > 0 && single > 0;
  }
  if (!merge) {
    for (int i = 0; i < members.n; i++) out.push(members[i]);
    for (int g = 0; g < groups; g++) ends.push(gEnds[g]);
  } else {
    struct Node {
      int v, next;
    };
    Vec<Node> nodes;
    Vec<int> head, tail, size;
    for (int g = 0; g < groups; g++) {
      int s = g ? gEnds[g - 1] : 0;
      if (gEnds[g] - s == 1) continue;
      head.push(-1);
      tail.push(-1);
      size.push(0);
      for (int i = s; i < gEnds[g]; i++) {
        int at = nodes.n;
        nodes.push({members[i], -1});
        if (head[head.n - 1] < 0) head[head.n - 1] = at;
        else nodes[tail[tail.n - 1]].next = at;
        tail[tail.n - 1] = at;
        size[size.n - 1]++;
      }
    }
    for (int g = 0; g < groups; g++) {
      int s0 = g ? gEnds[g - 1] : 0;
      if (gEnds[g] - s0 != 1) continue;
      int s = members[s0];
      for (int k = adjAt[s]; k < adjAt[s + 1]; k++) shared[adj[k].to] = adj[k].w;
      int bestG = 0, bestShared = -1;
      f64 bestDist = INFINITY;
      const float *sc = F(s).cull;
      for (int gi = 0; gi < head.n; gi++) {
        int sh = 0;
        f64 gx = 0, gy = 0, gz = 0;
        for (int i = head[gi]; i >= 0; i = nodes[i].next) {
          int u = nodes[i].v;
          sh += shared[u];
          gx += F(u).cull[0];
          gy += F(u).cull[1];
          gz += F(u).cull[2];
        }
        f64 d = hypot3(sc[0] - gx / size[gi], sc[1] - gy / size[gi], sc[2] - gz / size[gi]);
        if (sh > bestShared || (sh == bestShared && d < bestDist)) {
          bestShared = sh;
          bestDist = d;
          bestG = gi;
        }
      }
      for (int k = adjAt[s]; k < adjAt[s + 1]; k++) shared[adj[k].to] = 0;
      int at = nodes.n;
      nodes.push({s, -1});
      nodes[tail[bestG]].next = at;
      tail[bestG] = at;
      size[bestG]++;
    }
    for (int gi = 0; gi < head.n; gi++) {
      for (int i = head[gi]; i >= 0; i = nodes[i].next) out.push(nodes[i].v);
      ends.push(out.n);
    }
  }
  for (void *p : {(void *)deg, (void *)start, (void *)adj, (void *)adjAt, (void *)mark, (void *)order, (void *)rank, (void *)assigned, (void *)degree, (void *)shared})
    free(p);
}

void mergeSpheres(const Vec<int> &children, float *out) {
  Vec<float> centers, radii;
  for (int i = 0; i < children.n; i++) {
    const float *s = dag->clusters[children[i]].lod;
    for (int k = 0; k < 3; k++) centers.push(s[k]);
    radii.push(s[3]);
  }
  meshopt_Bounds m = meshopt_computeSphereBounds(centers.data, children.n, 12, radii.data, 4);
  memcpy(out, m.center, 12);
  float r = m.radius;
  for (int i = 0; i < children.n; i++) {
    const float *s = dag->clusters[children[i]].lod;
    f64 needed = hypot3((f64)s[0] - out[0], (f64)s[1] - out[1], (f64)s[2] - out[2]) + s[3];
    if (needed > r) r = (float)(needed * (1 + 1e-6) + 1e-6);
  }
  out[3] = r;
}
}  // namespace

EXPORT(position_remap) void position_remap(uint32_t *out, const float *pos, int vertexCount) {
  meshopt_generatePositionRemap(out, pos, vertexCount, 12);
}

/** Builds one Section's DAG; then dag_* read it until the next call. Returns the leaf count. */
EXPORT(dag_build)
int dag_build(const float *pos, int vertexCount, const uint32_t *indices, int indexCount, const uint32_t *remap, const uint8_t *cross) {
  delete dag;
  dag = new Dag;
  Builder b;
  b.pos = pos;
  b.vertexCount = vertexCount;
  b.remap = remap;
  b.cross = cross;
  b.local = (uint32_t *)malloc((size_t)vertexCount * 4);
  memset(b.local, 0xff, (size_t)vertexCount * 4);
  b.clusters(indices, indexCount, 0, nullptr, 0, 0);
  dag->leafCount = dag->clusters.n;
  Vec<int> frontier, next, groups, ends, children;
  for (int i = 0; i < dag->clusters.n; i++) frontier.push(i);
  int32_t *seen = (int32_t *)malloc((size_t)vertexCount * 4), *count = (int32_t *)calloc(vertexCount, 4);
  memset(seen, 0xff, (size_t)vertexCount * 4);
  int stamp = 0, nextGroup = 1;
  Vec<uint32_t> idx, result;
  Vec<uint8_t> lock;
  for (int level = 0; level < 12 && frontier.n > 1; level++) {
    partition(b, frontier, groups, ends);
    Vec<uint32_t> touched;
    for (int g = 0, i = 0; g < ends.n; g++) {
      stamp++;
      for (; i < ends[g]; i++) {
        const Cluster &c = dag->clusters[frontier[groups[i]]];
        for (unsigned k = 0; k < c.vCount; k++) {
          uint32_t p = remap[dag->verts[c.vOff + k]];
          if (seen[p] == stamp) continue;
          seen[p] = stamp;
          if (count[p]++ == 0) touched.push(p);
        }
      }
    }
    next.n = 0;
    for (int g = 0, i = 0; g < ends.n; g++) {
      children.n = idx.n = 0;
      for (; i < ends[g]; i++) children.push(frontier[groups[i]]);
      for (int c = 0; c < children.n; c++) {
        const Cluster &k = dag->clusters[children[c]];
        for (unsigned t = 0; t < k.tCount * 3; t++) idx.push(dag->verts[k.vOff + dag->tris[k.tOff + t]]);
      }
      if (idx.n == 0) continue;
      b.compact(idx.data, idx.n);
      lock.resize(b.verts.n);
      for (int v = 0; v < b.verts.n; v++) {
        uint32_t p = remap[b.verts[v]];
        lock[v] = count[p] > 1 || cross[p] == 1;
      }
      int target = (int)floor((idx.n / 3) * 0.5) * 3;
      if (target < 3) target = 3;
      result.resize(idx.n);
      float err = 0;
      int got = (int)meshopt_simplifyWithAttributes(result.data, b.lidx.data, idx.n, b.lpos.data, b.verts.n, 12, nullptr, 0, nullptr, 0, lock.data, target, 1e30f,
                                                    meshopt_SimplifySparse | meshopt_SimplifyErrorAbsolute | meshopt_SimplifyLockBorder | meshopt_SimplifyRegularize, &err);
      if (got == 0 || got >= (int)floor(idx.n * 0.85)) continue;
      for (int k = 0; k < got; k++) result[k] = b.verts[result[k]];
      float sphere[4];
      mergeSpheres(children, sphere);
      f64 maxErr = 0;
      for (int c = 0; c < children.n; c++)
        if (dag->clusters[children[c]].lodError > maxErr) maxErr = dag->clusters[children[c]].lodError;
      f64 e = isfinite(err) && err > 0 ? err : 0;
      float groupError = (float)(maxErr + e > maxErr ? maxErr + e : maxErr);
      int id = nextGroup++;
      for (int c = 0; c < children.n; c++) {
        Cluster &k = dag->clusters[children[c]];
        memcpy(k.parent, sphere, 16);
        k.parentError = groupError;
        k.root = 0;
        k.parentGroup = id;
      }
      int from = dag->clusters.n;
      b.clusters(result.data, got, level + 1, sphere, groupError, id);
      for (int k = from; k < dag->clusters.n; k++) next.push(k);
    }
    for (int k = 0; k < touched.n; k++) count[touched[k]] = 0;
    frontier.n = 0;
    for (int k = 0; k < next.n; k++) frontier.push(next[k]);
  }
  free(seen);
  free(count);
  free(b.local);
  return dag->leafCount;
}
EXPORT(dag_count) int dag_count() { return dag->clusters.n; }
EXPORT(dag_clusters) void *dag_clusters() { return dag->clusters.data; }
EXPORT(dag_verts) void *dag_verts() { return dag->verts.data; }
EXPORT(dag_vert_count) int dag_vert_count() { return dag->verts.n; }
EXPORT(dag_tris) void *dag_tris() { return dag->tris.data; }
EXPORT(dag_tri_bytes) int dag_tri_bytes() { return dag->tris.n; }
