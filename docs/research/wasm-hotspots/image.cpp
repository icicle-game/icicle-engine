// Prototype: PNG (libdeflate) and JPEG (a port of jpeg-js's arithmetic) to RGBA8, and the mip chain of
// image-importer.ts, giving its bytes.
#include <math.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <wasm_simd128.h>

#include "libdeflate/libdeflate.h"

#define EXPORT(n) __attribute__((export_name(#n))) extern "C"
typedef uint8_t u8;
typedef double f64;

EXPORT(alloc) void *alloc(size_t n) { return malloc(n); }
EXPORT(release) void release(void *p) { free(p); }

static int outW, outH;
EXPORT(image_width) int image_width() { return outW; }
EXPORT(image_height) int image_height() { return outH; }

// ---------------------------------------------------------------- PNG, 8-bit gray/RGB/RGBA/palette, no interlace
static uint32_t be32(const u8 *p) { return (uint32_t)p[0] << 24 | p[1] << 16 | p[2] << 8 | p[3]; }

static inline u8 paeth(int a, int b, int c) {
  int p = a + b - c, pa = abs(p - a), pb = abs(p - b), pc = abs(p - c);
  return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
}

template <int BPP> static void unfilter(u8 *cur, const u8 *prev, int n, int type) {
  switch (type) {
    case 0: break;
    case 1:
      for (int i = BPP; i < n; i++) cur[i] += cur[i - BPP];
      break;
    case 2:
      for (int i = 0; i < n; i++) cur[i] += prev[i];
      break;
    case 3:
      for (int i = 0; i < BPP; i++) cur[i] += prev[i] >> 1;
      for (int i = BPP; i < n; i++) cur[i] += (cur[i - BPP] + prev[i]) >> 1;
      break;
    case 4: {
      int a[BPP] = {}, c[BPP] = {};
      for (int i = 0; i < n; i += BPP)
        for (int k = 0; k < BPP; k++) {
          int b = prev[i + k];
          int pa = abs(b - c[k]), pb = abs(a[k] - c[k]), pc = abs(a[k] + b - 2 * c[k]);
          int m = pb < pa ? pb : pa;
          int best = pb < pa ? b : a[k];
          best = pc < m ? c[k] : best;
          a[k] = cur[i + k] = (u8)(cur[i + k] + best);
          c[k] = b;
        }
      break;
    }
  }
}

