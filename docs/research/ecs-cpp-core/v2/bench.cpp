// kind:n:rows[:k] threads [steps]: the same loads as the Flecs bench, over our core, in C++ alone
#include ECS
#ifndef __wasm__
#include <sys/mman.h>
#include <linux/futex.h>
#include <sys/syscall.h>
#include <unistd.h>
#include <pthread.h>
#include <time.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <atomic>
#include <algorithm>
#endif
#ifdef __wasm__
extern "C" { [[clang::import_module("env"), clang::import_name("now")]] double now(); [[clang::import_module("env"), clang::import_name("fail")]] void fail_(u32); }
extern "C" void *memcpy(void *d, const void *s, __SIZE_TYPE__ n) { return __builtin_memcpy(d, s, n); }
extern "C" void *memset(void *d, int c, __SIZE_TYPE__ n) { return __builtin_memset(d, c, n); }
static int strcmp(const char *a, const char *b) { while (*a && *a == *b) a++, b++; return *a - *b; }
static int strncmp(const char *a, const char *b, int n) { while (n && *a && *a == *b) a++, b++, n--; return n ? *a - *b : 0; }
struct Atom { u32 v; u32 load(int = 0) { return __atomic_load_n(&v, __ATOMIC_SEQ_CST); } void store(u32 x) { __atomic_store_n(&v, x, __ATOMIC_SEQ_CST); } u32 fetch_add(u32 x, int = 0) { return __atomic_fetch_add(&v, x, __ATOMIC_SEQ_CST); } u32 fetch_sub(u32 x, int = 0) { return __atomic_fetch_sub(&v, x, __ATOMIC_SEQ_CST); }
  bool compare_exchange_weak(u32 &e, u32 x, int = 0) { return __atomic_compare_exchange_n(&v, &e, x, true, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST); } };
