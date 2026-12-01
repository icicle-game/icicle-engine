// Kernels over the Pages, which are in this module's memory. They keep nothing of their own: the
// tables they read are what world.ts writes at HEADER, so any thread may run them on its own Slice.
#include <stdint.h>

using u32 = uint32_t;
using i32 = int32_t;
using f32 = float;
using f64 = double;
static char *M;  // where the Pages' memory begins
template <class T> struct P { u32 a; operator T *() const { return reinterpret_cast<T *>(M + a); } bool operator!() const { return !a; } };
template <class T> static inline T *at_(u32 a) { return reinterpret_cast<T *>(M + a); }
static inline u32 off_(const void *p) { return (u32)(static_cast<const char *>(p) - M); }


struct Location {
  u32 generation, archetype, chunk, row, first, last, prev, next;
};
struct Chunk {
  u32 base, length;
};
// Byte offsets within a Chunk of columns and of their change ticks; 0 for one the Archetype lacks.
struct Archetype {
  u32 transform, global, transformTick, globalTick, childOfTick;
  u32 slow;        // JavaScript changes its rows: it has a tracked or Object Component
  u32 count;       // of Components
  P<u32> columns;    // each Component's byte offset and words per row
  P<u32> slots;      // by dense Component id: its slot + 1
  u32 tail;        // its last Chunk's id + 1
  u32 dirty, pad[5];
};
struct SpawnList {
  u32 archetype, count, ids[30];
};
struct Transition {
  u32 from, key, to;
  u32 kept; P<u32[2]> pairs;  // the slots of each Component both have
  u32 gained; P<u32> slots;
  u32 pad;
};
struct Header {
  P<P<Location>> locations;
  u32 shift, mask;
  P<Chunk> chunks;
  P<Archetype> archetypes;
  u32 masks[4];  // rotation.w and scale are stored XORed with these
  u32 firstRoot, lastRoot, indices;
  u32 freeHead, freeTail; P<u32> free; u32 freeMask;
  u32 rows; P<u32> strides;  // by dense Component id, with HAS for one that is tracked or an Object Component
  P<SpawnList> lists;
  P<Transition> transitions;
  u32 position, argument;
  u32 dirtyCount; P<u32> dirty;
  P<u32[2]> reals; u32 realCount;
};
static Header &header() { return *at_<Header>(1024); }

struct Visit {
  u32 link;
  P<const f32> parent;
  u32 dirty;
};

static inline f64 masked(f32 v, u32 mask) {
  return __builtin_bit_cast(f32, __builtin_bit_cast(u32, v) ^ mask);
}

struct Loc {
  f64 b0, b1, b2, b3, b4, b5, b6, b7, b8, b9, b10, b11;
};

static inline Loc localOf(const f32 *t, const u32 *m) {
  const f64 x = t[4], y = t[5], z = t[6], w = masked(t[7], m[0]);
  const f64 sx = masked(t[8], m[1]), sy = masked(t[9], m[2]), sz = masked(t[10], m[3]);
  return {(1 - 2 * (y * y + z * z)) * sx, 2 * (x * y - w * z) * sy, 2 * (x * z + w * y) * sz, t[0],
          2 * (x * y + w * z) * sx, (1 - 2 * (x * x + z * z)) * sy, 2 * (y * z - w * x) * sz, t[1],
          2 * (x * z - w * y) * sx, 2 * (y * z + w * x) * sy, (1 - 2 * (x * x + y * y)) * sz, t[2]};
}

static inline void placeRoot(const f32 *t, f32 *out, const u32 *m) {
  const Loc l = localOf(t, m);
  out[0] = l.b0, out[1] = l.b1, out[2] = l.b2, out[3] = l.b3;
  out[4] = l.b4, out[5] = l.b5, out[6] = l.b6, out[7] = l.b7;
  out[8] = l.b8, out[9] = l.b9, out[10] = l.b10, out[11] = l.b11;
}

static inline void placeChild(const f32 *p, const f32 *t, f32 *out, const u32 *m) {
  const Loc l = localOf(t, m);
  for (int r = 0; r < 12; r += 4) {
    const f64 a0 = p[r], a1 = p[r + 1], a2 = p[r + 2], a3 = p[r + 3];
    out[r] = a0 * l.b0 + a1 * l.b4 + a2 * l.b8;
    out[r + 1] = a0 * l.b1 + a1 * l.b5 + a2 * l.b9;
    out[r + 2] = a0 * l.b2 + a1 * l.b6 + a2 * l.b10;
    out[r + 3] = a0 * l.b3 + a1 * l.b7 + a2 * l.b11 + a3;
  }
}

