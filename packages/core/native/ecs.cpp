// What is hot of a World's storage, over the memory its Pages are in. It keeps nothing of its own: the
// tables are what world.ts writes at HEADER. Any thread may `place`; the rest is the App Thread's.
#include <stdint.h>

using u32 = uint32_t;
using i32 = int32_t;
using f32 = float;
using f64 = double;
typedef f32 f32x4 __attribute__((vector_size(16)));
typedef f64 f64x4 __attribute__((vector_size(32)));
typedef f32 f32x4u __attribute__((vector_size(16), aligned(4)));
typedef u32 u32x4 __attribute__((vector_size(16)));
typedef u32 u32x4u __attribute__((vector_size(16), aligned(4)));

#ifdef __wasm__
#define EXPORT(name) extern "C" [[clang::export_name(name)]]
// Not a sum with a null pointer, which has no meaning in C++.
static inline uintptr_t memory() { return 0; }
/** Whether there is memory up to `end`, more of it if need be. */
static inline bool ensure(u32 end) {
  const u32 have = __builtin_wasm_memory_size(0);
  const u32 want = (u32)(((uint64_t)end + 65535) >> 16);
  return want <= have || __builtin_wasm_memory_grow(0, want - have) != (__SIZE_TYPE__)-1;
}
#else
// Compiled for this machine instead, over memory that whoever includes it maps.
#define EXPORT(name) static
static char *M;
static inline uintptr_t memory() { return reinterpret_cast<uintptr_t>(M); }
static inline bool ensure(u32) { return true; }
#endif

/** An address in that memory, where every pointer takes 32 bits. */
template <class T> struct P {
  u32 a;
  operator T *() const { return reinterpret_cast<T *>(memory() + a); }
  bool operator!() const { return !a; }
};
template <class T> static inline T *at_(u32 a) { return reinterpret_cast<T *>(memory() + a); }
static inline u32 addressOf(const void *p) { return (u32)(reinterpret_cast<uintptr_t>(p) - memory()); }

struct Location {
  u32 generation;
  u32 archetype;  // NONE while no Entity has the index
  u32 chunk, row, first, last, prev, next;
};
static const u32 NONE = 0xffffffffu;
struct Chunk {
  u32 base, length;
  u32 archetype;  // or, of one that is free, the next such one + 1
  u32 stamp;      // another each time it is given to an Archetype
};
// Byte offsets within a Chunk of columns and of their change ticks; 0 for one the Archetype lacks.
struct Archetype {
  u32 transform, global, transformTick, globalTick, childOfTick;
  u32 slow;         // JavaScript changes its rows: it has an Object Component
  u32 count;        // of Components
  P<u32> columns;   // each Component's byte offset and words per row
  P<u32> slots;     // by dense Component id: its slot + 1
  u32 tail;         // its last Chunk's id + 1
  u32 version;      // another each time it gets or loses a Chunk
  P<u32> chunks;    // their ids
  u32 chunkCount, chunkRoom;
  u32 spare;        // a Chunk it emptied and may fill again: its id + 1
  u32 bytes;        // of a Chunk
  u32 size;         // its Size
  u32 spareNext, sparePrev;  // the Archetypes of that Size with a spare, as id + 1
  u32 childOf;
  u32 tracked;      // it has a tracked Component
  u32 pad[11];
};
/** What Archetypes whose Chunks have as many bytes share. */
struct Size {
  u32 free;   // a free Chunk's id + 1
  u32 spares; // an Archetype with a spare Chunk: its id + 1
};
/** What spawning with this list of Components does to a row. */
struct SpawnList {
  u32 archetype;  // id + 1
  u32 count;      // of Components in the list, each with HAS when it has a value
  u32 steps;      // that copy a value or, with HAS, clear a column
  u32 plain;      // `steps` says it all: each Component is there once
  u32 parent;     // words from the Command to its ChildOf's value, 0 when none is given
  u32 ids[29];
  struct { u32 slot, skip; } step[31];  // `skip`: words from the value before to this one
};
struct Transition {
  u32 from, key, to;
  u32 kept;
  P<u32[2]> pairs;  // the slots of each Component both have
  u32 gained;
  P<u32> slots;
  u32 tells;  // a tracked Component is gained or lost
};
struct Event {
  u32 from, to;  // its Archetype + 1 before and after; 0 when there was or is none
  u32 index, generation;
};
struct Header {
  P<P<Location>> locations;
  u32 shift, mask;
  P<Chunk> chunks;
  P<Archetype> archetypes;
  u32 masks[4];  // rotation.w and scale are stored XORed with these
  u32 firstRoot, lastRoot, indices;
  u32 freeHead, freeTail;
  P<u32> free;
  u32 freeMask;
  u32 rows;
  P<u32> strides;  // by dense Component id, with HAS for one that is tracked or an Object Component
  P<SpawnList> lists;
  P<Transition> transitions;
  u32 position, argument;
  u32 listKey;    // what a SpawnList is found by
  P<u32[2]> reals;
  u32 realCount;
  u32 heap, blockAt, blockEnd, pageBytes;
  P<Size> sizes;
  u32 chunkCount, chunkLimit, stamps;
  u32 realBase;  // the first of the Slice's whose Commands are replayed
  P<Event> events;  // of Entities with tracked Components, for JavaScript to write Lifecycle Messages of
  u32 eventCount, eventRoom;
};
static_assert(sizeof(Location) == 32 && sizeof(Chunk) == 16 && sizeof(Archetype) == 128);
static_assert(sizeof(SpawnList) == 384 && sizeof(Transition) == 32 && sizeof(Header) <= 256);
static inline Header &header() { return *at_<Header>(1024); }

