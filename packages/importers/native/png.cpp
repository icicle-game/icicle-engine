// PNG to RGBA8. Checksums and everything but the pixels, the palette and transparency are ignored.
#include "import.h"

#include "libdeflate.h"

static const u8 signature[8] = {0x89, 'P', 'N', 'G', '\r', '\n', 0x1a, '\n'};

bool isPng(const u8 *bytes, size_t length) {
  return length >= sizeof signature && !memcmp(bytes, signature, sizeof signature);
}

static u32 be32(const u8 *p) { return (u32)p[0] << 24 | (u32)p[1] << 16 | (u32)p[2] << 8 | p[3]; }

/** Undoes a row's filter in place; `above` is the row above, undone, or zeros. */
template <u32 Stride> static void unfilter(u8 *row, const u8 *above, size_t bytes, u8 filter) {
  switch (filter) {
    case 0:
      return;
    case 1:
      for (size_t i = Stride; i < bytes; i++) row[i] += row[i - Stride];
      return;
    case 2:
      for (size_t i = 0; i < bytes; i++) row[i] += above[i];
      return;
    case 3:
      for (size_t i = 0; i < Stride && i < bytes; i++) row[i] += above[i] >> 1;
      for (size_t i = Stride; i < bytes; i++) row[i] += (row[i - Stride] + above[i]) >> 1;
      return;
    case 4: {
      i32 left[Stride] = {}, corner[Stride] = {};
      for (size_t i = 0; i + Stride <= bytes; i += Stride) {
        for (u32 k = 0; k < Stride; k++) {
          i32 up = above[i + k];
          i32 toLeft = abs(up - corner[k]), toUp = abs(left[k] - corner[k]);
          i32 toCorner = abs(left[k] + up - 2 * corner[k]);
          i32 best = toUp < toLeft ? up : left[k];
          if (toCorner < (toUp < toLeft ? toUp : toLeft)) best = corner[k];
          left[k] = row[i + k] = (u8)(row[i + k] + best);
          corner[k] = up;
        }
      }
      return;
    }
    default:
      fail("a row of its pixels has the unknown filter %", filter);
  }
}

namespace {
struct Png {
  u32 width, height, depth, type, channels;
  u32 colors = 0;
  /** RGBA8 of each palette color. */
  u8 palette[256 * 4];
  /** The samples of the transparent color of gray or RGB. */
  bool keyed = false;
  u32 key[3];

  size_t rowBytes(u32 pixels) const { return (size_t)(((u64)pixels * depth * channels + 7) / 8); }

  void unfilterRow(u8 *row, const u8 *above, size_t bytes, u8 filter) const {
    switch (depth * channels) {
      case 64:
        return unfilter<8>(row, above, bytes, filter);
      case 48:
        return unfilter<6>(row, above, bytes, filter);
      case 32:
        return unfilter<4>(row, above, bytes, filter);
      case 24:
        return unfilter<3>(row, above, bytes, filter);
      case 16:
        return unfilter<2>(row, above, bytes, filter);
      default:
        return unfilter<1>(row, above, bytes, filter);
    }
  }

  /** The sample at `x` of a row of one channel of 1, 2, 4 or 8 bits. */
  u32 sample(const u8 *row, u32 x) const {
    u64 bit = (u64)x * depth;
    return (row[bit / 8] >> (8 - depth - bit % 8)) & ((1u << depth) - 1);
  }

  /** Makes the pixels of the key transparent. */
  void clearKey(const u8 *row, u32 count, u8 *out) const {
    for (u32 x = 0; x < count; x++, out += 4) {
      bool same = true;
      for (u32 c = 0; c < channels; c++) {
        const size_t at = (size_t)x * channels + c;
        const u32 value = depth == 16 ? row[at * 2] << 8 | row[at * 2 + 1] : depth == 8 ? row[at] : sample(row, x);
        same &= value == key[c];
      }
      if (same) out[3] = 0;
    }
  }

