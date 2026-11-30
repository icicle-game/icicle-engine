// The mip chain of an RGBA8 image, filtered in linear light.
#include "import.h"

#include <math.h>

static constexpr u32 steps = 65535;
// Filled by JavaScript, which has the one power function every Host shares.
static f32 linearOf[256];
static u8 srgbOf[steps + 1];
EXPORT(linear_of_srgb) f32 *linear_of_srgb() { return linearOf; }
EXPORT(srgb_of_linear) u8 *srgb_of_linear() { return srgbOf; }

namespace {
struct Filter {
  bool srgb;
  /** By byte: its color in linear light, and its alpha. */
  f32 color[256], alpha[256];

  explicit Filter(bool srgb) : srgb(srgb) {
    for (u32 i = 0; i < 256; i++) {
      alpha[i] = (f32)(i / 255.0);
      color[i] = srgb ? linearOf[i] : alpha[i];
    }
  }
  f32x4 texel(const u8 *p) const { return {color[p[0]], color[p[1]], color[p[2]], alpha[p[3]]}; }

  /** Writes a texel of linear light. */
  void write(f32x4 v, u8 *out) const {
    f32 c[4];
    store(c, v);
    for (u32 k = 0; k < 4; k++) {
      f64 unit = c[k] < 0 ? 0 : c[k] > 1 ? 1 : c[k];
      out[k] = srgb && k < 3 ? srgbOf[(u32)(unit * steps + 0.5)] : (u8)(unit * 255 + 0.5);
    }
  }
  static f32x4 average(f32x4 a, f32x4 b, f32x4 c, f32x4 d) {
    return narrow((low(a) + low(b) + low(c) + low(d)) * 0.25, (high(a) + high(b) + high(c) + high(d)) * 0.25);
  }
};

u32 nearest(u32 i, u32 from, u32 to) { return (u32)floor((i + 0.5) * from / to); }
/** The two texels, of `from`, that texel `i` of `to` lies between, and how far it is to the second. */
struct Between {
  u32 a, b;
  f64 t;
  Between(u32 i, u32 from, u32 to) {
    f64 at = (i + 0.5) * from / to - 0.5, whole = floor(at);
    t = at - whole;
    auto clamp = [&](f64 v) { return (u32)(v < 0 ? 0 : v > from - 1 ? from - 1 : v); };
    a = clamp(whole);
    b = clamp(whole + 1);
  }
};
}  // namespace

/**
 * The levels of an image resampled to `size` x `size`, a power of two, down to 1 x 1, one after
 * another, for the caller to release.
 */
EXPORT(mip_chain) u8 *mip_chain(const u8 *pixels, u32 width, u32 height, u32 size, u32 byNearest, u32 srgb) {
  Filter filter(srgb);
  u64 total = 0;
  for (u32 s = size; s; s /= 2) total += (u64)s * s * 4;
  Array<u8> out(total);
  if (width == size && height == size) {
    memcpy(out.data, pixels, (size_t)size * size * 4);
  } else if (byNearest) {
    for (u32 y = 0; y < size; y++) {
      const u8 *row = pixels + (size_t)nearest(y, height, size) * width * 4;
      for (u32 x = 0; x < size; x++)
        memcpy(out.data + ((size_t)y * size + x) * 4, row + (size_t)nearest(x, width, size) * 4, 4);
    }
  } else {
    Array<Between> columns(size);
    for (u32 x = 0; x < size; x++) columns[x] = Between(x, width, size);
    for (u32 y = 0; y < size; y++) {
      Between r(y, height, size);
      const u8 *top = pixels + (size_t)r.a * width * 4, *bottom = pixels + (size_t)r.b * width * 4;
      for (u32 x = 0; x < size; x++) {
        Between c = columns[x];
        f32x4 a = filter.texel(top + (size_t)c.a * 4), b = filter.texel(top + (size_t)c.b * 4);
        f32x4 d = filter.texel(bottom + (size_t)c.a * 4), e = filter.texel(bottom + (size_t)c.b * 4);
        auto mix = [&](auto half) {
          f64x2 above = half(a) * (1 - c.t) + half(b) * c.t, below = half(d) * (1 - c.t) + half(e) * c.t;
          return above * (1 - r.t) + below * r.t;
        };
        filter.write(narrow(mix([](f32x4 v) { return low(v); }), mix([](f32x4 v) { return high(v); })),
                     out.data + ((size_t)y * size + x) * 4);
      }
    }
  }

  u32 half = size / 2;
  Array<f32> light((u64)half * half * 4);
  u8 *level = out.data + (size_t)size * size * 4;
  for (u32 s = half; s; s /= 2) {
    for (u32 y = 0; y < s; y++) {
      for (u32 x = 0; x < s; x++) {
        size_t from = ((size_t)y * 2 * (s * 2) + x * 2) * 4, below = from + (size_t)s * 8;
        f32x4 v;
        if (s == half) {
          const u8 *p = out.data;
          v = Filter::average(filter.texel(p + from), filter.texel(p + from + 4), filter.texel(p + below),
                              filter.texel(p + below + 4));
        } else {
          // The level before, which this one overwrites from behind.
          const f32 *p = light.data;
          v = Filter::average(load<f32x4>(p + from), load<f32x4>(p + from + 4), load<f32x4>(p + below),
                              load<f32x4>(p + below + 4));
        }
        store(light.data + ((size_t)y * s + x) * 4, v);
        filter.write(v, level + ((size_t)y * s + x) * 4);
      }
    }
    level += (size_t)s * s * 4;
  }
  return out.release();
}
