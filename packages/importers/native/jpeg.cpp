// Baseline, extended and progressive Huffman JPEG of 8 bits per sample to RGBA8, with the arithmetic
// of jpeg-js (an integer inverse DCT, nearest chroma), whose pixels Textures have always had.
#include "import.h"

#include <math.h>
#include <new>

namespace {
constexpr u8 zigzag[64] = {0,  1,  8,  16, 9,  2,  3,  10, 17, 24, 32, 25, 18, 11, 4,  5,
                           12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6,  7,  14, 21, 28,
                           35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
                           58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63};
// A file can ask for every block to be visited again in a few bytes; no encoder writes this many.
constexpr u32 maxScans = 100;
constexpr u32 maxPixels = 100'000'000;
// The coefficients that all scans together may visit, and as many again as take the time a block does:
// twice what an encoder's scans of as many pixels as there may be visit.
constexpr u64 maxVisits = 2'000'000'000;
constexpr u32 visitsPerBlock = 8;

struct Huffman {
  /** By the next 9 bits: the code's length << 8 | its value, or 0. */
  u16 fast[512];
  /** By length: one past the last code, and what to add to a code for its value's index. */
  i32 end[17], delta[17];
  u8 values[256];

  void build(const u8 *counts, const u8 *from, u32 count) {
    memset(fast, 0, sizeof fast);
    memset(values, 0, sizeof values);
    memcpy(values, from, count);
    i32 code = 0, k = 0;
    for (i32 length = 1; length <= 16; length++) {
      delta[length] = k - code;
      for (u32 i = 0; i < counts[length - 1]; i++, k++, code++) {
        if (code >= 1 << length) fail("it has a Huffman table with more codes than fit");
        if (length > 9) continue;
        u32 first = (u32)code << (9 - length);
        for (u32 j = 0; j < 1u << (9 - length); j++) fast[first + j] = (u16)(length << 8 | values[k]);
      }
      end[length] = code;
      code <<= 1;
    }
  }
};

struct Component {
  u32 id, h, v, table;
  /** Blocks that hold pixels, and with those that pad the last MCUs. */
  u32 across, down, acrossMcus, downMcus;
  i32 predicted;
  u32 dc, ac;
  Array<i16> coefficients;
  Array<u8> pixels;

  i16 *block(u32 row, u32 column) {
    return coefficients.data + ((size_t)row * acrossMcus + column) * 64;
  }
};

/** The bits of a scan; zeros after its end, which `pastEnd` tells. */
struct Bits {
  const u8 *bytes;
  size_t at, length;
  u64 buffer = 0;
  i32 count = 0, padding = 0;