static inline bool changed(u32 chunk, u32 tickAt, u32 ran, u32 lastRun) {
  return !ran || (i32)(*at_<u32>(chunk + tickAt) - lastRun) > 0;
}

namespace {

// Places rows [from, to) of a Chunk of roots, if dirty, and the dirty nodes below them, marking what
// it wrote with `tick`. Returns how many nodes below it placed, or -1 when `stack` is too short: then
// it may be called again with a longer one.
static i32 propagate(u32 chunk, u32 archetype, u32 from, u32 to, u32 dirty, u32 tick, u32 movedRan,
              u32 movedLast, u32 reparentedRan, u32 reparentedLast, Visit *stack, u32 depthMax) {
  const Header h = header();
  const Archetype &own = h.archetypes[archetype];
  const f64 *entities = at_<f64>(chunk);
  const f32 *ts = at_<f32>(chunk + own.transform);
  f32 *gs = at_<f32>(chunk + own.global);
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
        const u32 c = h.chunks[at.chunk].base;
        if (!moved && a.childOfTick)
          moved = changed(c, a.transformTick, movedRan, movedLast) ||
                  changed(c, a.childOfTick, reparentedRan, reparentedLast);
        g = at_<f32>(c + a.global) + at.row * 12;
        if (moved) {
          placeChild(parent, at_<f32>(c + a.transform) + at.row * 12, g, h.masks);
          u32 &mark = *at_<u32>(c + a.globalTick);
          if (mark != tick) mark = tick;
          placed++;
        }
        first = at.first;
      }
      const u32 next = at.next;
      if (first) {
        if (next) {
          if (depth == depthMax) return -1;
          stack[depth++] = {next, {off_(parent)}, below};
        }
        link = first, parent = g, below = moved;
      } else
        link = next;
    }
  }
  return placed;
}

enum { DONE, SLOW, NEED_CHUNK, EMPTIED, NEED_LIST, NEED_TRANSITION, NEED_LOCATION };
enum { SPAWN = 1, DESPAWN, INSERT, REMOVE };
constexpr u32 HAS = 0x80000000u;

static inline Location &locationOf(const Header &h, u32 index) {
  return h.locations[index >> h.shift][index & h.mask];
}
static inline u32 *words(u32 base, u32 at) { return at_<u32>(base + at); }
static void touch(Header &h, u32 id) {
  Archetype &a = h.archetypes[id];
  if (a.dirty) return;
  a.dirty = 1;
  h.dirty[h.dirtyCount++] = id;
}
static inline bool roomIn(const Header &h, const Archetype &a) {
  return a.tail && h.chunks[a.tail - 1].length < h.rows;
}
static inline u32 *ticksOf(const Header &h, u32 base) { return words(base, h.rows * 8); }

// Appends a row, whose Archetype has room, for an Entity.
static u32 place(Header &h, u32 id, u32 index, Location &at) {
  Archetype &a = h.archetypes[id];
  Chunk &c = h.chunks[a.tail - 1];
  const u32 row = c.length++;
  at_<f64>(c.base)[row] = index + at.generation * 4294967296.0;
  at.archetype = id, at.chunk = a.tail - 1, at.row = row;
  touch(h, id);
  return row;
}
static inline void clear(const Header &h, const Archetype &a, u32 base, u32 row, u32 slot, u32 tick) {
  ticksOf(h, base)[slot] = tick;
  const u32 n = a.columns[slot * 2 + 1];
  u32 *to = words(base, a.columns[slot * 2]) + row * n;
  for (u32 i = 0; i < n; i++) to[i] = 0;
}
static inline void write(const Header &h, const Archetype &a, u32 base, u32 row, u32 slot, u32 tick,
                         const u32 *value) {
  ticksOf(h, base)[slot] = tick;
  const u32 n = a.columns[slot * 2 + 1];
  u32 *to = words(base, a.columns[slot * 2]) + row * n;
  for (u32 i = 0; i < n; i++) to[i] = value[i];
}
// Fills the hole with the Archetype's last row; whether its last Chunk is empty now.
static bool unplace(Header &h, u32 id, u32 chunk, u32 row, u32 tick) {
  Archetype &a = h.archetypes[id];
  Chunk &tail = h.chunks[a.tail - 1];
  const u32 last = --tail.length;
  touch(h, id);
  if (chunk != a.tail - 1 || row != last) {
    const u32 base = h.chunks[chunk].base;
    for (u32 s = 0; s < a.count; s++) {
      const u32 n = a.columns[s * 2 + 1];
      write(h, a, base, row, s, tick, words(tail.base, a.columns[s * 2]) + last * n);
    }
    const f64 moved = at_<f64>(tail.base)[last];
    at_<f64>(base)[row] = moved;
    Location &at = locationOf(h, (u32)(uint64_t)moved);
    at.chunk = chunk, at.row = row;
  }
  return tail.length == 0;
}
static Transition *transitionOf(Header &h, u32 from, u32 key) {
  const u32 hash = (from * 2654435761u ^ key * 2246822519u) >> 16;
  for (u32 i = 0; i < 4; i++) {
    Transition *t = &h.transitions[(hash + i) & 4095];
    if (t->from == from + 1 && t->key == key) return t;
    if (i == 0 || !t->from) h.argument = off_(t);
    if (!t->from) break;
  }
  return 0;
}