  /** The RGBA8 of an undone row of `count` pixels. */
  void expand(const u8 *row, u32 count, u8 *out) const {
    expandOpaque(row, count, out);
    if (keyed) clearKey(row, count, out);
  }
  void expandOpaque(const u8 *row, u32 count, u8 *out) const {
    if (type == 3) {
      u32 largest = 0;
      for (u32 x = 0; x < count; x++) {
        u32 index = depth == 8 ? row[x] : sample(row, x);
        if (index > largest) largest = index;
        memcpy(out + (size_t)x * 4, palette + index * 4, 4);
      }
      if (largest >= colors) fail("a pixel has the palette color %, which its palette lacks", largest);
      return;
    }
    if (type == 0 && depth < 8) {
      u32 scale = 255 / ((1u << depth) - 1);
      for (u32 x = 0; x < count; x++, out += 4) {
        out[0] = out[1] = out[2] = (u8)(sample(row, x) * scale);
        out[3] = 255;
      }
      return;
    }
    if (type == 6 && depth == 8) {
      memcpy(out, row, (size_t)count * 4);
      return;
    }
    u32 x = 0;
    if (type == 2 && depth == 8) {
      // Reads 16 bytes to use 12.
      for (; x + 6 <= count; x += 4, row += 12, out += 16) {
        u8x16 v = load<u8x16>(row), opaque = ~(u8x16){};
        store(out, __builtin_shufflevector(v, opaque, 0, 1, 2, 16, 3, 4, 5, 16, 6, 7, 8, 16, 9, 10, 11, 16));
      }
    }
    // The high byte of 16-bit samples.
    u32 step = depth / 8;
    for (; x < count; x++, row += channels * step, out += 4) {
      bool gray = channels < 3;
      out[0] = row[0];
      out[1] = row[gray ? 0 : step];
      out[2] = row[gray ? 0 : 2 * step];
      out[3] = channels % 2 ? 255 : row[(channels - 1) * step];
    }
  }
};

struct Pass {
  u32 x, y, stepX, stepY;
  u32 width(const Png &png) const { return png.width > x ? (png.width - x + stepX - 1) / stepX : 0; }
  u32 height(const Png &png) const { return png.height > y ? (png.height - y + stepY - 1) / stepY : 0; }
};
constexpr Pass whole[1] = {{0, 0, 1, 1}};
constexpr Pass adam7[7] = {{0, 0, 8, 8}, {4, 0, 8, 8}, {0, 4, 4, 8}, {2, 0, 4, 4},
                           {0, 2, 2, 4}, {1, 0, 2, 2}, {0, 1, 1, 2}};

void *allocateForInflate(size_t size) { return malloc(size); }
}  // namespace

/** The rows of the zlib stream, all `size` bytes of them; anything after them is ignored. */
static void inflate(const u8 *zlib, size_t length, u8 *out, size_t size, size_t room) {
  if (length < 2 || (zlib[0] & 15) != 8 || zlib[0] >> 4 > 7 || (zlib[0] << 8 | zlib[1]) % 31 || zlib[1] & 32)
    fail("its compressed pixels do not start as a zlib stream");
  libdeflate_options options = {};
  options.sizeof_options = sizeof options;
  options.malloc_func = allocateForInflate;
  options.free_func = free;
  libdeflate_decompressor *decompressor = libdeflate_alloc_decompressor_ex(&options);
  if (!decompressor) fail("it needs more memory than there is");
  size_t written = 0;
  libdeflate_result result =
      libdeflate_deflate_decompress(decompressor, zlib + 2, length - 2, out, room, &written);
  libdeflate_free_decompressor(decompressor);
  if (result == LIBDEFLATE_BAD_DATA) fail("its compressed pixels are damaged or cut off");
  // Out of room means there is more than `size`: see where `room` is chosen.
  if (result == LIBDEFLATE_SUCCESS && written < size)
    fail("its compressed pixels are fewer than its size");
}