  void fill() {
    while (count <= 48) {
      u32 byte = 0;
      if (at < length && bytes[at] != 0xff) byte = bytes[at++];
      else if (at + 1 < length && bytes[at + 1] == 0) {
        byte = 0xff;
        at += 2;
      } else padding += 8;
      buffer = buffer << 8 | byte;
      count += 8;
    }
  }
  bool pastEnd() const { return count < padding; }
  /** Back to whole bytes, behind those used. */
  void align() {
    for (i32 unused = (count - padding) / 8; unused > 0; unused--)
      at -= at >= 2 && bytes[at - 1] == 0 && bytes[at - 2] == 0xff ? 2 : 1;
    buffer = 0;
    count = padding = 0;
  }
  u32 peek(i32 n) const { return (u32)(buffer >> (count - n)) & ((1u << n) - 1); }
  u32 get(i32 n) {
    if (!n) return 0;
    if (count < n) fill();
    count -= n;
    return (u32)(buffer >> count) & ((1u << n) - 1);
  }
  u32 code(const Huffman &table) {
    if (count < 16) fill();
    u32 fast = table.fast[peek(9)];
    if (fast) {
      count -= fast >> 8;
      return fast & 255;
    }
    for (i32 n = 10; n <= 16; n++) {
      i32 c = (i32)peek(n);
      if (c >= table.end[n] || c + table.delta[n] < 0) continue;
      count -= n;
      return table.values[(c + table.delta[n]) & 255];
    }
    fail("its data has a code no Huffman table has");
  }
  /** A signed number of `n` bits, 0 to 15. */
  i32 number(u32 n) {
    if (!n) return 0;
    i32 v = (i32)get(n);
    return v >= 1 << (n - 1) ? v : v - (1 << n) + 1;
  }
};

/** An int that wraps, as the numbers of the inverse DCT do. */
struct Wrapping {
  i32 v;
  friend Wrapping operator+(Wrapping a, Wrapping b) { return {(i32)((u32)a.v + (u32)b.v)}; }
  friend Wrapping operator-(Wrapping a, Wrapping b) { return {(i32)((u32)a.v - (u32)b.v)}; }
  friend Wrapping operator*(Wrapping a, i32 b) { return {(i32)((u32)a.v * (u32)b)}; }
  friend Wrapping operator+(Wrapping a, i32 b) { return a + Wrapping{b}; }
  friend Wrapping operator>>(Wrapping a, i32 n) { return {a.v >> n}; }
  friend Wrapping operator<<(Wrapping a, i32 n) { return {(i32)((u32)a.v << n)}; }
};
/** Four of them. */
struct Wrapping4 {
  u32x4 v;
  friend Wrapping4 operator+(Wrapping4 a, Wrapping4 b) { return {a.v + b.v}; }
  friend Wrapping4 operator-(Wrapping4 a, Wrapping4 b) { return {a.v - b.v}; }
  friend Wrapping4 operator*(Wrapping4 a, i32 b) { return {a.v * (u32)b}; }
  friend Wrapping4 operator+(Wrapping4 a, i32 b) { return {a.v + (u32)b}; }
  friend Wrapping4 operator>>(Wrapping4 a, i32 n) { return {(u32x4)((i32x4)a.v >> n)}; }
  friend Wrapping4 operator<<(Wrapping4 a, i32 n) { return {a.v << (u32)n}; }
};

constexpr i32 cos1 = 4017, sin1 = 799, cos3 = 3406, sin3 = 2276, cos6 = 1567, sin6 = 3784, sqrt2 = 5793,
              sqrtHalf = 2896;

/** One pass over eight numbers, `Step` apart; the row pass keeps 4 more bits than it gets. */
template <class T, bool Rows> inline void transform(T *p) {
  constexpr i32 shift = Rows ? 8 : 12, half = 1 << (shift - 1), odd = Rows ? 4 : 0;
  T v0 = (p[0] * sqrt2 + half) >> shift, v1 = (p[4] * sqrt2 + half) >> shift, v2 = p[2], v3 = p[6];
  T v4 = ((p[1] - p[7]) * sqrtHalf + half) >> shift, v7 = ((p[1] + p[7]) * sqrtHalf + half) >> shift;
  T v5 = p[3] << odd, v6 = p[5] << odd, t;
  t = (v0 - v1 + 1) >> 1, v0 = (v0 + v1 + 1) >> 1, v1 = t;
  t = (v2 * sin6 + v3 * cos6 + half) >> shift, v2 = (v2 * cos6 - v3 * sin6 + half) >> shift, v3 = t;
  t = (v4 - v6 + 1) >> 1, v4 = (v4 + v6 + 1) >> 1, v6 = t;
  t = (v7 + v5 + 1) >> 1, v5 = (v7 - v5 + 1) >> 1, v7 = t;
  t = (v0 - v3 + 1) >> 1, v0 = (v0 + v3 + 1) >> 1, v3 = t;
  t = (v1 - v2 + 1) >> 1, v1 = (v1 + v2 + 1) >> 1, v2 = t;
  t = (v4 * sin3 + v7 * cos3 + 2048) >> 12, v4 = (v4 * cos3 - v7 * sin3 + 2048) >> 12, v7 = t;
  t = (v5 * sin1 + v6 * cos1 + 2048) >> 12, v5 = (v5 * cos1 - v6 * sin1 + 2048) >> 12, v6 = t;
  p[0] = v0 + v7, p[7] = v0 - v7, p[1] = v1 + v6, p[6] = v1 - v6;
  p[2] = v2 + v5, p[5] = v2 - v5, p[3] = v3 + v4, p[4] = v3 - v4;
}

/** The 8x8 samples of a block into rows `stride` apart. */
void inverseDct(const i16 *block, const i32 *table, u8 *out, size_t stride) {
  alignas(16) Wrapping p[64];
  for (u32 i = 0; i < 64; i++) p[i] = {block[i] * table[i]};
  for (u32 y = 0; y < 8; y++) {
    Wrapping *q = p + y * 8;
    if (q[1].v | q[2].v | q[3].v | q[4].v | q[5].v | q[6].v | q[7].v) {
      transform<Wrapping, true>(q);
      continue;
    }
    Wrapping dc = (q[0] * sqrt2 + 512) >> 10;
    for (u32 x = 0; x < 8; x++) q[x] = dc;
  }
  // A column of nothing but its first number rounds differently, so that case stays, per lane.
  for (u32 x = 0; x < 8; x += 4) {
    Wrapping4 q[8];
    for (u32 y = 0; y < 8; y++) q[y].v = load<u32x4>(p + y * 8 + x);
    u32x4 flat = (u32x4)((q[1].v | q[2].v | q[3].v | q[4].v | q[5].v | q[6].v | q[7].v) == 0);
    Wrapping4 dc = (q[0] * sqrt2 + 8192) >> 14;
    transform<Wrapping4, false>(q);
    for (u32 y = 0; y < 8; y++) store(p + y * 8 + x, (dc.v & flat) | (q[y].v & ~flat));
  }
  for (u32 y = 0; y < 8; y++) {
    for (u32 x = 0; x < 8; x++) {
      i32 sample = (((p[y * 8 + x] + 8) >> 4) + 128).v;
      out[y * stride + x] = (u8)(sample < 0 ? 0 : sample > 255 ? 255 : sample);
    }
  }
}

inline i32 clampByte(i32 v) { return v < 0 ? 0 : v > 255 ? 255 : v; }
inline f64 clampByte(f64 v) { return v < 0 ? 0 : v > 255 ? 255 : v; }

struct Jpeg {
  const u8 *bytes;
  size_t length;
  u32 width = 0, height = 0, restart = 0, count = 0, scans = 0;
  u64 visits = 0;
  u32 maxH = 1, maxV = 1, mcusAcross = 0, mcusDown = 0;
  bool progressive = false, jfif = false, adobe = false, adobeTransform = false;
  Component components[4] = {};
  bool hasTable[16] = {};
  i32 tables[16][64] = {};
  Huffman dc[16] = {}, ac[16] = {};