#define RELAX()
static void wait_(Atom *a, u32 v) { __builtin_wasm_memory_atomic_wait32((int *)&a->v, v, -1); }
static void wake_(Atom *a) { __builtin_wasm_memory_atomic_notify((int *)&a->v, 1u << 30); }
static void *grow_(void *p, u32 old, u32 bytes) { u32 to = reserve(header(), bytes); memcpy(at_<char>(to), p, old); return at_<char>(to); }
#else
#include <immintrin.h>
struct Atom { std::atomic<u32> a; u32 load(int = 0) { return a.load(std::memory_order_acquire); } void store(u32 x) { a.store(x); } u32 fetch_add(u32 x, int = 0) { return a.fetch_add(x); } u32 fetch_sub(u32 x, int = 0) { return a.fetch_sub(x); } bool compare_exchange_weak(u32 &e, u32 x, int = 0) { return a.compare_exchange_weak(e, x); } };
#define RELAX() _mm_pause()
static void wait_(Atom *a, u32 v) { syscall(SYS_futex, (u32 *)a, FUTEX_WAIT_PRIVATE, v, 0, 0, 0); }
static void wake_(Atom *a) { syscall(SYS_futex, (u32 *)a, FUTEX_WAKE_PRIVATE, 1 << 30, 0, 0, 0); }
static void *grow_(void *p, u32, u32 bytes) { return realloc(p, bytes); }
static void fail_(u32 s) { fprintf(stderr, "status %u\n", s); exit(1); }
#endif
enum { T, G, V, CH, TAG0, HEAVY = TAG0 + 12, COMPS };
static const u32 STRIDE[COMPS] = {12, 12, 3, 2, 0,0,0,0,0,0,0,0,0,0,0,0, 1};
static u32 ROWS = 256, tick = 1;
static u32 archCount;
static u32 masksOf[4096];
static u32 roundUp(u32 a, u32 n) { return (n + a - 1) / a * a; }
static int findArch(u32 mask) { for (u32 i = 0; i < archCount; i++) if (masksOf[i] == mask) return i; return -1; }
static u32 archOf(u32 mask) {
  if (mask & (1 << T)) mask |= 1 << G;
  int f = findArch(mask); if (f >= 0) return f;
  Header &h = header(); u32 id = archCount++; masksOf[id] = mask;
  Archetype &a = h.archetypes[id]; u32 n = __builtin_popcount(mask);
  a.columns.a = reserve(h, n * 8 + COMPS * 4); a.slots.a = a.columns.a + n * 8; a.count = n;
  u32 end = ROWS * 8 + n * 4, s = 0;
  for (u32 c = 0; c < COMPS; c++) if (mask >> c & 1) {
    end = roundUp(16, end); a.columns[s * 2] = end; a.columns[s * 2 + 1] = STRIDE[c]; a.slots[c] = s + 1;
    if (c == T) a.transform = end, a.transformTick = ROWS * 8 + s * 4;
    if (c == G) a.global = end, a.globalTick = ROWS * 8 + s * 4;
    if (c == CH) a.childOfTick = ROWS * 8 + s * 4;
    end += ROWS * STRIDE[c] * 4; s++; }
  a.bytes = roundUp(16, end);
  static u32 sizes[4096], ns; u32 k = 0; while (k < ns && sizes[k] != a.bytes) k++; if (k == ns) sizes[ns++] = a.bytes; a.size = k;
  return id;
}
// ---- Commands recorded by C++
struct Buf { u32 base, used, room, spawned; };
static u32 *grow(Buf &b, u32 n) { if (b.used + n > b.room) { u32 room = (b.used + n) * 2; u32 to = reserve(header(), room * 4); memcpy(at_<u32>(to), at_<u32>(b.base), b.used * 4); b.base = to; b.room = room; } return at_<u32>(b.base) + b.used; }
static u32 spawnT(Buf &b, f32 x, f32 y, f32 z, const f32 *vel, u32 bits) {
  u32 *p = grow(b, 2 + 13 + 4 + 12), *q = p + 2; u32 n = 1;
  *q++ = T | HAS; f32 *t = (f32 *)q; memset(t, 0, 48); t[0] = x; t[1] = y; t[2] = z; q += 12;
  if (vel) { *q++ = V | HAS; memcpy(q, vel, 12); q += 3; n++; }
  for (u32 i = 0; i < 12; i++) if (bits >> i & 1) *q++ = TAG0 + i, n++;
  p[0] = SPAWN + n * 256; p[1] = q - p; b.used += q - p; return b.spawned++;
}
static void despawnE(Buf &b, f64 e) { u32 *p = grow(b, 4); p[0] = DESPAWN; p[1] = 4; p[2] = (u32)(uint64_t)e; p[3] = (u32)((uint64_t)e >> 32); b.used += 4; }
static void changeTag(Buf &b, f64 e, u32 c, bool add) { u32 *p = grow(b, 5); p[0] = add ? INSERT : REMOVE; p[1] = 5; p[2] = (u32)(uint64_t)e; p[3] = (u32)((uint64_t)e >> 32); p[4] = c; b.used += 5; }
static void roomForFree(u32 more) {
  Header &h = header(); u32 count = h.freeTail - h.freeHead, size = h.freeMask + 1; if (!h.free) size = 0;
  if (count + more <= size) return; u32 want = 64; while (want < count + more) want *= 2;
  u32 to = reserve(h, want * 4); for (u32 i = 0; i < count; i++) at_<u32>(to)[i] = h.free[(h.freeHead + i) & h.freeMask];
  h.free.a = to; h.freeHead = 0; h.freeTail = count; h.freeMask = want - 1;
}
static u32 realsRoom;
static void replayBuf(Buf &b) {
  if (!b.used) return; Header &h = header(); roomForFree(b.used);
  if (realsRoom < b.spawned) { realsRoom = b.spawned * 2; h.reals.a = reserve(h, realsRoom * 8); }
  h.realCount = 0; h.position = 0;
  for (;;) { u32 s = replay(b.base, b.used, tick); if (s == DONE) break;
    u32 *c = at_<u32>(b.base) + h.position;
    if (s == NEED_LIST) { u32 n = c[0] >> 8, m = 0; u32 *v = c + 2; for (u32 i = 0; i < n; i++) { m |= 1u << (*v & ~HAS); v += 1 + (*v & HAS ? STRIDE[*v & ~HAS] : 0); } learnList(h.argument, addressOf(c + 2), n, archOf(m)); }
    else if (s == NEED_FREE) roomForFree(1);
    else if (s == NEED_LOCATION) { u32 base = reserve(h, h.pageBytes); h.locations[h.argument >> h.shift].a = base; }
    else if (s == NEED_TRANSITION) { u32 e = c[2]; if (c[3] == ~0u) e = h.reals[e][0]; u32 from = locationOf(h, e).archetype, dense = c[4] & ~HAS; bool rm = (c[0] & 255) == REMOVE;
      u32 m = masksOf[from]; m = rm ? m & ~(1u << dense) : m | 1u << dense; u32 at = h.argument, to = archOf(m);
      Transition &t = *at_<Transition>(at); Archetype &A = h.archetypes[from], &B = h.archetypes[to]; t.from = from + 1; t.key = dense * 2 + rm; t.to = to; t.kept = t.gained = 0;
      t.pairs.a = reserve(h, COMPS * 8); t.slots.a = reserve(h, COMPS * 4);
      for (u32 i = 0; i < COMPS; i++) { if (A.slots[i] && B.slots[i]) { t.pairs[t.kept][0] = A.slots[i] - 1; t.pairs[t.kept++][1] = B.slots[i] - 1; } else if (B.slots[i]) t.slots[t.gained++] = B.slots[i] - 1; } }
    else fail_(s * 1000000 + (c[0] & 255) * 10000 + h.archetypes[0].slow * 1000 + archCount * 100 + h.realCount); }
  b.used = b.spawned = 0;
}
// ---- Queries: what ran last, the Archetypes that match, and their Slices
struct Query { u32 need, not_; u32 lastRun = 0, ran = 0; u32 seen = 0; u32 n = 0; u32 ids[4096]; };
static void match(Query &q) { for (; q.seen < archCount; q.seen++) if ((masksOf[q.seen] & q.need) == q.need && !(masksOf[q.seen] & q.not_)) q.ids[q.n++] = q.seen; }
struct Slice { u32 archetype, chunk, from, to; };
struct Slices { Slice *s = 0; u32 n = 0, room = 0, structure = ~0u; };
static void slicesOf(Query &q, Slices &s, u32 parts) {
  match(q); Header &h = header(); if (s.structure == h.structure) return; s.structure = h.structure; s.n = 0;
  u32 chunks = 0; for (u32 i = 0; i < q.n; i++) chunks += h.archetypes[q.ids[i]].chunkCount;
  while (parts > 1 && chunks * parts > 512) parts--;
  for (u32 i = 0; i < q.n; i++) { Archetype &a = h.archetypes[q.ids[i]]; for (u32 k = 0; k < a.chunkCount; k++) { u32 c = a.chunks[k], len = h.chunks[c].length; u32 p = parts < len ? parts : len;
    for (u32 j = 0; j < p; j++) { if (s.n == s.room) { u32 was = s.room; s.room = was ? was * 2 : 64; s.s = (Slice *)grow_(s.s, was * sizeof(Slice), s.room * sizeof(Slice)); }; s.s[s.n++] = {q.ids[i], c, len * j / p, len * (j + 1) / p}; } } }
}
// ---- Threads that take the next Slices as they get free
static int threads;
typedef void (*Job)(u32 from, u32 to, int thread);
static Atom epoch, nextAt, busy; static Job job; static u32 jobN, grain;
static void work(int th) { for (;;) { u32 at = nextAt.load(); if (at >= jobN) return;
    u32 left = jobN - at, take = left / (threads * 4); if (take < grain) take = grain; if (take > left) take = left;
    if (nextAt.compare_exchange_weak(at, at + take)) job(at, at + take, th); } }