/** RGBA8, or null for what the prototype does not take. */
EXPORT(png_decode) u8 *png_decode(const u8 *d, int len) {
  static const u8 sig[8] = {0x89, 'P', 'N', 'G', 13, 10, 26, 10};
  if (len < 33 || memcmp(d, sig, 8)) return nullptr;
  int w = be32(d + 16), h = be32(d + 20), depth = d[24], type = d[25], lace = d[28];
  if (depth != 8 || lace) return nullptr;
  int ch = type == 0 ? 1 : type == 2 ? 3 : type == 3 ? 1 : type == 4 ? 2 : type == 6 ? 4 : 0;
  if (!ch) return nullptr;
  u8 *z = (u8 *)malloc(len);
  int zn = 0;
  const u8 *pal = nullptr, *trns = nullptr;
  int trn = 0;
  for (int at = 8; at + 12 <= len;) {
    uint32_t n = be32(d + at);
    const u8 *t = d + at + 4, *p = t + 4;
    if (at + 12 + (int64_t)n > len) break;
    if (!memcmp(t, "IDAT", 4)) {
      memcpy(z + zn, p, n);
      zn += n;
    } else if (!memcmp(t, "PLTE", 4)) pal = p;
    else if (!memcmp(t, "tRNS", 4)) {
      trns = p;
      trn = n;
    } else if (!memcmp(t, "IEND", 4)) break;
    at += 12 + n;
  }
  size_t stride = (size_t)w * ch, rawN = (stride + 1) * h;
  if ((trns && type != 3) || (type == 3 && !pal)) {
    free(z);
    return nullptr;
  }
  u8 *raw = (u8 *)malloc(rawN + 16);
  libdeflate_decompressor *dec = libdeflate_alloc_decompressor();
  int r = libdeflate_zlib_decompress(dec, z, zn, raw, rawN, nullptr);
  libdeflate_free_decompressor(dec);
  free(z);
  if (r) {
    free(raw);
    return nullptr;
  }
  u8 *zero = (u8 *)calloc(stride + 16, 1), *prev = zero;
  u8 *out = (u8 *)malloc((size_t)w * h * 4);
  for (int y = 0; y < h; y++) {
    u8 *cur = raw + y * (stride + 1) + 1;
    int f = cur[-1];
    if (ch == 4) unfilter<4>(cur, prev, stride, f);
    else if (ch == 3) unfilter<3>(cur, prev, stride, f);
    else if (ch == 2) unfilter<2>(cur, prev, stride, f);
    else unfilter<1>(cur, prev, stride, f);
    prev = cur;
    u8 *o = out + (size_t)y * w * 4;
    if (ch == 4) memcpy(o, cur, stride);
    else if (ch == 3) {
      int x = 0;
      for (; x + 6 <= w; x += 4) {
        v128_t v = wasm_v128_load(cur + x * 3);
        v = wasm_i8x16_shuffle(v, wasm_i8x16_const_splat(-1), 0, 1, 2, 16, 3, 4, 5, 16, 6, 7, 8, 16, 9, 10, 11, 16);
        wasm_v128_store(o + x * 4, v);
      }
      for (; x < w; x++) {
        o[x * 4] = cur[x * 3];
        o[x * 4 + 1] = cur[x * 3 + 1];
        o[x * 4 + 2] = cur[x * 3 + 2];
        o[x * 4 + 3] = 255;
      }
    } else if (type == 3)
      for (int x = 0; x < w; x++) {
        int i = cur[x];
        memcpy(o + x * 4, pal + i * 3, 3);
        o[x * 4 + 3] = trns && i < trn ? trns[i] : 255;
      }
    else
      for (int x = 0; x < w; x++) {
        o[x * 4] = o[x * 4 + 1] = o[x * 4 + 2] = cur[x * ch];
        o[x * 4 + 3] = ch == 2 ? cur[x * 2 + 1] : 255;
      }
  }
  free(zero);
  free(raw);
  outW = w;
  outH = h;
  return out;
}

// ---------------------------------------------------------------- JPEG, baseline and progressive
static const u8 zigzag[80] = {0,  1,  8,  16, 9,  2,  3,  10, 17, 24, 32, 25, 18, 11, 4,  5,  12, 19, 26, 33, 40, 48,
                              41, 34, 27, 20, 13, 6,  7,  14, 21, 28, 35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23,
                              30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63, 63, 63};
enum { C1 = 4017, S1 = 799, C3 = 3406, S3 = 2276, C6 = 1567, S6 = 3784, R2 = 5793, H2 = 2896 };

struct Huff {
  int16_t fast[512];  // length << 8 | value, or -1
  int32_t maxcode[18], delta[17];
  u8 values[256];
  bool set = false;
  void build(const u8 *lens, const u8 *vals, int n) {
    set = true;
    memcpy(values, vals, n);
    memset(fast, 0xff, sizeof fast);
    int code = 0, k = 0;
    for (int l = 1; l <= 16; l++) {
      delta[l] = k - code;
      for (int i = 0; i < lens[l - 1]; i++, k++, code++)
        if (l <= 9)
          for (int j = 0; j < 1 << (9 - l); j++) fast[(code << (9 - l) | j) & 511] = l << 8 | vals[k];
      maxcode[l] = lens[l - 1] ? code : -1;
      if (lens[l - 1]) maxcode[l] = code;  // one past
      code <<= 1;
    }
  }
};
struct Comp {
  int id, h, v, tq, bw, bh, bwM, bhM, pred, dc, ac;
  int16_t *coef;
  u8 *pix;
};
struct Bits {
  const u8 *d;
  int at, len;
  uint64_t buf = 0;
  int n = 0;
  void fill() {
    while (n <= 48) {
      int b = 0;
      if (at < len) {
        b = d[at];
        if (b == 0xff) {
          if (at + 1 < len && d[at + 1] == 0) at += 2;
          else b = 0;  // a marker: zeros from here
        } else at++;
      }
      buf = buf << 8 | b;
      n += 8;
    }
  }
  int peek(int k) { return (int)(buf >> (n - k)) & ((1 << k) - 1); }
  int get(int k) {
    if (k == 0) return 0;
    if (n < k) fill();
    n -= k;
    return (int)(buf >> n) & ((1 << k) - 1);
  }
  int huff(const Huff &h) {
    if (n < 16) fill();
    int f = h.fast[peek(9)];
    if (f >= 0) {
      n -= f >> 8;
      return f & 255;
    }
    for (int l = 10; l <= 16; l++) {
      int c = peek(l);
      if (h.maxcode[l] >= 0 && c < h.maxcode[l] && c + h.delta[l] >= 0) {
        n -= l;
        return h.values[(c + h.delta[l]) & 255];
      }
    }
    n -= 16;
    return 0;
  }
  int extend(int k) {
    if (k == 0) return 0;
    int v = get(k);
    return v >= 1 << (k - 1) ? v : v + (-1 << k) + 1;
  }
};