  u32 byte(size_t at) const {
    if (at >= length) fail("it ends before its end-of-image marker");
    return bytes[at];
  }
  u32 be16(size_t at) const { return byte(at) << 8 | byte(at + 1); }
  /** The end of the segment whose length is at `at`. */
  size_t segmentEnd(size_t at) const {
    u32 size = be16(at);
    if (size < 2 || size > length - at) fail("it ends inside a marker segment");
    return at + size;
  }

  void readTables(size_t at, size_t end) {
    while (at < end) {
      u32 spec = bytes[at++], wide = spec >> 4;
      if (wide > 1) fail("it has a quantization table of an unknown precision");
      if (end - at < (wide ? 128 : 64)) fail("it ends inside a quantization table");
      hasTable[spec & 15] = true;
      for (u32 i = 0; i < 64; i++, at += 1 + wide)
        tables[spec & 15][zigzag[i]] = wide ? bytes[at] << 8 | bytes[at + 1] : bytes[at];
    }
  }

  void readHuffman(size_t at, size_t end) {
    while (at < end) {
      if (end - at < 17) fail("it ends inside a Huffman table");
      u32 spec = bytes[at], total = 0;
      for (u32 i = 0; i < 16; i++) total += bytes[at + 1 + i];
      if (total > 256 || end - at - 17 < total) fail("it ends inside a Huffman table");
      (spec >> 4 ? ac : dc)[spec & 15].build(bytes + at + 1, bytes + at + 17, total);
      at += 17 + total;
    }
  }