// Replays the Commands in `code` from `h.position` on, up to the first that JavaScript has to help with.
static u32 replay(const u32 *code, u32 end, u32 tick) {
  Header &h = header();
  for (u32 pos = h.position; pos < end; h.position = pos) {
    const u32 *c = code + pos;
    const u32 op = c[0] & 255;
    if (op == SPAWN) {
      const u32 n = c[0] >> 8;
      if (n > 30) return SLOW;
      u32 hash = n, ids[30];
      const u32 *value = c + 2;
      for (u32 i = 0; i < n; i++) {
        const u32 id = *value & ~HAS;
        ids[i] = id;
        hash = (hash ^ id) * 16777619u;
        value += 1 + (*value & HAS ? h.strides[id] & ~HAS : 0);
      }
      hash ^= hash >> 15;
      u32 found = 0;
      for (u32 k = 0; k < 4 && !found; k++) {
        const SpawnList &list = h.lists[(hash + k) & 2047];
        if (k == 0 || !list.archetype) h.argument = off_(&list);
        if (!list.archetype) break;
        bool known = list.count == n;
        for (u32 i = 0; known && i < n; i++) known = list.ids[i] == ids[i];
        if (known) found = list.archetype;
      }
      if (!found) return NEED_LIST;
      const u32 id = found - 1;
      Archetype &a = h.archetypes[id];
      if (a.slow) return SLOW;
      if (!roomIn(h, a)) return h.argument = id, NEED_CHUNK;
      const bool reuse = h.freeHead != h.freeTail;
      const u32 index = reuse ? h.free[h.freeHead & h.freeMask] : h.indices;
      if (!reuse) {
        if (!h.locations[index >> h.shift]) return h.argument = index, NEED_LOCATION;
        h.indices++;
      } else
        h.freeHead++;
      Location &at = locationOf(h, index);
      const u32 row = place(h, id, index, at);
      const u32 base = h.chunks[at.chunk].base;
      for (u32 s = 0; s < a.count; s++) clear(h, a, base, row, s, tick);
      value = c + 2;
      for (u32 i = 0; i < n; i++) {
        const u32 has = *value & HAS, dense = *value & ~HAS;
        value++;
        if (has) {
          write(h, a, base, row, a.slots[dense] - 1, tick, value);
          value += h.strides[dense] & ~HAS;
        } else if (h.strides[dense])  // a list may give a Component twice
          clear(h, a, base, row, a.slots[dense] - 1, tick);
      }
      // Last among the roots.
      at.prev = h.lastRoot, at.next = 0;
      if (h.lastRoot)
        locationOf(h, h.lastRoot - 1).next = index + 1;
      else
        h.firstRoot = index + 1;
      h.lastRoot = index + 1;
      h.reals[h.realCount][0] = index, h.reals[h.realCount][1] = at.generation;
      h.realCount++;
      pos += c[1];
      continue;
    }
    if (op < DESPAWN || op > REMOVE) return SLOW;
    u32 index = c[2], generation = c[3];
    if (generation == 0xffffffffu) {
      if (index >= h.realCount) return SLOW;
      generation = h.reals[index][1], index = h.reals[index][0];
    }
    pos += c[1];
    // `h.position` stays at this Command until it is done.
    if (index >= h.indices) continue;
    Location &at = locationOf(h, index);
    if (at.generation != generation) continue;
    const u32 from = at.archetype;
    Archetype &a = h.archetypes[from];
    if (a.slow || (op == DESPAWN && at.first)) return SLOW;
    if (op == DESPAWN) {
      if (at.prev)
        locationOf(h, at.prev - 1).next = at.next;
      else
        h.firstRoot = at.next;
      if (at.next)
        locationOf(h, at.next - 1).prev = at.prev;
      else
        h.lastRoot = at.prev;
      const bool emptied = unplace(h, from, at.chunk, at.row, tick);
      at.generation++;
      at.first = at.last = at.prev = at.next = 0;
      if (at.generation < 1u << 21) h.free[h.freeTail++ & h.freeMask] = index;
      if (emptied) return h.position = pos, h.argument = from, EMPTIED;
      continue;
    }
    const u32 dense = c[4] & ~HAS, slot = a.slots[dense];
    if (h.strides[dense] & HAS) return SLOW;
    if (op == REMOVE && !slot) continue;
    bool emptied = false;
    u32 id = from;
    // Inserting one it has still adds any that one requires and it has lost.
    const Transition *t = transitionOf(h, from, dense * 2 + (op == REMOVE));
    if (!t) return NEED_TRANSITION;
    id = t->to;
    if (id != from) {
      Archetype &to = h.archetypes[id];
      if (to.slow) return SLOW;
      if (!roomIn(h, to)) return h.argument = id, NEED_CHUNK;
      const u32 chunk = at.chunk, row = at.row, src = h.chunks[chunk].base;
      const u32 placed = place(h, id, index, at), dst = h.chunks[at.chunk].base;
      for (u32 i = 0; i < t->kept; i++) {
        const u32 s = t->pairs[i][0], d = t->pairs[i][1], n = a.columns[s * 2 + 1];
        write(h, to, dst, placed, d, tick, words(src, a.columns[s * 2]) + row * n);
      }
      for (u32 i = 0; i < t->gained; i++) clear(h, to, dst, placed, t->slots[i], tick);
      emptied = unplace(h, from, chunk, row, tick);
    }
    if (op == INSERT) {
      const Archetype &to = h.archetypes[id];
      const u32 base = h.chunks[at.chunk].base, d = to.slots[dense] - 1;
      if (c[4] & HAS)
        write(h, to, base, at.row, d, tick, c + 5);
      else
        clear(h, to, base, at.row, d, tick);
    }
    if (emptied) return h.position = pos, h.argument = from, EMPTIED;
  }
  return DONE;
}
}