void decodePng(const u8 *bytes, size_t length, Image &image) {
  // The first chunk is IHDR, of 13 bytes.
  if (length < 33 || be32(bytes + 8) != 13 || memcmp(bytes + 12, "IHDR", 4))
    fail("it does not start with a PNG header");
  Png png;
  png.width = be32(bytes + 16);
  png.height = be32(bytes + 20);
  png.depth = bytes[24];
  png.type = bytes[25];
  static const u8 channelsOf[7] = {1, 0, 3, 1, 2, 0, 4};
  png.channels = png.type < 7 ? channelsOf[png.type] : 0;
  if (!png.channels) fail("it has the unknown PNG color type %", png.type);
  bool packed = png.depth == 1 || png.depth == 2 || png.depth == 4;
  if (!(png.depth == 8 || (png.depth == 16 && png.type != 3) || (packed && (png.type == 0 || png.type == 3))))
    fail("it has % bits per sample, which its PNG color type cannot have", png.depth);
  if (bytes[26]) fail("it has the unknown PNG compression method %", bytes[26]);
  if (bytes[27]) fail("it has the unknown PNG filter method %", bytes[27]);
  if (bytes[28] > 1) fail("it has the unknown PNG interlace method %", bytes[28]);
  if (!png.width || !png.height || png.width > 0x7fffffff || png.height > 0x7fffffff)
    fail("its PNG header has no valid size");

  size_t compressed = 0, end = 0;
  u32 alphas = 0;
  memset(png.palette, 255, sizeof png.palette);
  for (size_t at = 33; !end;) {
    if (length - at < 12) fail("it ends before its IEND chunk");
    u32 size = be32(bytes + at);
    const u8 *type = bytes + at + 4, *data = bytes + at + 8;
    if (size > length - at - 12) fail("it ends inside a chunk");
    if (!memcmp(type, "IDAT", 4)) compressed += size;
    else if (!memcmp(type, "IEND", 4)) end = at;
    else if (!memcmp(type, "PLTE", 4) && png.type == 3) {
      if (size % 3) fail("its palette is % bytes long, not a multiple of 3", size);
      png.colors = size / 3 < 256 ? size / 3 : 256;
      for (u32 i = 0; i < png.colors; i++) {
        memcpy(png.palette + i * 4, data + i * 3, 3);
        png.palette[i * 4 + 3] = 255;
      }
    } else if (!memcmp(type, "tRNS", 4) && png.type == 3 && !compressed && !alphas) {
      alphas = size;
      if (alphas > png.colors) fail("its palette has alpha for % colors, more than it has", alphas);
      for (u32 i = 0; i < alphas; i++) png.palette[i * 4 + 3] = data[i];
    } else if (!memcmp(type, "tRNS", 4) && (png.type == 0 || png.type == 2) && size == png.channels * 2 &&
               !compressed && !png.keyed) {
      png.keyed = true;
      // Only as many bits as the samples have.
      for (u32 c = 0; c < png.channels; c++) png.key[c] = (data[c * 2] << 8 | data[c * 2 + 1]) & ((1u << png.depth) - 1);
    }
    at += (size_t)12 + size;
  }

  const Pass *passes = bytes[28] ? adam7 : whole;
  u32 passCount = bytes[28] ? 7 : 1;
  u64 size = 0;
  for (u32 i = 0; i < passCount; i++) {
    u32 w = passes[i].width(png), h = passes[i].height(png);
    if ((u64)w * png.depth * png.channels > 0x7ffffff8) fail("it has more pixels than can be decoded");
    if (w) size += ((u64)png.rowBytes(w) + 1) * h;
  }
  // Deflate makes at most 258 bytes of 2 bits.
  if (size > (u64)compressed * 1032) fail("its compressed pixels are fewer than its size");
  // Whatever does not fit into `room` is a write of at most 65535 bytes, so `size` bytes precede it.
  u64 room = size + 65536;
  Array<u8> rows(room);
  {
    Array<u8> zlib(compressed);
    size_t n = 0;
    for (size_t at = 33; at < end; at += (size_t)12 + be32(bytes + at)) {
      if (memcmp(bytes + at + 4, "IDAT", 4)) continue;
      memcpy(zlib.data + n, bytes + at + 8, be32(bytes + at));
      n += be32(bytes + at);
    }
    inflate(zlib.data, n, rows.data, (size_t)size, (size_t)room);
  }

  image.width = png.width;
  image.height = png.height;
  image.pixels.allocate((u64)png.width * png.height * 4);
  Array<u8> zeros(png.rowBytes(png.width), true);
  Array<u8> line(passCount > 1 ? (u64)png.width * 4 : 0);
  u8 *row = rows.data;
  for (u32 i = 0; i < passCount; i++) {
    Pass pass = passes[i];
    u32 w = pass.width(png), h = pass.height(png);
    if (!w || !h) continue;
    size_t rowBytes = png.rowBytes(w);
    const u8 *above = zeros.data;
    for (u32 y = 0; y < h; y++, row += rowBytes) {
      u8 filter = *row++;
      png.unfilterRow(row, above, rowBytes, filter);
      above = row;
      u8 *out = image.pixels.data + (size_t)(pass.y + y * pass.stepY) * png.width * 4;
      if (passCount == 1) {
        png.expand(row, w, out);
        continue;
      }
      png.expand(row, w, line.data);
      for (u32 x = 0; x < w; x++) memcpy(out + (size_t)(pass.x + x * pass.stepX) * 4, line.data + (size_t)x * 4, 4);
    }
  }
}