  void readFrame(size_t at, size_t end) {
    if (count) fail("it has several frames");
    if (end - at < 6) fail("it ends inside its frame header");
    if (bytes[at] != 8) fail("it has % bits per sample; only 8 are supported", bytes[at]);
    height = be16(at + 1);
    width = be16(at + 3);
    u32 n = bytes[at + 5];
    if (!width || !height) fail("its frame header has no size");
    if ((u64)width * height > maxPixels) fail("it has more than 100 million pixels");
    if (n != 1 && n != 3 && n != 4) fail("it has % color components; only 1, 3 and 4 are supported", n);
    if (end - at - 6 < n * 3) fail("it ends inside its frame header");
    for (u32 i = 0; i < n; i++) {
      const u8 *q = bytes + at + 6 + i * 3;
      Component &c = components[i];
      c.id = q[0], c.h = q[1] >> 4, c.v = q[1] & 15, c.table = q[2];
      if (c.h < 1 || c.h > 4 || c.v < 1 || c.v > 4) fail("it has sampling factors that are not 1 to 4");
      for (u32 k = 0; k < i; k++)
        if (components[k].id == c.id) fail("two of its color components have the id %", c.id);
      if (c.h > maxH) maxH = c.h;
      if (c.v > maxV) maxV = c.v;
    }
    count = n;
    mcusAcross = (width + 8 * maxH - 1) / (8 * maxH);
    mcusDown = (height + 8 * maxV - 1) / (8 * maxV);
    u64 blocks = 0;
    for (u32 i = 0; i < n; i++) {
      Component &c = components[i];
      c.across = ((width + 7) / 8 * c.h + maxH - 1) / maxH;
      c.down = ((height + 7) / 8 * c.v + maxV - 1) / maxV;
      c.acrossMcus = mcusAcross * c.h;
      c.downMcus = mcusDown * c.v;
      blocks += (u64)c.across * c.down;
    }
    // Every block is at least one bit.
    if (blocks > (u64)length * 8) fail("its data is shorter than its size needs");
    for (u32 i = 0; i < n; i++) {
      Component &c = components[i];
      c.coefficients.allocate((u64)c.acrossMcus * c.downMcus * 64, true);
    }
  }

  // ---- The blocks of a scan. `s` is its spectral range and its successive approximation.
  struct Scan {
    u32 first, last, high, low, run = 0;
  };