static inline int mul(int a, int b) { return (int)((uint32_t)a * (uint32_t)b); }
static void idct(const int16_t *zz, const int *qt, u8 *out, int stride) {
  int p[64];
  for (int i = 0; i < 64; i++) p[i] = zz[i] * qt[i];
  int v0, v1, v2, v3, v4, v5, v6, v7, t;
  for (int i = 0; i < 8; i++) {
    int *q = p + 8 * i;
    if (!(q[1] | q[2] | q[3] | q[4] | q[5] | q[6] | q[7])) {
      t = (mul(R2, q[0]) + 512) >> 10;
      for (int k = 0; k < 8; k++) q[k] = t;
      continue;
    }
    v0 = (mul(R2, q[0]) + 128) >> 8; v1 = (mul(R2, q[4]) + 128) >> 8; v2 = q[2]; v3 = q[6];
    v4 = (mul(H2, q[1] - q[7]) + 128) >> 8; v7 = (mul(H2, q[1] + q[7]) + 128) >> 8; v5 = q[3] << 4; v6 = q[5] << 4;
    t = (v0 - v1 + 1) >> 1; v0 = (v0 + v1 + 1) >> 1; v1 = t;
    t = (mul(v2, S6) + mul(v3, C6) + 128) >> 8; v2 = (mul(v2, C6) - mul(v3, S6) + 128) >> 8; v3 = t;
    t = (v4 - v6 + 1) >> 1; v4 = (v4 + v6 + 1) >> 1; v6 = t;
    t = (v7 + v5 + 1) >> 1; v5 = (v7 - v5 + 1) >> 1; v7 = t;
    t = (v0 - v3 + 1) >> 1; v0 = (v0 + v3 + 1) >> 1; v3 = t;
    t = (v1 - v2 + 1) >> 1; v1 = (v1 + v2 + 1) >> 1; v2 = t;
    t = (mul(v4, S3) + mul(v7, C3) + 2048) >> 12; v4 = (mul(v4, C3) - mul(v7, S3) + 2048) >> 12; v7 = t;
    t = (mul(v5, S1) + mul(v6, C1) + 2048) >> 12; v5 = (mul(v5, C1) - mul(v6, S1) + 2048) >> 12; v6 = t;
    q[0] = v0 + v7; q[7] = v0 - v7; q[1] = v1 + v6; q[6] = v1 - v6; q[2] = v2 + v5; q[5] = v2 - v5; q[3] = v3 + v4; q[4] = v3 - v4;
  }
  // Columns, four at a time; the all-zero shortcut gives different roundings, so it stays, per lane.
  for (int i = 0; i < 8; i += 4) {
    v128_t q[8];
    for (int k = 0; k < 8; k++) q[k] = wasm_v128_load(p + k * 8 + i);
    v128_t any = wasm_v128_or(wasm_v128_or(wasm_v128_or(q[1], q[2]), wasm_v128_or(q[3], q[4])), wasm_v128_or(wasm_v128_or(q[5], q[6]), q[7]));
    v128_t flat = wasm_i32x4_eq(any, wasm_i32x4_const_splat(0));
    auto M = [](v128_t a, int b) { return wasm_i32x4_mul(a, wasm_i32x4_splat(b)); };
    auto A = [](v128_t a, v128_t b) { return wasm_i32x4_add(a, b); };
    auto S = [](v128_t a, v128_t b) { return wasm_i32x4_sub(a, b); };
    auto Sh = [](v128_t a, int r, int s) { return wasm_i32x4_shr(wasm_i32x4_add(a, wasm_i32x4_splat(r)), s); };
    v128_t dc = Sh(M(q[0], R2), 8192, 14);
    v128_t v0 = Sh(M(q[0], R2), 2048, 12), v1 = Sh(M(q[4], R2), 2048, 12), v2 = q[2], v3 = q[6];
    v128_t v4 = Sh(M(S(q[1], q[7]), H2), 2048, 12), v7 = Sh(M(A(q[1], q[7]), H2), 2048, 12), v5 = q[3], v6 = q[5], t;
    t = Sh(S(v0, v1), 1, 1); v0 = Sh(A(v0, v1), 1, 1); v1 = t;
    t = Sh(A(M(v2, S6), M(v3, C6)), 2048, 12); v2 = Sh(S(M(v2, C6), M(v3, S6)), 2048, 12); v3 = t;
    t = Sh(S(v4, v6), 1, 1); v4 = Sh(A(v4, v6), 1, 1); v6 = t;
    t = Sh(A(v7, v5), 1, 1); v5 = Sh(S(v7, v5), 1, 1); v7 = t;
    t = Sh(S(v0, v3), 1, 1); v0 = Sh(A(v0, v3), 1, 1); v3 = t;
    t = Sh(S(v1, v2), 1, 1); v1 = Sh(A(v1, v2), 1, 1); v2 = t;
    t = Sh(A(M(v4, S3), M(v7, C3)), 2048, 12); v4 = Sh(S(M(v4, C3), M(v7, S3)), 2048, 12); v7 = t;
    t = Sh(A(M(v5, S1), M(v6, C1)), 2048, 12); v5 = Sh(S(M(v5, C1), M(v6, S1)), 2048, 12); v6 = t;
    v128_t o[8] = {A(v0, v7), A(v1, v6), A(v2, v5), A(v3, v4), S(v3, v4), S(v2, v5), S(v1, v6), S(v0, v7)};
    for (int k = 0; k < 8; k++) wasm_v128_store(p + k * 8 + i, wasm_v128_bitselect(dc, o[k], flat));
  }
  for (int y = 0; y < 8; y++) {
    v128_t a = wasm_v128_load(p + y * 8), b = wasm_v128_load(p + y * 8 + 4), e = wasm_i32x4_const_splat(8), c = wasm_i32x4_const_splat(128);
    a = wasm_i32x4_add(wasm_i32x4_shr(wasm_i32x4_add(a, e), 4), c);
    b = wasm_i32x4_add(wasm_i32x4_shr(wasm_i32x4_add(b, e), 4), c);
    v128_t s = wasm_i16x8_narrow_i32x4(a, b);
    wasm_v128_store64_lane(out + y * stride, wasm_u8x16_narrow_i16x8(s, s), 0);
  }
}