static void workerLoop(int th) { u32 seen = 0;
  for (;;) { int spins = 0; while (epoch.load() == seen) { if (++spins < 4000) RELAX(); else wait_(&epoch, seen); }
    seen = epoch.load(); work(th); busy.fetch_sub(1); } }
static void parallel(u32 n, u32 g, Job f) {
  if (threads <= 1 || n <= g) { if (n) f(0, n, 0); return; }
  job = f; jobN = n; grain = g; nextAt.store(0); busy.store(threads - 1); epoch.fetch_add(1); wake_(&epoch);
  work(0); while (busy.load()) RELAX();
}
#ifndef __wasm__
static void *worker(void *p) { workerLoop((int)(intptr_t)p); return 0; }
#endif
// ---- the Systems
static char kind[16]; static int N, R, K = 1;
static u32 stackOf[64];
static Query qMove{1 << T | 1 << V, 0}, qRoots{1 << T | 1 << G, 1 << CH}, qVel{1 << V, 0}, qHeavy{1 << HEAVY, 0};
static Slices sMove, sRoots, sVel;
static Slice *cur; static u32 movedLast, movedRan;
static inline f32 *col(u32 c, u32 comp) { Header &h = header(); Chunk &k = h.chunks[c]; Archetype &a = h.archetypes[k.archetype]; return at_<f32>(k.base + a.columns[(a.slots[comp] - 1) * 2]); }
static inline u32 *tickAt(u32 c, u32 comp) { Header &h = header(); Chunk &k = h.chunks[c]; return ticksOf(h, k.base) + h.archetypes[k.archetype].slots[comp] - 1; }
static void move(u32 from, u32 to, int) { for (; from < to; from++) { Slice &s = cur[from]; f32 *t = col(s.chunk, T), *v = col(s.chunk, V); u32 *m = tickAt(s.chunk, T); if (*m != tick) *m = tick;
    for (u32 i = s.from; i < s.to; i++) { t[i * 12] += v[i * 3] * 0.016; t[i * 12 + 1] += v[i * 3 + 1] * 0.016; } } }