  static u32 checked(u32 bits) {
    if (bits > 15) fail("its data has a number of % bits", bits);
    return bits;
  }
  void baseline(Bits &b, Component &c, i16 *z) {
    c.predicted = (i32)((u32)c.predicted + (u32)b.number(checked(b.code(dc[c.dc]))));
    z[0] = (i16)c.predicted;
    const Huffman &table = ac[c.ac];
    for (u32 k = 1; k < 64; k++) {
      u32 rs = b.code(table), s = rs & 15, r = rs >> 4;
      if (!s) {
        if (r < 15) break;
        k += 15;
        continue;
      }
      k += r;
      i32 value = b.number(s);
      if (k < 64) z[zigzag[k]] = (i16)value;
    }
  }
  void dcFirst(Bits &b, Component &c, const Scan &s, i16 *z) {
    u32 difference = (u32)b.number(checked(b.code(dc[c.dc]))) << s.low;
    c.predicted = (i32)((u32)c.predicted + difference);
    z[0] = (i16)c.predicted;
  }
  void acFirst(Bits &b, const Component &c, Scan &s, i16 *z) {
    if (s.run) {
      s.run--;
      return;
    }
    const Huffman &table = ac[c.ac];
    for (u32 k = s.first; k <= s.last; k++) {
      u32 rs = b.code(table), n = rs & 15, r = rs >> 4;
      if (!n) {
        if (r < 15) {
          s.run = b.get(r) + (1u << r) - 1;
          break;
        }
        k += 15;
        continue;
      }
      k += r;
      i32 value = b.number(n) * (1 << s.low);
      if (k < 64) z[zigzag[k]] = (i16)value;
    }
  }
  void acRefine(Bits &b, const Component &c, Scan &s, i16 *z) {
    const Huffman &table = ac[c.ac];
    i32 one = 1 << s.low;
    auto refine = [&](i16 &v) {
      if (b.get(1)) v = (i16)(v + (v < 0 ? -one : one));
    };
    u32 k = s.first;
    if (!s.run) {
      for (; k <= s.last; k++) {
        u32 rs = b.code(table), n = rs & 15, r = rs >> 4;
        i32 value = 0;
        if (n > 1) fail("its data refines a coefficient by more than one bit");
        if (n) value = b.get(1) ? one : -one;
        else if (r < 15) {
          s.run = b.get(r) + (1u << r);
          break;
        }
        for (; k <= s.last; k++) {
          i16 &v = z[zigzag[k]];
          if (v) refine(v);
          else if (r-- == 0) {
            if (value) v = (i16)value;
            break;
          }
        }
      }
    }
    if (!s.run) return;
    for (; k <= s.last; k++)
      if (z[zigzag[k]]) refine(z[zigzag[k]]);
    s.run--;
  }
  void block(Bits &b, Component &c, Scan &s, i16 *z) {
    if (!progressive) baseline(b, c, z);
    else if (s.first) s.high ? acRefine(b, c, s, z) : acFirst(b, c, s, z);
    else if (!s.high) dcFirst(b, c, s, z);
    else if (b.get(1)) z[0] = (i16)(z[0] | 1 << s.low);
  }

  /** Decodes the scan whose header is at `at`; returns where the next marker is. */
  size_t readScan(size_t at) {
    if (!count) fail("it has a scan before its frame header");
    if (++scans > maxScans) fail("it has more than % scans", maxScans);
    u32 n = byte(at + 2);
    at += 3;
    if (n < 1 || n > count) fail("it has a scan of % color components", n);
    Component *of[4];
    for (u32 i = 0; i < n; i++, at += 2) {
      u32 id = byte(at), spec = byte(at + 1);
      of[i] = nullptr;
      for (u32 k = 0; k < count; k++)
        if (components[k].id == id) of[i] = &components[k];
      if (!of[i]) fail("it has a scan of the color component %, which its frame header lacks", id);
      of[i]->dc = spec >> 4;
      of[i]->ac = spec & 15;
    }
    Scan scan;
    scan.first = byte(at), scan.last = byte(at + 1), scan.high = byte(at + 2) >> 4, scan.low = byte(at + 2) & 15;
    at += 3;
    if (progressive && (scan.first > 63 || scan.last > 63)) fail("it has a scan of coefficients past the last");
    u32 total = n == 1 ? of[0]->across * of[0]->down : mcusAcross * mcusDown;
    u32 blocksPerMcu = 0;
    for (u32 i = 0; i < n; i++) blocksPerMcu += of[i]->h * of[i]->v;
    const u32 coefficients = !progressive ? 64 : !scan.first ? 1 : scan.last < scan.first ? 0 : scan.last - scan.first + 1;
    visits += (u64)total * (n == 1 ? 1 : blocksPerMcu) * (coefficients + visitsPerBlock);
    if (visits > maxVisits) fail("its scans visit too many coefficients");
    Bits b{bytes, at, length};
    for (u32 mcu = 0; mcu < total;) {
      for (u32 i = 0; i < n; i++) of[i]->predicted = 0;
      scan.run = 0;
      u32 end = restart && restart < total - mcu ? mcu + restart : total;
      for (; mcu < end; mcu++) {
        if (n == 1) {
          block(b, *of[0], scan, of[0]->block(mcu / of[0]->across, mcu % of[0]->across));
        } else {
          u32 row = mcu / mcusAcross, column = mcu % mcusAcross;
          for (u32 i = 0; i < n; i++) {
            Component &c = *of[i];
            for (u32 y = 0; y < c.v; y++)
              for (u32 x = 0; x < c.h; x++) block(b, c, scan, c.block(row * c.v + y, column * c.h + x));
          }
        }
        if (b.pastEnd()) fail("the data of one of its scans ends too early");
      }
      b.align();
      if (mcu == total) {
        // Whatever trails the scan, up to the next marker.
        while (!(byte(b.at) == 0xff && byte(b.at + 1) != 0)) b.at++;
      }
      u32 marker = be16(b.at);
      if (marker < 0xff00) fail("a marker is missing from its data");
      if (marker < 0xffd0 || marker > 0xffd7) break;
      b.at += 2;
    }
    return b.at;
  }