static int16_t *greenOf;
static int16_t redOf[256], blueOf[256];
static void colorTables() {
  if (greenOf) return;
  greenOf = (int16_t *)malloc(65536 * 2);
  for (int i = 0; i < 256; i++) {
    redOf[i] = (int16_t)floor(1.402 * (i - 128));
    blueOf[i] = (int16_t)floor(1.772 * (i - 128));
    for (int j = 0; j < 256; j++) greenOf[i << 8 | j] = (int16_t)floor(1000 - 0.3441363 * (i - 128) - 0.71413636 * (j - 128)) - 1000;
  }
}
static inline u8 clamp8(int v) { return v < 0 ? 0 : v > 255 ? 255 : v; }

/** RGBA8 of a gray or YCbCr JPEG, or null for what the prototype does not take. */
EXPORT(jpeg_decode) u8 *jpeg_decode(const u8 *d, int len) {
  if (len < 4 || d[0] != 0xff || d[1] != 0xd8) return nullptr;
  static int qt[4][64];
  static Huff hdc[4], hac[4];
  Comp c[3];
  int nc = 0, w = 0, h = 0, restart = 0, maxH = 1, maxV = 1, mw = 0, mh = 0;
  bool progressive = false, bad = false;
  for (int at = 2; at + 4 <= len && !bad;) {
    if (d[at] != 0xff) {
      at++;
      continue;
    }
    int m = d[at + 1];
    if (m == 0xff) {
      at++;
      continue;
    }
    if (m == 0xd9) break;
    if (m == 0 || (m >= 0xd0 && m <= 0xd7)) {
      at += 2;
      continue;
    }
    int n = d[at + 2] << 8 | d[at + 3];
    const u8 *p = d + at + 4, *end = d + at + 2 + n;
    if (m == 0xdb) {
      while (p < end) {
        int s = *p++;
        for (int i = 0; i < 64; i++) {
          int v = s >> 4 ? p[0] << 8 | p[1] : p[0];
          p += s >> 4 ? 2 : 1;
          qt[s & 3][zigzag[i]] = v;
        }
      }
    } else if (m == 0xc0 || m == 0xc1 || m == 0xc2) {
      progressive = m == 0xc2;
      h = p[1] << 8 | p[2];
      w = p[3] << 8 | p[4];
      nc = p[5];
      if ((nc != 1 && nc != 3) || p[0] != 8) return nullptr;
      for (int i = 0; i < nc; i++) {
        const u8 *q = p + 6 + i * 3;
        c[i] = {q[0], q[1] >> 4, q[1] & 15, q[2] & 3};
        if (c[i].h > maxH) maxH = c[i].h;
        if (c[i].v > maxV) maxV = c[i].v;
      }
      mw = (w + 8 * maxH - 1) / (8 * maxH);
      mh = (h + 8 * maxV - 1) / (8 * maxV);
      for (int i = 0; i < nc; i++) {
        c[i].bw = (((w + 7) / 8) * c[i].h + maxH - 1) / maxH;
        c[i].bh = (((h + 7) / 8) * c[i].v + maxV - 1) / maxV;
        c[i].bwM = mw * c[i].h;
        c[i].bhM = mh * c[i].v;
        c[i].coef = (int16_t *)calloc((size_t)c[i].bwM * c[i].bhM * 64, 2);
      }
    } else if (m == 0xc4) {
      while (p < end) {
        int s = *p++, sum = 0;
        for (int i = 0; i < 16; i++) sum += p[i];
        ((s >> 4) ? hac : hdc)[s & 3].build(p, p + 16, sum);
        p += 16 + sum;
      }
    } else if (m == 0xdd) restart = p[0] << 8 | p[1];
    else if (m == 0xda) {
      int ns = *p++;
      Comp *sc[3];
      for (int i = 0; i < ns; i++) {
        for (int k = 0; k < nc; k++)
          if (c[k].id == p[0]) sc[i] = &c[k];
        sc[i]->dc = p[1] >> 4 & 3;
        sc[i]->ac = p[1] & 3;
        p += 2;
      }
      int ss = p[0], se = p[1], ah = p[2] >> 4, al = p[2] & 15;
      Bits b{d, at + 2 + n, len};
      int eob = 0;
      auto block = [&](Comp &k, int16_t *z) {
        if (!progressive) {
          z[0] = k.pred += b.extend(b.huff(hdc[k.dc]));
          for (int i = 1; i < 64; i++) {
            int rs = b.huff(hac[k.ac]), s = rs & 15, r = rs >> 4;
            if (s == 0) {
              if (r < 15) break;
              i += 15;
              continue;
            }
            i += r;
            z[zigzag[i & 63]] = b.extend(s);
          }
        } else if (ss == 0) {
          if (ah == 0) z[0] = k.pred += b.extend(b.huff(hdc[k.dc])) * (1 << al);
          else if (b.get(1)) z[0] |= 1 << al;
        } else if (ah == 0) {
          if (eob > 0) {
            eob--;
            return;
          }
          for (int i = ss; i <= se; i++) {
            int rs = b.huff(hac[k.ac]), s = rs & 15, r = rs >> 4;
            if (s == 0) {
              if (r < 15) {
                eob = b.get(r) + (1 << r) - 1;
                break;
              }
              i += 15;
              continue;
            }
            i += r;
            z[zigzag[i & 63]] = b.extend(s) * (1 << al);
          }
        } else {
          int one = 1 << al, i = ss;
          auto fix = [&](int16_t &v) {
            if (b.get(1)) v += v < 0 ? -one : one;
          };
          if (eob == 0) {
            for (; i <= se; i++) {
              int rs = b.huff(hac[k.ac]), s = rs & 15, r = rs >> 4, val = 0;
              if (s == 0) {
                if (r < 15) {
                  eob = b.get(r) + (1 << r);
                  break;
                }
              } else val = b.get(1) ? one : -one;
              for (; i <= se; i++) {
                int16_t &v = z[zigzag[i]];
                if (v) fix(v);
                else if (r-- == 0) {
                  if (val) v = val;
                  break;
                }
              }
            }
          }
          if (eob > 0) {
            for (; i <= se; i++)
              if (z[zigzag[i]]) fix(z[zigzag[i]]);
            eob--;
          }
        }
      };
      int total = ns == 1 ? sc[0]->bw * sc[0]->bh : mw * mh;
      int every = restart ? restart : total;
      for (int mcu = 0; mcu < total;) {
        for (int i = 0; i < ns; i++) sc[i]->pred = 0;
        eob = 0;
        for (int k = 0; k < every && mcu < total; k++, mcu++) {
          if (ns == 1) {
            Comp &q = *sc[0];
            block(q, q.coef + ((size_t)(mcu / q.bw) * q.bwM + mcu % q.bw) * 64);
          } else
            for (int i = 0; i < ns; i++) {
              Comp &q = *sc[i];
              for (int y = 0; y < q.v; y++)
                for (int x = 0; x < q.h; x++)
                  block(q, q.coef + ((size_t)((mcu / mw) * q.v + y) * q.bwM + (mcu % mw) * q.h + x) * 64);
            }
        }
        b.n = 0;
        b.buf = 0;
        // On to the next marker; a restart goes on.
        while (b.at + 1 < len && !(d[b.at] == 0xff && d[b.at + 1] != 0)) b.at++;
        if (b.at + 1 < len && d[b.at + 1] >= 0xd0 && d[b.at + 1] <= 0xd7) b.at += 2;
        else break;
      }
      at = b.at;
      continue;
    }
    at += 2 + n;
  }
  if (!nc) return nullptr;
  for (int i = 0; i < nc; i++) {
    Comp &k = c[i];
    int stride = k.bwM * 8;
    k.pix = (u8 *)malloc((size_t)stride * k.bhM * 8);
    for (int y = 0; y < k.bh; y++)
      for (int x = 0; x < k.bw; x++) idct(k.coef + ((size_t)y * k.bwM + x) * 64, qt[k.tq], k.pix + (size_t)y * 8 * stride + x * 8, stride);
    free(k.coef);
  }
  u8 *out = (u8 *)malloc((size_t)w * h * 4);
  colorTables();
  f64 sx[3], sy[3];
  for (int i = 0; i < nc; i++) {
    sx[i] = (f64)c[i].h / maxH;
    sy[i] = (f64)c[i].v / maxV;
  }
  for (int y = 0; y < h; y++) {
    u8 *o = out + (size_t)y * w * 4;
    const u8 *l[3];
    for (int i = 0; i < nc; i++) l[i] = c[i].pix + (size_t)(int)(y * sy[i]) * c[i].bwM * 8;
    if (nc == 1) {
      for (int x = 0; x < w; x++) {
        o[x * 4] = o[x * 4 + 1] = o[x * 4 + 2] = l[0][(int)(x * sx[0])];
        o[x * 4 + 3] = 255;
      }
      continue;
    }
    bool half = sx[0] == 1 && sx[1] == 0.5 && sx[2] == 0.5, full = sx[0] == 1 && sx[1] == 1 && sx[2] == 1;
    if (half || full) {
      int s = half ? 1 : 0;
      for (int x = 0; x < w; x++) {
        int Y = l[0][x], cb = l[1][x >> s], cr = l[2][x >> s];
        o[x * 4] = clamp8(Y + redOf[cr]);
        o[x * 4 + 1] = clamp8(Y + greenOf[cb << 8 | cr]);
        o[x * 4 + 2] = clamp8(Y + blueOf[cb]);
        o[x * 4 + 3] = 255;
      }
    } else
      for (int x = 0; x < w; x++) {
        int Y = l[0][(int)(x * sx[0])], cb = l[1][(int)(x * sx[1])], cr = l[2][(int)(x * sx[2])];
        o[x * 4] = clamp8(Y + redOf[cr]);
        o[x * 4 + 1] = clamp8(Y + greenOf[cb << 8 | cr]);
        o[x * 4 + 2] = clamp8(Y + blueOf[cb]);
        o[x * 4 + 3] = 255;
      }
  }
  for (int i = 0; i < nc; i++) free(c[i].pix);
  outW = w;
  outH = h;
  return out;
}