static u32 rootsLast, rootsRan;
static void placeJob(u32 from, u32 to, int th) { Header &h = header(); for (; from < to; from++) { Slice &s = cur[from]; u32 base = h.chunks[s.chunk].base; Archetype &a = h.archetypes[s.archetype];
    u32 dirty = changed(base, a.transformTick, rootsRan, rootsLast); if (dirty) { u32 *m = tickAt(s.chunk, G); if (*m != tick) *m = tick; }
    if (dirty) propagate(base, s.archetype, s.from, s.to, 1, tick, rootsRan, rootsLast, rootsRan, rootsLast, stackOf[th], 4096); } }
static Buf *bufs; static u32 nbufs;
struct Rec { u32 th, base, used, spawned; };
static void toggle(u32 from, u32 to, int) { for (; from < to; from++) { Slice &s = cur[from]; bool on = masksOf[s.archetype] >> (TAG0 + 11) & 1; f64 *e = at_<f64>(header().chunks[s.chunk].base); Buf &b = bufs[from]; for (u32 i = s.from; i < s.to; i++) changeTag(b, e[i], TAG0 + 11, !on); } }
static void someJob(u32 from, u32 to, int) { bool all = kind[0] == 'c'; for (; from < to; from++) { Slice &s = cur[from]; f64 *e = at_<f64>(header().chunks[s.chunk].base); f32 *v = col(s.chunk, V); Buf &b = bufs[from];
    for (u32 i = s.from; i < s.to; i++) { if (!all && (u32)(uint64_t)e[i] % K) continue; f32 n[3] = {v[i * 3], 1, 0}; despawnE(b, e[i]); spawnT(b, 0, 0, 0, n, all ? (u32)(uint64_t)e[i] % 300 : (u32)(v[i * 3] * 40)); } } }