struct Visit {
  u32 link;
  P<const f32> parent;
  u32 dirty;
};

// ---- Transforms

struct Local {
  f64x4 r0, r1, r2;  // rows
};
static inline f64x4 wide(f32x4 v) { return __builtin_convertvector(v, f64x4); }
static inline f32x4 narrow(f64x4 v) {
#ifdef __wasm__
  // Two halves, which the compiler would join again and convert number by number.
  typedef f64 f64x2 __attribute__((vector_size(16)));
  f64x2 lo = __builtin_shufflevector(v, v, 0, 1), hi = __builtin_shufflevector(v, v, 2, 3);
  f32x4 a = __builtin_convertvector(__builtin_shufflevector(lo, (f64x2){}, 0, 1, 2, 3), f32x4);
  f32x4 b = __builtin_convertvector(__builtin_shufflevector(hi, (f64x2){}, 0, 1, 2, 3), f32x4);
  __asm__("" : "+r"(a), "+r"(b));
  return __builtin_shufflevector(a, b, 0, 1, 4, 5);
#else
  return __builtin_convertvector(v, f32x4);
#endif
}

static inline Local localOf(const f32 *t, u32x4 m) {
  const f32x4 ws = (f32x4)((u32x4) * reinterpret_cast<const u32x4u *>(t + 7) ^ m);
  const f64x4 q = wide(*reinterpret_cast<const f32x4u *>(t + 4)), s = wide(ws), at = wide(*reinterpret_cast<const f32x4u *>(t));
  const f64x4 w = __builtin_shufflevector(s, s, 0, 0, 0, 0), k = __builtin_shufflevector(s, at, 1, 2, 3, 0);
  const f64x4 sq = q * q, two = {2, 2, 2, 2};
  const f64x4 d = (f64x4){1, 1, 1, 1} - two * (__builtin_shufflevector(sq, sq, 1, 0, 0, 3) + __builtin_shufflevector(sq, sq, 2, 2, 1, 3));
  const f64x4 c = __builtin_shufflevector(q, q, 0, 0, 1, 3) * __builtin_shufflevector(q, q, 1, 2, 2, 3);  // xy, xz, yz
  const f64x4 e = w * __builtin_shufflevector(q, q, 2, 1, 0, 3);                                          // wz, wy, wx
  const f64x4 p = two * (c + e), n = two * (c - e);
  const f64x4 r0 = __builtin_shufflevector(__builtin_shufflevector(d, n, 0, 4, 4, 4), p, 0, 1, 5, 5) * k;
  const f64x4 r1 = __builtin_shufflevector(__builtin_shufflevector(p, d, 0, 5, 5, 5), n, 0, 1, 6, 6) * k;
  const f64x4 r2 = __builtin_shufflevector(__builtin_shufflevector(n, p, 1, 6, 6, 6), d, 0, 1, 6, 6) * k;
  return {__builtin_shufflevector(r0, at, 0, 1, 2, 4), __builtin_shufflevector(r1, at, 0, 1, 2, 5),
          __builtin_shufflevector(r2, at, 0, 1, 2, 6)};
}
static inline void put(f32 *out, f32x4 v) { *reinterpret_cast<f32x4u *>(out) = v; }

