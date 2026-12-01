// What the Importers' C++ shares. Every input is untrusted: a failure ends the call for good, and the
// caller throws the instance away.
#pragma once

#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#ifdef __wasm__
#include <wasm_simd128.h>
#define EXPORT(name) __attribute__((export_name(#name))) extern "C"
#else
#define EXPORT(name) extern "C"
#endif

using u8 = uint8_t;
using i16 = int16_t;
using u16 = uint16_t;
using i32 = int32_t;
using u32 = uint32_t;
using u64 = uint64_t;
using f32 = float;
using f64 = double;

/** Ends the call with this message, in which `%` stands for `value`. */
[[noreturn]] void fail(const char *message, u32 value = 0);

#ifdef ICICLE_COUNTED
/** What was done since the last call of `work`, in steps that take about as long as each other. */
extern f64 workDone;
#define COUNT_WORK() (workDone += 1)
#else
#define COUNT_WORK() ((void)0)
#endif

/** An owned array; fails when there is no memory for it. */
template <class T> struct Array {
  T *data = nullptr;
  size_t size = 0;

  Array() = default;
  explicit Array(u64 count, bool zeroed = false) { allocate(count, zeroed); }
  Array(const Array &) = delete;
  Array &operator=(const Array &) = delete;
  ~Array() { free(data); }

  void allocate(u64 count, bool zeroed = false) {
    free(data);
    data = nullptr;
    // Half the address space, so differences of pointers into an array never overflow.
    if (count > PTRDIFF_MAX / sizeof(T)) fail("it needs more memory than there is");
    size = (size_t)count;
    data = (T *)(zeroed ? calloc(size ? size : 1, sizeof(T)) : malloc(size ? size * sizeof(T) : 1));
    if (!data) fail("it needs more memory than there is");
  }
  /** Keeps the elements there are. */
  void grow(u64 count) {
    if (count > PTRDIFF_MAX / sizeof(T)) fail("it needs more memory than there is");
    T *grown = (T *)realloc(data, (size_t)count * sizeof(T));
    if (!grown) fail("it needs more memory than there is");
    data = grown;
    size = (size_t)count;
  }
  void clear() {
    free(data);
    data = nullptr;
    size = 0;
  }
  /** Hands the memory to the caller. */
  T *release() {
    T *given = data;
    data = nullptr;
    size = 0;
    return given;
  }
  T &operator[](size_t i) {
#ifdef ICICLE_CHECKED
    if (i >= size) abort();
#endif
    return data[i];
  }
  const T &operator[](size_t i) const {
#ifdef ICICLE_CHECKED
    if (i >= size) abort();
#endif
    return data[i];
  }
};

struct Image {
  u32 width = 0, height = 0;
  /** RGBA8 rows from the top. */
  Array<u8> pixels;
};
bool isPng(const u8 *bytes, size_t length);
void decodePng(const u8 *bytes, size_t length, Image &image);
void decodeJpeg(const u8 *bytes, size_t length, Image &image);

// Vectors, as clang's on every target.
typedef u8 u8x16 __attribute__((vector_size(16)));
typedef i32 i32x4 __attribute__((vector_size(16)));
typedef u32 u32x4 __attribute__((vector_size(16)));
typedef f32 f32x2 __attribute__((vector_size(8)));
typedef f32 f32x4 __attribute__((vector_size(16)));
typedef f64 f64x2 __attribute__((vector_size(16)));
typedef int64_t i64x2 __attribute__((vector_size(16)));

template <class V, class T> inline V load(const T *from) {
  V v;
  memcpy(&v, from, sizeof v);
  return v;
}
template <class V, class T> inline void store(T *to, V v) { memcpy(to, &v, sizeof v); }
inline f64x2 low(f32x4 v) {
  return __builtin_convertvector(__builtin_shufflevector(v, v, 0, 1), f64x2);
}
inline f64x2 high(f32x4 v) {
  return __builtin_convertvector(__builtin_shufflevector(v, v, 2, 3), f64x2);
}
/** Two of them. */
inline f64x2 widen(const f32 *from) { return __builtin_convertvector(load<f32x2>(from), f64x2); }
inline f32x4 narrow(f64x2 a, f64x2 b) {
  return __builtin_shufflevector(__builtin_convertvector(a, f32x2), __builtin_convertvector(b, f32x2),
                                 0, 1, 2, 3);
}
inline f32x4 largest(f32x4 a, f32x4 b) {
#ifdef __wasm__
  return (f32x4)wasm_f32x4_pmax((v128_t)a, (v128_t)b);
#else
  return a < b ? b : a;
#endif
}
inline f64x2 largest(f64x2 a, f64x2 b) {
#ifdef __wasm__
  return (f64x2)wasm_f64x2_pmax((v128_t)a, (v128_t)b);
#else
  return a < b ? b : a;
#endif
}
inline f64x2 smallest(f64x2 a, f64x2 b) {
#ifdef __wasm__
  return (f64x2)wasm_f64x2_pmin((v128_t)a, (v128_t)b);
#else
  return b < a ? b : a;
#endif
}
/** A bit per lane that is true. */
inline u32 bits(i64x2 v) {
#ifdef __wasm__
  return wasm_i64x2_bitmask((v128_t)v);
#else
  return (v[0] & 1) | (v[1] & 2);
#endif
}
