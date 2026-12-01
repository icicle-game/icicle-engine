#include "ecs_rz.cpp"
#include <sys/mman.h>
#include <sanitizer/asan_interface.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <vector>
#include <bit>
typedef uint64_t u64;
static void unpoison(u32 a, u32 n) { __asan_unpoison_memory_region(M + a, n); }
static u64 S; static u32 rnd(u32 n) { S ^= S << 13; S ^= S >> 7; S ^= S << 17; return (u32)((S >> 11) % n); }
enum { COMPS = 60, T = 3, G = 7, CH = 11 };
static u32 STR[COMPS]; static u64 req[COMPS]; static u32 ROWS;
static std::map<u64, u32> arch; static std::vector<u64> masks; static std::map<u32, u32> sizes;
static u32 R(u32 bytes) { u32 a = reserve(header(), bytes); memset(M + a, 0, bytes); return a; }
static u32 archOf(u64 m) {
  for (u32 c = 0; c < COMPS; c++) if (m >> c & 1) m |= req[c];
  for (u32 c = 0; c < COMPS; c++) if (m >> c & 1) m |= req[c];
  auto f = arch.find(m); if (f != arch.end()) return f->second;
  u32 id = masks.size(); if (id >= 60000) exit(0); masks.push_back(m); arch[m] = id; Header &h = header(); Archetype &a = h.archetypes[id];
  u32 n = std::popcount(m); u32 own = R(n * 8 + COMPS * 4); a.columns.a = own; a.slots.a = own + n * 8; a.count = n;
  u32 end = ROWS * 8 + n * 4, s = 0;
  for (u32 c = 0; c < COMPS; c++) if (m >> c & 1) { end = (end + 15) & ~15u; a.columns[s * 2] = end; a.columns[s * 2 + 1] = STR[c]; a.slots[c] = s + 1;
    if (c == T) a.transform = end, a.transformTick = ROWS * 8 + s * 4; if (c == G) a.global = end, a.globalTick = ROWS * 8 + s * 4; if (c == CH) a.childOf = end, a.childOfTick = ROWS * 8 + s * 4;
    end += ROWS * STR[c] * 4; s++; }
  a.bytes = (end + 15) & ~15u; a.slow = rnd(60) == 0; a.slow = 0; auto z = sizes.emplace(a.bytes, (u32)sizes.size()); a.size = z.first->second; return id;
}
int main(int c, char **v) {
  u64 from = atoll(v[1]), to = atoll(v[2]);
  M = (char *)mmap((char *)0x10000000000, 1ull << 32, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
  for (u64 seed = from; seed <= to; seed++) {
    madvise(M, 1ull << 32, MADV_DONTNEED); S = seed * 0x9E3779B97F4A7C15ull | 1; arch.clear(); masks.clear(); sizes.clear();
    __asan_poison_memory_region(M, 1u << 30); unpoison(1024, sizeof(Header));
    ROWS = 1u << rnd(9); u32 tick = rnd(2) ? 1 : 0xfffffff0u; Header &h = header(); h = {}; h.heap = 65536; h.rows = ROWS; h.pageBytes = rnd(2) ? 16 : 1 << 16; h.chunkLimit = 1 << 18;
    for (u32 i = 0; i < COMPS; i++) { STR[i] = rnd(3) ? rnd(14) : rnd(6) ? 0 : rnd(200); req[i] = rnd(6) ? 0 : 1ull << rnd(COMPS); if (req[i] >> CH & 1) req[i] = 0; } STR[T] = STR[G] = 12; STR[CH] = 2; req[T] = 1ull << G; req[G] = req[CH] = 0;
    h.chunks.a = R(h.chunkLimit * 16); h.archetypes.a = R(65536 * 128); h.sizes.a = R(65536 * 8); h.strides.a = R(COMPS * 4); for (u32 i = 0; i < COMPS; i++) h.strides[i] = STR[i] | (i == CH ? HAS : 0);
    h.lists.a = R(1024 * sizeof(SpawnList)); h.transitions.a = R(4096 * sizeof(Transition)); h.shift = 3 + rnd(8); h.mask = (1u << h.shift) - 1; h.locations.a = R(65536 * 4);
    u32 freeSize = 0, ringStart = rnd(2) ? 0xffffff00u : 0; h.freeHead = h.freeTail = ringStart;
    u32 stackAt = R(12 * 4096);
    std::map<u32, std::pair<u32, u64>> model; std::vector<u32> liveIdx;
    for (u32 step = 0; step < 30; step++, tick++) {
      std::vector<u32> code; u32 spawned = 0, N = rnd(1500);
      for (u32 k = 0; k < N; k++) {
        u32 op = rnd(8), at = code.size();
        auto target = [&]() { if (spawned && rnd(3) == 0) { code.push_back(rnd(spawned)); code.push_back(~0u); } else { u32 i = h.indices ? rnd(h.indices + 3) : 0; code.push_back(i); bool al = false; if (i < h.indices) { Location &l = locationOf(h, i); Chunk &c = h.chunks[l.chunk]; al = c.length > l.row && c.archetype == l.archetype && (u32)(u64)at_<f64>(c.base)[l.row] == i; } code.push_back(i < h.indices ? locationOf(h, i).generation - !al : 0); } };
        auto value = [&](u32 id, bool has) { code.push_back(id | (has && STR[id] ? HAS : 0)); if (has) for (u32 i = 0; i < STR[id]; i++) code.push_back(rnd(1u << 31)); };
        if (op < 3) { u32 n = rnd(5) ? rnd(6) : rnd(31); code.push_back(SPAWN + n * 256); code.push_back(0); u32 base = rnd(40); for (u32 i = 0; i < n; i++) { u32 id = rnd(3) ? (base + i * 7) % COMPS : rnd(COMPS); if (id == CH) id = 0; value(id, rnd(2)); } code[at + 1] = code.size() - at; spawned++; }
        else if (op == 3) { code.push_back(DESPAWN); code.push_back(4); target(); }
        else if (op == 4) { code.push_back(REMOVE); code.push_back(5); target(); u32 id = rnd(COMPS); code.push_back(id == CH ? 0 : id); }
        else if (op == 5 && rnd(9) == 0) { code.push_back(MARK); code.push_back(2); }
        else { code.push_back(INSERT); code.push_back(0); target(); u32 id = rnd(COMPS); value(id == CH ? 0 : id, rnd(2)); code[at + 1] = code.size() - at; }
      }
      u32 codeAt = R(code.size() * 4 + 4); if (code.size()) memcpy(M + codeAt, code.data(), code.size() * 4); h.reals.a = R(spawned * 8 + 8); h.realCount = h.realBase = 0; h.position = 0;
      for (;;) { u32 s = replay(codeAt, code.size(), tick); if (s == DONE) break; u32 *p = at_<u32>(codeAt) + h.position;
        if (s == NEED_LIST) { u32 n = p[0] >> 8; u64 m = 0; u32 *q = p + 2; for (u32 i = 0; i < n; i++) { u32 id = *q & ~HAS; m |= 1ull << id; q += 1 + (*q & HAS ? STR[id] : 0); } u32 A = archOf(m); learnList(h.argument, h.listKey, n, A); }
        else if (s == NEED_FREE) { u32 count = h.freeTail - h.freeHead, want = 64; while (want < count + 1) want *= 2; u32 to = R(want * 4); for (u32 i = 0; i < count; i++) at_<u32>(to)[i] = h.free[(h.freeHead + i) & h.freeMask]; h.free.a = to; h.freeHead = ringStart; h.freeTail = ringStart + count; h.freeMask = want - 1; if (count) { u32 t2 = R(want * 4); for (u32 i = 0; i < count; i++) at_<u32>(t2)[(ringStart + i) & (want - 1)] = at_<u32>(to)[i]; h.free.a = t2; } freeSize = want; }
        else if (s == NEED_LOCATION) h.locations[h.argument >> h.shift].a = R(32u << h.shift);
        else if (s == NEED_TRANSITION) { u32 e = p[2]; if (p[3] == ~0u) e = h.reals[e + h.realBase][0]; u32 fr = locationOf(h, e).archetype, d = p[4] & ~HAS; bool rm = (p[0] & 255) == REMOVE; u64 m = masks[fr]; u32 at = h.argument; u64 ins = 1ull << d; for (int k = 0; k < 3; k++) for (u32 c = 0; c < COMPS; c++) if (ins >> c & 1) ins |= req[c];
          u32 to2; if (rm) { m &= ~(1ull << d); auto f = arch.find(m); if (f == arch.end()) { u64 sv[COMPS]; memcpy(sv, req, sizeof req); memset(req, 0, sizeof req); to2 = archOf(m); memcpy(req, sv, sizeof req); } else to2 = f->second; } else { u64 sv[COMPS]; memcpy(sv, req, sizeof req); memset(req, 0, sizeof req); to2 = archOf(m | ins); memcpy(req, sv, sizeof req); }
          Archetype &A = h.archetypes[fr], &B = h.archetypes[to2]; Transition &t = *at_<Transition>(at); u32 pa = R(COMPS * 8), sl = R(COMPS * 4); t.from = fr + 1; t.key = d * 2 + rm; t.to = to2; t.kept = t.gained = 0; t.pairs.a = pa; t.slots.a = sl;
          for (u32 i = 0; i < COMPS; i++) if (A.slots[i] && B.slots[i]) { t.pairs[t.kept][0] = A.slots[i] - 1; t.pairs[t.kept++][1] = B.slots[i] - 1; } else if (B.slots[i]) t.slots[t.gained++] = B.slots[i] - 1; }
        else if (s == SLOW) h.position += p[1];
        else { printf("status %u seed %llu\n", s, (unsigned long long)seed); return 1; } }
      // consistency
      u32 n = 0; std::vector<char> seen(h.indices);
      for (u32 i = 0; i < masks.size(); i++) { Archetype &a = h.archetypes[i]; for (u32 k = 0; k < a.chunkCount; k++) { Chunk &c = h.chunks[a.chunks[k]]; if (!c.length || c.length > ROWS || (k + 1 < a.chunkCount && c.length != ROWS) || c.archetype != i) { printf("BAD chunk seed %llu\n", (unsigned long long)seed); return 1; } for (u32 r = 0; r < c.length; r++) { u32 ix = (u32)(u64)at_<f64>(c.base)[r]; Location &l = locationOf(h, ix); if (seen[ix]++ || l.archetype != i || l.chunk != a.chunks[k] || l.row != r) { printf("BAD loc seed %llu\n", (unsigned long long)seed); return 1; } n++; } } }
      u32 m = 0, prev = 0; for (u32 l = h.firstRoot; l; l = locationOf(h, l - 1).next) { if (locationOf(h, l - 1).prev != prev || ++m > n) { printf("BAD list seed %llu\n", (unsigned long long)seed); return 1; } prev = l; } if (m != n || prev != h.lastRoot || n + (h.freeTail - h.freeHead) != h.indices) { printf("BAD count seed %llu %u %u\n", (unsigned long long)seed, m, n); return 1; }
      // place all rows
      Runs &r = *at_<Runs>(R(sizeof(Runs))); r = {}; r.tick = tick; r.any = 1; std::vector<Piece> ps; for (u32 i = 0; i < masks.size(); i++) { Archetype &a = h.archetypes[i]; if (a.transform && a.global) for (u32 k = 0; k < a.chunkCount; k++) { u32 len = h.chunks[a.chunks[k]].length, mid = rnd(len + 1); ps.push_back({a.chunks[k], i, 0, mid}); ps.push_back({a.chunks[k], i, mid, len}); } }
      if (ps.size()) { u32 pa = R(ps.size() * 16); memcpy(M + pa, ps.data(), ps.size() * 16); if (!placePieces(pa, ps.size(), addressOf(&r), stackAt, 4096)) { puts("depth"); return 1; } }
    }
    if (seed % 20 == 0) printf("%llu ok, archetypes %zu indices %u chunks %u heap %u\n", (unsigned long long)seed, masks.size(), h.indices, h.chunkCount, h.heap);
  }
}