static inline void placeRoot(const f32 *t, f32 *out, u32x4 m) {
  const Local l = localOf(t, m);
  put(out, narrow(l.r0)), put(out + 4, narrow(l.r1)), put(out + 8, narrow(l.r2));
}
static inline f32x4 load(const f32 *at) { return *reinterpret_cast<const f32x4u *>(at); }
/** Four rows' worth of each word of a vector, or back. */
static inline void transpose(f32x4 &a, f32x4 &b, f32x4 &c, f32x4 &d) {
  const f32x4 p = __builtin_shufflevector(a, b, 0, 4, 1, 5), q = __builtin_shufflevector(a, b, 2, 6, 3, 7);
  const f32x4 r = __builtin_shufflevector(c, d, 0, 4, 1, 5), s = __builtin_shufflevector(c, d, 2, 6, 3, 7);
  a = __builtin_shufflevector(p, r, 0, 1, 4, 5), b = __builtin_shufflevector(p, r, 2, 3, 6, 7);
  c = __builtin_shufflevector(q, s, 0, 1, 4, 5), d = __builtin_shufflevector(q, s, 2, 3, 6, 7);
}
/** Four roots at once. */
static inline void placeRoots4(const f32 *t, f32 *out, const u32 *m) {
  f32x4 v[12];
  for (int r = 0; r < 4; r++)
    for (int k = 0; k < 3; k++) v[k * 4 + r] = load(t + r * 12 + k * 4);
  for (int k = 0; k < 12; k += 4) transpose(v[k], v[k + 1], v[k + 2], v[k + 3]);
  for (int k = 0; k < 4; k++) v[7 + k] = (f32x4)((u32x4)v[7 + k] ^ (u32x4){m[k], m[k], m[k], m[k]});
  const f64x4 x = wide(v[4]), y = wide(v[5]), z = wide(v[6]), w = wide(v[7]);
  const f64x4 sx = wide(v[8]), sy = wide(v[9]), sz = wide(v[10]);
  const f64x4 one = {1, 1, 1, 1}, two = {2, 2, 2, 2};
  const f64x4 xx = x * x, yy = y * y, zz = z * z, xy = x * y, xz = x * z, yz = y * z, wx = w * x, wy = w * y, wz = w * z;
  f32x4 o[12] = {narrow((one - two * (yy + zz)) * sx), narrow(two * (xy - wz) * sy), narrow(two * (xz + wy) * sz), v[0],
                 narrow(two * (xy + wz) * sx), narrow((one - two * (xx + zz)) * sy), narrow(two * (yz - wx) * sz), v[1],
                 narrow(two * (xz - wy) * sx), narrow(two * (yz + wx) * sy), narrow((one - two * (xx + yy)) * sz), v[2]};
  for (int k = 0; k < 12; k += 4) transpose(o[k], o[k + 1], o[k + 2], o[k + 3]);
  for (int r = 0; r < 4; r++)
    for (int k = 0; k < 3; k++) put(out + r * 12 + k * 4, o[k * 4 + r]);
}

static inline void placeChild(const f32 *p, const f32 *t, f32 *out, u32x4 m) {
  const Local l = localOf(t, m);
  for (int r = 0; r < 12; r += 4) {
    const f64 a0 = p[r], a1 = p[r + 1], a2 = p[r + 2], a3 = p[r + 3];
    // Adding -0 leaves any number as it is.
    put(out + r, narrow(a0 * l.r0 + a1 * l.r1 + a2 * l.r2 + (f64x4){-0.0, -0.0, -0.0, a3}));
  }
}

static inline bool changed(u32 chunk, u32 tickAt, u32 ran, u32 lastRun) {
  return !ran || (i32)(*at_<u32>(chunk + tickAt) - lastRun) > 0;
}

/** Rows [from, to) of a Chunk of an Archetype. */
struct Piece {
  u32 chunk, archetype, from, to;
};
struct Runs {
  u32 tick;
  u32 rootsRan, rootsLast, movedRan, movedLast, reparentedRan, reparentedLast, orphanedRan, orphanedLast;
  u32 any;     // whether a child may be dirty
  u32 placed;  // set when anything was
};
static inline void marked(u32 chunk, u32 tickAt, u32 tick) {
  u32 &mark = *at_<u32>(chunk + tickAt);
  // Threads that share its cache line need not write it again.
  if (mark != tick) mark = tick;
}