static void sliced(Job f) { slicesOf(qVel, sVel, 1); cur = sVel.s; u32 n = sVel.n; static u32 have;
  if (n > have) { bufs = (Buf *)grow_(bufs, have * sizeof(Buf), n * sizeof(Buf)); for (; have < n; have++) bufs[have] = {reserve(header(), 256 * 4 * 48), 0, 256 * 48, 0}; }
  parallel(n, 1, f); for (u32 i = 0; i < n; i++) replayBuf(bufs[i]); }
static Buf all;
static void spawnAll() { bool flat = !strncmp(kind, "flat", 4); int a = flat ? 1 : N, r = flat ? N : R; for (int i = 0; i < a; i++) for (int j = 0; j < r; j++) { f32 v[3] = {(f32)(i % 7), 1, 0}; spawnT(all, j, i, 0, v, flat ? 0 : i); } }
static void is_linkChild(u32 child, u32 parent) { // ChildOf goes by the slow path in the engine: here as world.ts does it, once at the start
  Header &h = header(); Location &c = locationOf(h, child), &p = locationOf(h, parent);
  if (c.prev) locationOf(h, c.prev - 1).next = c.next; else h.firstRoot = c.next; if (c.next) locationOf(h, c.next - 1).prev = c.prev; else h.lastRoot = c.prev;
  Buf b = all; b.used = 0; all.used = 0; u32 *q = grow(all, 7); q[0] = INSERT; q[1] = 7; q[2] = child; q[3] = c.generation; q[4] = CH | HAS; q[5] = parent; q[6] = p.generation; all.used = 7; replayBuf(all);
  c.prev = p.last; c.next = 0; if (p.last) locationOf(h, p.last - 1).next = child + 1; else p.first = child + 1; p.last = child + 1;
}
static u32 spawnNow(f32 x, f32 y, f32 z, const f32 *v) { all.used = all.spawned = 0; spawnT(all, x, y, z, v, 0); replayBuf(all); return header().reals[0][0]; }
static bool is(const char *s) { return !strcmp(kind, s); }
#ifndef __wasm__
static double now();
#endif
static double tMove, tPlace;
static void step() {
  double t0 = now(); tick++; if (!is("flatstill") && !is("treestill")) { slicesOf(qMove, sMove, 1); cur = sMove.s; parallel(sMove.n, 1, move); }
  tMove += now() - t0;
  if (is("cmd")) { tick++; match(qVel); Header &h = header(); for (u32 i = 0; i < qVel.n; i++) { Archetype &a = h.archetypes[qVel.ids[i]]; for (u32 k = 0; k < a.chunkCount; k++) { Chunk &c = h.chunks[a.chunks[k]]; f64 *e = at_<f64>(c.base); for (u32 r = 0; r < c.length; r++) despawnE(all, e[r]); } } spawnAll(); replayBuf(all); }
  tick++; slicesOf(qRoots, sRoots, 32); cur = sRoots.s; rootsRan = rootsLast != 0; double t1 = now(); parallel(sRoots.n, 1, placeJob); tPlace += now() - t1; rootsLast = tick;
  if (is("tog")) { tick++; sliced(toggle); tick++; }
  if (is("some") || is("cmds")) { tick++; sliced(someJob); tick++; }
}