  void read() {
    if (length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8) fail("it is neither a PNG nor a JPEG");
    bool recovered = false;
    for (size_t at = 2;;) {
      u32 marker = be16(at);
      at += 2;
      if (marker == 0xffd9) return;
      if (marker == 0xff00) continue;
      if (marker == 0xffff) {
        at--;  // Bytes that fill up to the marker.
        continue;
      }
      switch (marker) {
        case 0xffda:
          at = readScan(at);
          continue;
        case 0xffc0:
        case 0xffc1:
        case 0xffc2: {
          progressive = marker == 0xffc2;
          size_t end = segmentEnd(at);
          readFrame(at + 2, end);
          at = end;
          continue;
        }
        case 0xffc4: {
          size_t end = segmentEnd(at);
          readHuffman(at + 2, end);
          at = end;
          continue;
        }
        case 0xffdb: {
          size_t end = segmentEnd(at);
          readTables(at + 2, end);
          at = end;
          continue;
        }
        case 0xffdd:
          if (segmentEnd(at) - at < 4) fail("it ends inside its restart interval");
          restart = be16(at + 2);
          at = segmentEnd(at);
          continue;
        case 0xffe0: {
          size_t end = segmentEnd(at);
          jfif |= end - at >= 16 && !memcmp(bytes + at + 2, "JFIF", 5);
          at = end;
          continue;
        }
        case 0xffee: {
          size_t end = segmentEnd(at);
          if (end - at >= 14 && !memcmp(bytes + at + 2, "Adobe", 5)) {
            adobe = true;
            adobeTransform = bytes[at + 13];
          }
          at = end;
          continue;
        }
      }
      if ((marker >= 0xffe0 && marker <= 0xffef) || marker == 0xfffe || marker == 0xffdc) {
        at = segmentEnd(at);
        continue;
      }
      // A segment one byte too long swallowed the marker's first byte.
      if (bytes[at - 3] == 0xff && bytes[at - 2] >= 0xc0 && bytes[at - 2] <= 0xfe) {
        at -= 3;
        continue;
      }
      // Some phones write the marker of their APP0 or APP1 as 00 E0 or 00 E1.
      if ((marker == 0xe0 || marker == 0xe1) && !recovered) {
        recovered = true;
        size_t end = segmentEnd(at);
        if (byte(end) == 0xff) {
          at = end;
          continue;
        }
      }
      fail("it has the unknown JPEG marker %", marker);
    }
  }

  void samples(Component &c) {
    if (c.table > 15 || !hasTable[c.table]) fail("it lacks the quantization table %", c.table);
    size_t stride = (size_t)c.across * 8;
    c.pixels.allocate((u64)stride * c.down * 8);
    for (u32 y = 0; y < c.down; y++)
      for (u32 x = 0; x < c.across; x++)
        inverseDct(c.block(y, x), tables[c.table], c.pixels.data + (size_t)y * 8 * stride + x * 8, stride);
    c.coefficients.clear();
  }

  /** Whether three components are red, green and blue rather than luma and chroma: told as libjpeg does. */
  bool isRgb() const {
    if (jfif) return false;
    if (adobe) return !adobeTransform;
    return components[0].id == 'R' && components[1].id == 'G' && components[2].id == 'B';
  }