// Places the dirty nodes from `link` on, siblings and what is below, whose parent's GlobalTransform is
// `parent`, all of them if `below`. False when `stack` is too short.
static bool placeBelow(const Header &h, Runs &r, u32 link, const f32 *parent, u32 below, Visit *stack, u32 depthMax) {
  P<Location> *const locations = h.locations;
  Archetype *const archetypes = h.archetypes;
  Chunk *const chunks = h.chunks;
  const u32 shift = h.shift, mask = h.mask;
  const u32x4 m = {h.masks[0], h.masks[1], h.masks[2], h.masks[3]};
  u32 depth = 0;
  for (;;) {
    if (link == 0) {
      if (depth == 0) return true;
      const Visit &v = stack[--depth];
      link = v.link, parent = v.parent, below = v.dirty;
    }
    const Location &at = locations[(link - 1) >> shift][(link - 1) & mask];
    const Archetype &a = archetypes[at.archetype];
    u32 first = 0, moved = below;
    f32 *g = 0;
    if (a.transform && a.global) {
      const u32 c = chunks[at.chunk].base;
      if (!moved && a.childOfTick)
        moved = changed(c, a.transformTick, r.movedRan, r.movedLast) ||
                changed(c, a.childOfTick, r.reparentedRan, r.reparentedLast);
      g = at_<f32>(c + a.global) + at.row * 12;
      if (moved) {
        placeChild(parent, at_<f32>(c + a.transform) + at.row * 12, g, m);
        marked(c, a.globalTick, r.tick);
        r.placed = 1;
      }
      first = at.first;
    }
    const u32 next = at.next;
    if (first) {
      if (next) {
        if (depth == depthMax) return false;
        stack[depth++] = {next, {addressOf(parent)}, below};
      }
      link = first, parent = g, below = moved;
    } else
      link = next;
  }
}

// Places the Pieces' rows that have no parent with a Transform, if dirty, and the dirty nodes below them,
// marking what it wrote. False when `stack` is too short.
EXPORT("place")
u32 placePieces(u32 piecesAt, u32 n, u32 runsAt, u32 stackAt, u32 depthMax) {
  const Header &h = header();
  const Piece *pieces = at_<Piece>(piecesAt);
  Runs &r = *at_<Runs>(runsAt);
  Visit *const stack = at_<Visit>(stackAt);
  const u32x4 m = {h.masks[0], h.masks[1], h.masks[2], h.masks[3]};
  P<Location> *const locations = h.locations;
  const u32 shift = h.shift, mask = h.mask;
  // An Entity's first child.
  const auto below = [=](f64 entity) {
    const u32 index = (u32)(uint64_t)entity;
    return locations[index >> shift][index & mask].first;
  };
  for (u32 at = 0; at < n; at++) {
    const Piece &p = pieces[at];
    const Archetype &a = h.archetypes[p.archetype];
    if (p.from >= p.to) continue;
    const u32 base = h.chunks[p.chunk].base;
    const f64 *entities = at_<f64>(base);
    const f32 *ts = at_<f32>(base + a.transform);
    f32 *gs = at_<f32>(base + a.global);
    if (a.childOf) {
      if (!r.any) continue;
      const u32 *parents = at_<u32>(base + a.childOf);
      for (u32 i = p.from; i < p.to; i++) {
        const u32 index = parents[i * 2];
        u32 orphaned = 0;
        if (index < h.indices) {
          const Location &parent = h.locations[index >> h.shift][index & h.mask];
          const Archetype &of = h.archetypes[parent.archetype];
          if (parent.generation == parents[i * 2 + 1] && parent.archetype != NONE && of.global) {
            if (of.transform) continue;
            orphaned = changed(h.chunks[parent.chunk].base, of.globalTick, r.orphanedRan, r.orphanedLast);
          }
        }
        const u32 dirty = orphaned || changed(base, a.transformTick, r.movedRan, r.movedLast) ||
                          changed(base, a.childOfTick, r.reparentedRan, r.reparentedLast);
        if (dirty) {
          placeRoot(ts + i * 12, gs + i * 12, m);
          marked(base, a.globalTick, r.tick);
          r.placed = 1;
        }
        const u32 first = below(entities[i]);
        if (first && !placeBelow(h, r, first, gs + i * 12, dirty, stack, depthMax)) return 0;
      }
      continue;
    }
    const u32 dirty = changed(base, a.transformTick, r.rootsRan, r.rootsLast);
    if (!dirty && !r.any) continue;
    if (dirty) {
      marked(base, a.globalTick, r.tick);
      r.placed = 1;
      u32 i = p.from;
      for (; i + 4 <= p.to; i += 4) placeRoots4(ts + i * 12, gs + i * 12, h.masks);
      for (; i < p.to; i++) placeRoot(ts + i * 12, gs + i * 12, m);
    }
    for (u32 i = p.from; i < p.to; i++) {
      const u32 first = below(entities[i]);
      if (first && !placeBelow(h, r, first, gs + i * 12, dirty, stack, depthMax)) return 0;
    }
  }
  return 1;
}

// ---- Chunks