// ---------------------------------------------------------------- mips
static float linearOf[256], unitOf[256];
static u8 *srgbOf;
/** The two tables, as JS computes them (its Math.pow), so the bytes are the same. */
EXPORT(mip_tables) float *mip_tables() {
  if (!srgbOf) srgbOf = (u8 *)malloc(65536);
  for (int i = 0; i < 256; i++) unitOf[i] = (float)(i / 255.0);
  return linearOf;
}
EXPORT(mip_srgb) u8 *mip_srgb() { return srgbOf; }

static void fromLinear(const float *p, u8 *out, size_t texels, bool srgb) {
  const v128_t lo = wasm_f32x4_const_splat(0), hi = wasm_f32x4_const_splat(1);
  const v128_t k = srgb ? wasm_f64x2_const_splat(65535) : wasm_f64x2_const_splat(255), half = wasm_f64x2_const_splat(0.5);
  for (size_t i = 0; i < texels; i++) {
    v128_t v = wasm_f32x4_pmin(wasm_f32x4_pmax(wasm_v128_load(p + i * 4), lo), hi);
    v128_t a = wasm_i32x4_trunc_sat_f64x2_zero(wasm_f64x2_add(wasm_f64x2_mul(wasm_f64x2_promote_low_f32x4(v), k), half));
    v128_t high = wasm_i32x4_shuffle(v, v, 2, 3, 2, 3);
    v128_t b2 = wasm_f64x2_promote_low_f32x4(high);
    v128_t b = wasm_i32x4_trunc_sat_f64x2_zero(wasm_f64x2_add(wasm_f64x2_mul(b2, srgb ? wasm_f64x2_const(65535, 255) : k), half));
    if (srgb) {
      out[i * 4] = srgbOf[wasm_i32x4_extract_lane(a, 0)];
      out[i * 4 + 1] = srgbOf[wasm_i32x4_extract_lane(a, 1)];
      out[i * 4 + 2] = srgbOf[wasm_i32x4_extract_lane(b, 0)];
      out[i * 4 + 3] = wasm_i32x4_extract_lane(b, 1);
    } else {
      out[i * 4] = wasm_i32x4_extract_lane(a, 0);
      out[i * 4 + 1] = wasm_i32x4_extract_lane(a, 1);
      out[i * 4 + 2] = wasm_i32x4_extract_lane(b, 0);
      out[i * 4 + 3] = wasm_i32x4_extract_lane(b, 1);
    }
  }
}
static inline v128_t texel(const u8 *d, const float *t) { return wasm_f32x4_make(t[d[0]], t[d[1]], t[d[2]], unitOf[d[3]]); }
/** Adds four f32x4 in f64 and divides by 4, rounding to f32 once, as JS does. */
static inline v128_t average(v128_t a, v128_t b, v128_t c, v128_t d) {
  auto half = [&](auto pick) {
    return wasm_f64x2_mul(wasm_f64x2_add(wasm_f64x2_add(wasm_f64x2_add(pick(a), pick(b)), pick(c)), pick(d)), wasm_f64x2_const_splat(0.25));
  };
  v128_t lo = half([](v128_t v) { return wasm_f64x2_promote_low_f32x4(v); });
  v128_t hi = half([](v128_t v) { return wasm_f64x2_promote_low_f32x4(wasm_i32x4_shuffle(v, v, 2, 3, 2, 3)); });
  return wasm_i32x4_shuffle(wasm_f32x4_demote_f64x2_zero(lo), wasm_f32x4_demote_f64x2_zero(hi), 0, 1, 4, 5);
}