  void toRgba(u8 *out) {
    const bool rgb = count == 3 && isRgb();
    // What chroma adds to red, green and blue, rounded down as a sum with the luma would be.
    Array<i16> green(count == 3 ? 65536 : 0);
    i16 red[256], blue[256];
    for (i32 i = 0; i < 256; i++) {
      red[i] = (i16)floor(1.402 * (i - 128));
      blue[i] = (i16)floor(1.772 * (i - 128));
      if (count != 3) continue;
      for (i32 k = 0; k < 256; k++)
        green[i << 8 | k] = (i16)(floor(1000 - 0.3441363 * (i - 128) - 0.71413636 * (k - 128)) - 1000);
    }
    f64 scaleX[4], scaleY[4];
    for (u32 i = 0; i < count; i++) {
      scaleX[i] = (f64)components[i].h / maxH;
      scaleY[i] = (f64)components[i].v / maxV;
    }
    Array<u32> columns((u64)width * count);
    for (u32 i = 0; i < count; i++)
      for (u32 x = 0; x < width; x++) columns[(size_t)i * width + x] = (u32)(x * scaleX[i]);
    for (u32 y = 0; y < height; y++) {
      const u8 *line[4];
      const u32 *column[4];
      for (u32 i = 0; i < count; i++) {
        const Component &c = components[i];
        line[i] = c.pixels.data + (size_t)(u32)(y * scaleY[i]) * c.across * 8;
        column[i] = columns.data + (size_t)i * width;
      }
      if (count == 1) {
        for (u32 x = 0; x < width; x++, out += 4) {
          out[0] = out[1] = out[2] = line[0][column[0][x]];
          out[3] = 255;
        }
      } else if (rgb) {
        for (u32 x = 0; x < width; x++, out += 4) {
          for (u32 i = 0; i < 3; i++) out[i] = line[i][column[i][x]];
          out[3] = 255;
        }
      } else if (count == 3) {
        for (u32 x = 0; x < width; x++, out += 4) {
          i32 luma = line[0][column[0][x]];
          u32 cb = line[1][column[1][x]], cr = line[2][column[2][x]];
          out[0] = (u8)clampByte(luma + red[cr]);
          out[1] = (u8)clampByte(luma + green[cb << 8 | cr]);
          out[2] = (u8)clampByte(luma + blue[cb]);
          out[3] = 255;
        }
      } else {
        for (u32 x = 0; x < width; x++, out += 4) {
          // Adobe stores inks inverted.
          u8 ink[4];
          for (u32 i = 0; i < 4; i++) ink[i] = (u8)(255 - line[i][column[i][x]]);
          if (adobeTransform) {
            f64 luma = line[0][column[0][x]];
            f64 cb = (f64)line[1][column[1][x]] - 128, cr = (f64)line[2][column[2][x]] - 128;
            ink[0] = (u8)(255 - (255 - clampByte(luma + 1.402 * cr)));
            ink[1] = (u8)(255 - (255 - clampByte(luma - 0.3441363 * cb - 0.71413636 * cr)));
            ink[2] = (u8)(255 - (255 - clampByte(luma + 1.772 * cb)));
          }
          for (u32 i = 0; i < 3; i++)
            out[i] = (u8)(255 - clampByte(ink[i] * (1 - ink[3] / 255.0) + ink[3]));
          out[3] = 255;
        }
      }
    }
  }
};
}  // namespace

void decodeJpeg(const u8 *bytes, size_t length, Image &image) {
  // Far too large for the stack.
  Array<Jpeg> memory(1);
  Jpeg &jpeg = *new (memory.data) Jpeg{bytes, length};
  jpeg.read();
  if (!jpeg.count) fail("it has no frame header");
  if (jpeg.count == 4 && !jpeg.adobe) fail("it has 4 color components without Adobe's marker, whose colors are unknown");
  for (u32 i = 0; i < jpeg.count; i++) jpeg.samples(jpeg.components[i]);
  image.width = jpeg.width;
  image.height = jpeg.height;
  image.pixels.allocate((u64)jpeg.width * jpeg.height * 4);
  jpeg.toRgba(image.pixels.data);
  jpeg.~Jpeg();
}