/** Bytes for good, or 0 when there are none left. */
static u32 reserve(Header &h, u32 bytes) {
  const u32 at = h.heap, end = at + ((bytes + 63) & ~63u);
  if (end < at || bytes > 0xffffffc0u || !ensure(end)) return 0;
  return h.heap = end, at;
}
static u32 unspare(Header &h, Archetype &a) {
  const u32 id = a.spare - 1;
  a.spare = 0;
  if (a.sparePrev)
    h.archetypes[a.sparePrev - 1].spareNext = a.spareNext;
  else
    h.sizes[a.size].spares = a.spareNext;
  if (a.spareNext) h.archetypes[a.spareNext - 1].sparePrev = a.sparePrev;
  a.spareNext = a.sparePrev = 0;
  return id;
}
/** Gives the Archetype another Chunk, its last; false, changing nothing, when there is no room for it. */
static bool addChunk(Header &h, u32 archetype) {
  Archetype &a = h.archetypes[archetype];
  if (a.chunkCount == a.chunkRoom) {
    const u32 room = a.chunkRoom ? a.chunkRoom * 2 : 4, to = reserve(h, room * 4);
    if (!to) return false;
    for (u32 i = 0; i < a.chunkCount; i++) at_<u32>(to)[i] = a.chunks[i];
    a.chunks.a = to, a.chunkRoom = room;
  }
  u32 id;
  if (a.spare)
    id = unspare(h, a);
  else {
    Size &size = h.sizes[a.size];
    const bool own = a.bytes > h.pageBytes, fits = !own && h.blockEnd - h.blockAt >= a.bytes;
    if (size.free) {
      id = size.free - 1;
      size.free = h.chunks[id].archetype;
    } else if (size.spares && (!fits || h.chunkCount == h.chunkLimit))
      id = unspare(h, h.archetypes[size.spares - 1]);
    else {
      if (h.chunkCount == h.chunkLimit) return false;
      if (!fits) {
        const u32 got = reserve(h, own ? a.bytes : h.pageBytes);
        if (!got) return false;
        if (own)
          h.chunks[h.chunkCount].base = got;
        else
          h.blockAt = got, h.blockEnd = got + h.pageBytes;
      }
      id = h.chunkCount++;
      if (!own) {
        h.chunks[id].base = h.blockAt;
        h.blockAt += a.bytes;
      }
    }
    Chunk &c = h.chunks[id];
    c.archetype = archetype, c.length = 0, c.stamp = ++h.stamps;
  }
  a.chunks[a.chunkCount++] = id;
  a.tail = id + 1;
  a.version++;
  return true;
}
/** Takes its last Chunk, which is empty, from the Archetype. */
static void dropChunk(Header &h, u32 archetype) {
  Archetype &a = h.archetypes[archetype];
  Size &size = h.sizes[a.size];
  const u32 id = a.chunks[--a.chunkCount];
  a.tail = a.chunkCount ? a.chunks[a.chunkCount - 1] + 1 : 0;
  a.version++;
  if (!a.spare) {
    a.spare = id + 1;
    a.spareNext = size.spares, a.sparePrev = 0;
    if (size.spares) h.archetypes[size.spares - 1].sparePrev = archetype + 1;
    size.spares = archetype + 1;
    return;
  }
  h.chunks[id].archetype = size.free;
  size.free = id + 1;
}
// Its id + 1, or 0 when there is no room for it.
EXPORT("addChunk") u32 addChunkOf(u32 archetype) {
  return addChunk(header(), archetype) ? header().archetypes[archetype].tail : 0;
}
EXPORT("dropChunk") void dropChunkOf(u32 archetype) { dropChunk(header(), archetype); }

// ---- Commands

enum { DONE, SLOW, NEED_LIST, NEED_TRANSITION, NEED_LOCATION, NEED_FREE, FULL, EVENTS };
// The operations it knows; those of others are JavaScript's.
enum { SPAWN = 1, DESPAWN, INSERT, REMOVE, MARK = 6 };
constexpr u32 TEMPORARY = 0xffffffffu;
constexpr u32 HAS = 0x80000000u;
constexpr u32 LISTS = 1024, TRANSITIONS = 4096, LIST_MAX = 29;

static inline Location &locationOf(const Header &h, u32 index) {
  return h.locations[index >> h.shift][index & h.mask];
}
static inline u32 *words(u32 base, u32 at) { return at_<u32>(base + at); }
static inline u32 *ticksOf(const Header &h, u32 base) { return words(base, h.rows * 8); }
static inline void copyWords(u32 *to, const u32 *from, u32 n) {
  for (; n >= 4; n -= 4, to += 4, from += 4)
    *reinterpret_cast<u32x4u *>(to) = *reinterpret_cast<const u32x4u *>(from);
  for (; n; n--) *to++ = *from++;
}
static inline void clearWords(u32 *to, u32 n) {
  for (; n >= 4; n -= 4, to += 4) *reinterpret_cast<u32x4u *>(to) = (u32x4u){0, 0, 0, 0};
  for (; n; n--) *to++ = 0;
}