/** Every level of the size x size chain, one after another, from a w x h image. */
EXPORT(mip_chain) u8 *mip_chain(const u8 *src, int w, int h, int size, int nearest, int srgb) {
  size_t total = 0;
  for (int s = size; s >= 1; s >>= 1) total += (size_t)s * s * 4;
  u8 *out = (u8 *)malloc(total);
  const float *table = srgb ? linearOf : unitOf;
  if (w == size && h == size) memcpy(out, src, (size_t)size * size * 4);
  else if (nearest) {
    for (int y = 0; y < size; y++) {
      size_t row = (size_t)floor(((y + 0.5) * h) / size) * w;
      for (int x = 0; x < size; x++) memcpy(out + ((size_t)y * size + x) * 4, src + (row + (size_t)floor(((x + 0.5) * w) / size)) * 4, 4);
    }
  } else {
    float *line = (float *)malloc((size_t)size * 16);
    int *c0 = (int *)malloc(size * 4), *c1 = (int *)malloc(size * 4);
    f64 *tx = (f64 *)malloc(size * 8);
    auto clampi = [](f64 v, int n) { return (int)(v < 0 ? 0 : v > n - 1 ? n - 1 : v); };
    for (int x = 0; x < size; x++) {
      f64 fx = ((x + 0.5) * w) / size - 0.5;
      tx[x] = fx - floor(fx);
      c0[x] = clampi(floor(fx), w);
      c1[x] = clampi(floor(fx) + 1, w);
    }
    for (int y = 0; y < size; y++) {
      f64 fy = ((y + 0.5) * h) / size - 0.5, ty = fy - floor(fy);
      const u8 *r0 = src + (size_t)clampi(floor(fy), h) * w * 4, *r1 = src + (size_t)clampi(floor(fy) + 1, h) * w * 4;
      for (int x = 0; x < size; x++) {
        v128_t a = texel(r0 + c0[x] * 4, table), b = texel(r0 + c1[x] * 4, table), c = texel(r1 + c0[x] * 4, table), d = texel(r1 + c1[x] * 4, table);
        v128_t T = wasm_f64x2_splat(tx[x]), T1 = wasm_f64x2_splat(1 - tx[x]), U = wasm_f64x2_splat(ty), U1 = wasm_f64x2_splat(1 - ty);
        auto mix = [&](auto pick) {
          v128_t top = wasm_f64x2_add(wasm_f64x2_mul(pick(a), T1), wasm_f64x2_mul(pick(b), T));
          v128_t bot = wasm_f64x2_add(wasm_f64x2_mul(pick(c), T1), wasm_f64x2_mul(pick(d), T));
          return wasm_f32x4_demote_f64x2_zero(wasm_f64x2_add(wasm_f64x2_mul(top, U1), wasm_f64x2_mul(bot, U)));
        };
        v128_t lo = mix([](v128_t v) { return wasm_f64x2_promote_low_f32x4(v); });
        v128_t hi = mix([](v128_t v) { return wasm_f64x2_promote_low_f32x4(wasm_i32x4_shuffle(v, v, 2, 3, 2, 3)); });
        wasm_v128_store(line + x * 4, wasm_i32x4_shuffle(lo, hi, 0, 1, 4, 5));
      }
      fromLinear(line, out + (size_t)y * size * 4, size, srgb);
    }
    free(line);
    free(c0);
    free(c1);
    free(tx);
  }
  if (size == 1) return out;
  float *f = (float *)malloc((size_t)(size / 2) * (size / 2) * 16);
  u8 *at = out + (size_t)size * size * 4;
  int s = size / 2;
  for (int y = 0; y < s; y++)
    for (int x = 0; x < s; x++) {
      const u8 *p = out + ((size_t)y * 2 * size + x * 2) * 4, *q = p + size * 4;
      wasm_v128_store(f + ((size_t)y * s + x) * 4, average(texel(p, table), texel(p + 4, table), texel(q, table), texel(q + 4, table)));
    }
  for (;; s >>= 1) {
    fromLinear(f, at, (size_t)s * s, srgb);
    at += (size_t)s * s * 4;
    if (s == 1) break;
    int n = s / 2;
    for (int y = 0; y < n; y++)
      for (int x = 0; x < n; x++) {
        const float *p = f + ((size_t)y * 2 * s + x * 2) * 4, *q = p + s * 4;
        wasm_v128_store(f + ((size_t)y * n + x) * 4, average(wasm_v128_load(p), wasm_v128_load(p + 4), wasm_v128_load(q), wasm_v128_load(q + 4)));
      }
  }
  free(f);
  return out;
}