static void setupAt(u32 heap0) {
  Header &h = header();
  h.heap = (heap0 + 63) & ~63u; h.pageBytes = 1 << 20; h.rows = ROWS; h.shift = 15; h.mask = 32767; h.chunkLimit = 1 << 18;
  h.chunks.a = reserve(h, h.chunkLimit * 16); h.archetypes.a = reserve(h, 4096 * sizeof(Archetype)); h.locations.a = reserve(h, 4096 * 4); h.sizes.a = reserve(h, 4096 * 8);
  h.strides.a = reserve(h, COMPS * 4); for (u32 i = 0; i < COMPS; i++) h.strides[i] = STRIDE[i]; h.lists.a = reserve(h, LISTS * sizeof(SpawnList)); h.transitions.a = reserve(h, TRANSITIONS * 32);
  h.masks[0] = h.masks[1] = h.masks[2] = h.masks[3] = 0x3f800000;
  for (int i = 0; i < 64; i++) stackOf[i] = reserve(h, 4096 * 12); all = {reserve(h, 1024), 0, 256, 0};
  if (is("tree") || is("treestill") || is("wide")) { int wide = is("wide"), roots = wide ? 20 : N / 10, k = wide ? N / 20 : 10;
    for (int i = 0; i < roots; i++) { f32 ve[3] = {(f32)(i % 7), 1, 0}; u32 p = spawnNow(0, 0, 0, ve), root = p; for (int j = 1; j < k; j++) { u32 e = spawnNow(wide ? j % 10 : j, 1, 0, 0); is_linkChild(e, wide ? root : p); p = e; } } }
  else { spawnAll(); replayBuf(all); }
}
static double S[4];
static void sums() { Header &h = header(); double *s = S;  Query q{1 << T | 1 << G, 0}; match(q);
    for (u32 i = 0; i < q.n; i++) { Archetype &a = h.archetypes[q.ids[i]]; for (u32 k = 0; k < a.chunkCount; k++) { u32 id = a.chunks[k]; f32 *g = col(id, G); for (u32 r = 0; r < h.chunks[id].length; r++, g += 12) s[0]++, s[1] += g[3], s[2] += g[7], s[3] += g[0] + g[5] + g[10]; } }
}
#ifdef __wasm__
extern "C" char __heap_base;
EXPORT("reserve") u32 reserveFor(u32 n) { return reserve(header(), n); }
EXPORT("split") double split(int k) { return k ? tPlace : tMove; }
EXPORT("step") void stepOnce() { step(); }
EXPORT("serve") void serve(int th) { workerLoop(th); }
EXPORT("sums") double *sumsOf() { sums(); return S; }
EXPORT("kindAt") char *kindAt() { return kind; }
EXPORT("init") void init(u32 k, int n, int r, int kk, int t) { for (int i = 0; i < 12; i++) kind[i] = ((char *)(__SIZE_TYPE__)k)[i]; N = n; R = r; K = kk; threads = t; setupAt((u32)(__SIZE_TYPE__)&__heap_base); }
#else
static double now() { timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1e3 + t.tv_nsec / 1e6; }
int main(int c, char **v) {
  M = (char *)mmap(0, 1ull << 32, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
#ifdef HUGE
  madvise(M, 1ull << 32, MADV_HUGEPAGE);
#endif
  sscanf(v[1], "%15[^:]:%d:%d:%d", kind, &N, &R, &K); threads = atoi(v[2]); setupAt(65536);
  for (int i = 1; i < threads; i++) { pthread_t t; pthread_create(&t, 0, worker, (void *)(intptr_t)i); }
  if (c > 3) { for (int i = 0; i < atoi(v[3]); i++) step(); sums(); printf("%.0f %.6g %.6g %.6g\n", S[0], S[1], S[2], S[3]); fflush(stdout); _Exit(0); }
  double end = now() + 1200; int n = 0; while (now() < end || n < 60) { step(); n++; }
  static double D[200]; for (int i = 0; i < 200; i++) { double t = now(); step(); D[i] = now() - t; }
  std::sort(D, D + 200); if (getenv("SPLIT")) fprintf(stderr, "move %.4f place %.4f\n", tMove / (n + 200), tPlace / (n + 200)); printf("%.4f\n", D[100]); fflush(stdout); _Exit(0);
}
#endif