/** Makes room for a row of the Archetype; false when there is none. */
static inline bool roomFor(Header &h, u32 id) {
  const Archetype &a = h.archetypes[id];
  return (a.tail && h.chunks[a.tail - 1].length < h.rows) || addChunk(h, id);
}
/** Appends a row, for which there is room, for an Entity; every column of it is still to be written. */
static inline u32 place(Header &h, u32 id, u32 index, Location &at) {
  Archetype &a = h.archetypes[id];
  Chunk &c = h.chunks[a.tail - 1];
  const u32 row = c.length++;
  at_<f64>(c.base)[row] = index + at.generation * 4294967296.0;
  at.archetype = id, at.chunk = a.tail - 1, at.row = row;
  return c.base;
}
static inline void clear(const Archetype &a, u32 *ticks, u32 base, u32 row, u32 slot, u32 tick) {
  ticks[slot] = tick;
  const u32 n = a.columns[slot * 2 + 1];
  if (n) clearWords(words(base, a.columns[slot * 2]) + row * n, n);
}
static inline void write(const Archetype &a, u32 *ticks, u32 base, u32 row, u32 slot, u32 tick, const u32 *value) {
  ticks[slot] = tick;
  const u32 n = a.columns[slot * 2 + 1];
  if (n) copyWords(words(base, a.columns[slot * 2]) + row * n, value, n);
}
/** Fills the hole with the Archetype's last row. */
static inline void unplace(Header &h, u32 id, u32 chunk, u32 row, u32 tick) {
  Archetype &a = h.archetypes[id];
  const u32 tailId = a.tail - 1;
  Chunk &tail = h.chunks[tailId];
  const u32 last = --tail.length;
  if (chunk != tailId || row != last) {
    const u32 base = h.chunks[chunk].base, from = tail.base;
    u32 *ticks = ticksOf(h, base);
    for (u32 s = 0; s < a.count; s++) {
      ticks[s] = tick;
      const u32 at = a.columns[s * 2], n = a.columns[s * 2 + 1];
      if (n) copyWords(words(base, at) + row * n, words(from, at) + last * n, n);
    }
    const f64 moved = at_<f64>(from)[last];
    at_<f64>(base)[row] = moved;
    Location &at = locationOf(h, (u32)(uint64_t)moved);
    at.chunk = chunk, at.row = row;
  }
  if (last == 0) dropChunk(h, id);
}
/** Where the first and the last link are of the sibling list that a row's Entity is on; 0 when its parent is gone. */
struct Ends {
  u32 *first, *last;
};
static inline Ends endsOf(Header &h, u32 childOf, u32 base, u32 row) {
  if (!childOf) return {&h.firstRoot, &h.lastRoot};
  const u32 *parent = at_<u32>(base + childOf) + row * 2;
  if (parent[0] >= h.indices) return {0, 0};
  Location &at = locationOf(h, parent[0]);
  if (at.generation != parent[1] || at.archetype == NONE) return {0, 0};
  return {&at.first, &at.last};
}
static inline void tell(Header &h, u32 from, u32 to, u32 index, u32 generation) {
  h.events[h.eventCount++] = {from, to, index, generation};
}
/** The Transition, or 0: then `argument` is where to write it. */
static inline Transition *transitionOf(Header &h, u32 from, u32 key) {
  const u32 hash = ((from + 1) * 2654435761u ^ key * 2246822519u) >> 16;
  for (u32 i = 0; i < 4; i++) {
    Transition *t = &h.transitions[(hash + i) & (TRANSITIONS - 1)];
    if (t->from == from + 1 && t->key == key) return t;
    if (i == 0 || !t->from) h.argument = addressOf(t);
    if (!t->from) break;
  }
  return 0;
}
/** The SpawnList of `n` Components recorded at `c`, or 0: then `argument` is where to write it. */
static inline SpawnList *listOf(Header &h, const u32 *c, u32 n, SpawnList *last) {
  const auto is = [&](const SpawnList &list) {
    if (list.count != n) return false;
    const u32 *value = c;
    for (u32 i = 0; i < n; i++) {
      if (list.ids[i] != *value) return false;
      value += 1 + (*value & HAS ? h.strides[*value & ~HAS] & ~HAS : 0);
    }
    return true;
  };
  if (last && is(*last)) return last;
  u32 hash = n;
  const u32 *value = c;
  for (u32 i = 0; i < n; i++) {
    hash = (hash ^ *value ^ *value >> 25) * 16777619u;
    value += 1 + (*value & HAS ? h.strides[*value & ~HAS] & ~HAS : 0);
  }
  hash ^= hash >> 15;
  for (u32 k = 0; k < 4; k++) {
    SpawnList &list = h.lists[(hash + k) & (LISTS - 1)];
    if (k == 0 || !list.archetype) h.argument = addressOf(&list);
    if (!list.archetype) break;
    if (is(list)) return &list;
  }
  return 0;
}
// Fills a SpawnList in from the list recorded at `code`; world.ts has chosen the Archetype.
EXPORT("learnList")
void learnList(u32 listAt, u32 code, u32 n, u32 archetype) {
  const Header &h = header();
  SpawnList &list = *at_<SpawnList>(listAt);
  const Archetype &a = h.archetypes[archetype];
  list.archetype = archetype + 1, list.count = n, list.steps = 0, list.plain = 1, list.parent = 0;
  const u32 *value = at_<u32>(code);
  u32 from = 0;
  u32 given[8] = {};  // slots
  for (u32 i = 0; i < n; i++) {
    const u32 id = *value & ~HAS, stride = h.strides[id] & ~HAS, has = *value & HAS;
    const u32 slot = a.slots[id] - 1;
    list.ids[i] = *value;
    if (slot >= 256 || (given[slot >> 5] >> (slot & 31) & 1)) list.plain = 0;
    else given[slot >> 5] |= 1u << (slot & 31);
    from++;
    if (a.childOf && stride && a.columns[slot * 2] == a.childOf) list.parent = has ? (u32)(value - at_<u32>(code)) + 3 : 0;
    if (has && list.steps < 31) list.step[list.steps++] = {slot, from}, from += stride;
    else if (has) list.plain = 0;
    value += 1 + (has ? stride : 0);
  }
  // Then the rest, which values above did not write.
  for (u32 s = 0; s < a.count; s++) {
    u32 has = 0;
    for (u32 i = 0; i < list.steps; i++) has |= !(list.step[i].slot & HAS) && list.step[i].slot == s;
    if (has) continue;
    if (list.steps == 31) { list.plain = 0; break; }
    list.step[list.steps++] = {s | HAS, 0};
  }
}