static_assert(sizeof(Archetype)==64&&sizeof(Transition)==32&&sizeof(Header)==26*4&&sizeof(Visit)==12&&sizeof(SpawnList)==128);
#include <node.h>
#include "v8-fast-api-calls.h"
using namespace v8;
using A = const FunctionCallbackInfo<Value> &;
static i32 fp(Local<Value>, u32 a,u32 b,u32 c,u32 d,u32 e,u32 f,u32 g,u32 h,u32 i,u32 j,u32 k,u32 l){ return propagate(a,b,c,d,e,f,g,h,i,j,at_<Visit>(k),l); }
static u32 fr(Local<Value>, u32 a,u32 b,u32 c){ return replay(at_<u32>(a),b,c); }
static u32 fn(Local<Value>, u32 a,u32 b,u32 c,u32 d,u32 e,u32 f,u32 g,u32 h,u32 i,u32 j,u32 k,u32 l){ return a+l; }
static inline u32 w(A a,int i){ return a[i].As<Number>()->IsUint32()? a[i].As<Uint32>()->Value() : (u32)(int64_t)a[i].As<Number>()->Value(); }
static void sp(A a){ a.GetReturnValue().Set(fp({},w(a,0),w(a,1),w(a,2),w(a,3),w(a,4),w(a,5),w(a,6),w(a,7),w(a,8),w(a,9),w(a,10),w(a,11))); }
static void sr(A a){ a.GetReturnValue().Set(fr({},w(a,0),w(a,1),w(a,2))); }
static void sn(A a){ a.GetReturnValue().Set(w(a,0)+w(a,11)); }
static void bind(A a){ M=(char*)a[0].As<SharedArrayBuffer>()->GetBackingStore()->Data(); }
NODE_MODULE_INIT() {
  Isolate *iso = Isolate::GetCurrent();
  static const CFunction cp=CFunction::Make(fp), cr=CFunction::Make(fr), cn=CFunction::Make(fn);
  auto set=[&](const char*n,FunctionCallback f,const CFunction*c){
    auto t=FunctionTemplate::New(iso,f,{},{},0,ConstructorBehavior::kThrow,SideEffectType::kHasSideEffect,c);
    exports->Set(context,String::NewFromUtf8(iso,n).ToLocalChecked(),t->GetFunction(context).ToLocalChecked()).Check(); };
  set("bind",bind,nullptr); set("propagate",sp,&cp); set("replay",sr,&cr); set("nop",sn,&cn);
}