// Replays the Commands in `code` from `h.position` on, up to the first that JavaScript has to help with
// or that is not all there.
EXPORT("replay")
u32 replay(u32 codeAt, u32 end, u32 tick) {
  Header &h = header();
  const u32 *code = at_<u32>(codeAt);
  SpawnList *known = 0;
  for (u32 pos = h.position; pos < end; h.position = pos) {
    const u32 *c = code + pos;
    if (end - pos < 2 || c[1] > end - pos) return DONE;
    const u32 op = c[0] & 255;
    if (op == SPAWN) {
      const u32 n = c[0] >> 8;
      if (n > LIST_MAX) return SLOW;
      known = listOf(h, c + 2, n, known);
      if (!known) return h.listKey = addressOf(c + 2), NEED_LIST;
      const SpawnList &list = *known;
      const u32 id = list.archetype - 1;
      const Archetype &a = h.archetypes[id];
      if (a.slow) return SLOW;
      if (a.tracked && h.eventCount == h.eventRoom) return EVENTS;
      if (a.childOf) {
        // One whose parent is gone is despawned at once.
        const u32 none[2] = {}, *parent = list.parent ? c + list.parent : none;
        if (parent[0] >= h.indices) return SLOW;
        const Location &of = locationOf(h, parent[0]);
        if (of.generation != parent[1] || of.archetype == NONE) return SLOW;
      }
      const bool reuse = h.freeHead != h.freeTail;
      const u32 index = reuse ? h.free[h.freeHead & h.freeMask] : h.indices;
      if (!reuse && !h.locations[index >> h.shift]) return h.argument = index, NEED_LOCATION;
      if (!roomFor(h, id)) return FULL;
      if (reuse)
        h.freeHead++;
      else
        h.indices++;
      Location &at = locationOf(h, index);
      const u32 base = place(h, id, index, at), row = at.row;
      u32 *ticks = ticksOf(h, base);
      if (list.plain) {
        const u32 *value = c + 2;
        for (u32 i = 0; i < list.steps; i++) {
          const u32 slot = list.step[i].slot;
          if (slot & HAS) {
            clear(a, ticks, base, row, slot & ~HAS, tick);
            continue;
          }
          ticks[slot] = tick;
          const u32 w = a.columns[slot * 2 + 1];
          value = c + 2 + list.step[i].skip;
          copyWords(words(base, a.columns[slot * 2]) + row * w, value, w);
        }
      } else {
        for (u32 s = 0; s < a.count; s++) clear(a, ticks, base, row, s, tick);
        const u32 *value = c + 2;
        for (u32 i = 0; i < n; i++) {
          const u32 has = *value & HAS, dense = *value & ~HAS;
          value++;
          if (has) {
            write(a, ticks, base, row, a.slots[dense] - 1, tick, value);
            value += h.strides[dense] & ~HAS;
          } else if (h.strides[dense])  // a list may give a Component twice
            clear(a, ticks, base, row, a.slots[dense] - 1, tick);
        }
      }
      // Last among its siblings.
      const Ends ends = endsOf(h, a.childOf, base, row);
      at.prev = *ends.last, at.next = 0;
      if (at.prev)
        locationOf(h, at.prev - 1).next = index + 1;
      else
        *ends.first = index + 1;
      *ends.last = index + 1;
      if (a.tracked) tell(h, 0, id + 1, index, at.generation);
      h.reals[h.realCount][0] = index, h.reals[h.realCount][1] = at.generation;
      h.realCount++;
      pos += c[1];
      continue;
    }
    if (op == MARK) {
      h.realBase = h.realCount;
      pos += 2;
      continue;
    }
    if (op < DESPAWN || op > REMOVE) return SLOW;
    u32 index = c[2], generation = c[3];
    if (generation == TEMPORARY) {
      if (index >= h.realCount - h.realBase) return SLOW;
      index += h.realBase;
      generation = h.reals[index][1], index = h.reals[index][0];
    }
    pos += c[1];
    // `h.position` stays at this Command until it is done.
    if (index >= h.indices) continue;
    Location &at = locationOf(h, index);
    if (at.generation != generation || at.archetype == NONE) continue;
    const u32 from = at.archetype;
    Archetype &a = h.archetypes[from];
    if (a.slow || (op == DESPAWN && at.first)) return SLOW;
    if (op == DESPAWN) {
      if (!h.free || h.freeTail - h.freeHead > h.freeMask) return NEED_FREE;
      if (a.tracked && h.eventCount == h.eventRoom) return EVENTS;
      const Ends ends = endsOf(h, a.childOf, h.chunks[at.chunk].base, at.row);
      if (ends.first) {
        if (at.prev)
          locationOf(h, at.prev - 1).next = at.next;
        else
          *ends.first = at.next;
        if (at.next)
          locationOf(h, at.next - 1).prev = at.prev;
        else
          *ends.last = at.prev;
      }
      if (a.tracked) tell(h, from + 1, 0, index, generation);
      unplace(h, from, at.chunk, at.row, tick);
      at.generation++;
      at.archetype = NONE;
      at.first = at.last = at.prev = at.next = 0;
      if (at.generation < 1u << 21) h.free[h.freeTail++ & h.freeMask] = index;
      continue;
    }
    const u32 dense = c[4] & ~HAS, slot = a.slots[dense];
    if (h.strides[dense] & HAS) return SLOW;
    if (op == REMOVE && !slot) continue;
    // Inserting one it has still adds any that one requires and it has lost.
    const Transition *t = transitionOf(h, from, dense * 2 + (op == REMOVE));
    if (!t) return NEED_TRANSITION;
    const u32 id = t->to;
    if (id != from) {
      if (h.archetypes[id].slow || !a.childOf != !h.archetypes[id].childOf) return SLOW;
      if (t->tells && h.eventCount == h.eventRoom) return EVENTS;
      if (!roomFor(h, id)) return FULL;
      const u32 chunk = at.chunk, row = at.row, src = h.chunks[chunk].base;
      const u32 dst = place(h, id, index, at), placed = at.row;
      const Archetype &to = h.archetypes[id];
      u32 *ticks = ticksOf(h, dst);
      u32(*pairs)[2] = t->pairs;
      for (u32 i = 0; i < t->kept; i++) {
        const u32 s = pairs[i][0], d = pairs[i][1], w = a.columns[s * 2 + 1];
        ticks[d] = tick;
        if (w) copyWords(words(dst, to.columns[d * 2]) + placed * w, words(src, a.columns[s * 2]) + row * w, w);
      }
      for (u32 i = 0; i < t->gained; i++) clear(to, ticks, dst, placed, t->slots[i], tick);
      unplace(h, from, chunk, row, tick);
      if (t->tells) tell(h, from + 1, id + 1, index, generation);
    }
    if (op == INSERT) {
      const Archetype &to = h.archetypes[id];
      const u32 base = h.chunks[at.chunk].base, d = to.slots[dense] - 1;
      if (c[4] & HAS)
        write(to, ticksOf(h, base), base, at.row, d, tick, c + 5);
      else
        clear(to, ticksOf(h, base), base, at.row, d, tick);
    }
  }
  return DONE;
}
