// Runs the Importers' C++ natively, for the sanitizers: `sanitize <directory of images> <mutations>`.
// A failure comes back here, so what it leaves allocated leaks: run it with detect_leaks=0.
#include "import.h"

#include <dirent.h>
#include <math.h>
#include <setjmp.h>
#include <stdio.h>
#include <string>
#include <time.h>
#include <unistd.h>
#include <vector>

extern "C" {
u8 *image_decode(const u8 *bytes, size_t length);
u32 image_width();
u32 image_height();
u8 *mip_chain(const u8 *pixels, u32 width, u32 height, u32 size, u32 byNearest, u32 srgb);
void *sdf_bake(const f32 *positions, u32 positionCount, const u32 *indices, u32 indexCount, const f32 *uvs,
               u32 uvCount, u32 resolution);
void release(void *memory);
}

static jmp_buf failure;
void fail(const char *, u32) { longjmp(failure, 1); }

static u32 state;
static u32 next() {
  state ^= state << 13;
  state ^= state >> 17;
  return state ^= state << 5;
}
static f32 unit() { return (f32)next() / 4294967296.0f; }

static u64 ran, failed;
static f64 slowest;
static f64 seconds() {
  timespec t;
  clock_gettime(CLOCK_PROCESS_CPUTIME_ID, &t);
  return (f64)t.tv_sec + (f64)t.tv_nsec * 1e-9;
}
static void report(const char *what) {
  printf("%llu %s, %llu failed, the slowest took %.3f s\n", (unsigned long long)ran, what, (unsigned long long)failed, slowest);
  fflush(stdout);
  ran = failed = 0;
  slowest = 0;
}

static void decode(const std::vector<u8> &file) {
  ran++;
  // A copy of its own, so reading past its end is seen.
  u8 *bytes = (u8 *)malloc(file.size() ? file.size() : 1);
  memcpy(bytes, file.data(), file.size());
  alarm(30);
  const f64 from = seconds();
  if (setjmp(failure)) failed++;
  else {
    u8 *pixels = image_decode(bytes, file.size());
    if (next() % 64 == 0) release(mip_chain(pixels, image_width(), image_height(), 256, next() % 4 == 0, next() & 1));
    release(pixels);
  }
  free(bytes);
  if (seconds() - from > slowest) slowest = seconds() - from;
}

static void mutate(std::vector<u8> file) {
  static const u8 edges[] = {0, 1, 127, 128, 254, 255};
  if (next() % 8 == 0) file.resize(next() % (file.size() + 1));
  u32 changes = next() % 2 ? 1 : next() % 12;
  u32 reach = next() % 3 ? (u32)file.size() : 700;
  for (u32 i = 0; i < changes && !file.empty(); i++) {
    size_t at = next() % (reach < file.size() ? reach : file.size());
    switch (next() % 4) {
      case 0: file[at] = edges[next() % 6]; break;
      case 1: file[at] ^= (u8)(1u << next() % 8); break;
      case 2: file[at] = (u8)next(); break;
      default: file.erase(file.begin() + (long)at); break;
    }
  }
  decode(file);
}

static void bake(u32 seed) {
  state = seed * 2654435761u | 1;
  u32 vertices = 3 + next() % 300, count = 3 + next() % 900, kind = next() % 12;
  std::vector<f32> positions(vertices * 3), uvs(vertices * 2);
  for (f32 &p : positions) {
    p = unit() * 4 - 2;
    if (kind == 1) p = roundf(p);
    if (kind == 2) p = ldexpf(1, -(int)(next() % 140));
    if (kind == 3) p *= 1e37f;
    if (kind == 4 && next() % 200 == 0) p = next() % 2 ? NAN : INFINITY;
    if (kind == 5) p = 1;
    if (kind == 6) p *= ldexpf(1, (int)(next() % 250) - 125);
    if (kind == 8) p = roundf(p / 2) + unit() * 1e-6f;
    if (kind == 9 && next() % 100 == 0) p *= 1e6f;
    if (kind == 10) p = positions[(size_t)(&p - positions.data()) / 3 % 3] + p * 1e-4f;
  }
  for (f32 &u : uvs) u = next() % 50 ? unit() * 5 - 2 : next() % 2 ? NAN : 3e38f;
  std::vector<u32> indices(count);
  for (u32 &i : indices) i = next() % vertices;
  if (kind == 11)
    for (u32 i = 6; i < count; i++) indices[i] = indices[i % 6];
  if (kind == 7) indices[next() % count] = vertices + next() % 3 * 0x40000000u;
  ran++;
  alarm(60);
  const f64 from = seconds();
  if (setjmp(failure)) {
    failed++;
    return;
  }
  void *result = sdf_bake(positions.data(), vertices, indices.data(), count, next() % 4 ? uvs.data() : nullptr,
                          next() % 4 ? vertices : vertices / 2, next() % 16 ? 4 + next() % 6 : 16);
  if (seconds() - from > slowest) slowest = seconds() - from;
  if (!result) return;
  // The voxels are the last of the result.
  struct {
    f64 numbers[7];
    u32 size[3], flags;
    u32 *voxels;
  } r;
  memcpy(&r, result, sizeof r);
  release(r.voxels);
}

int main(int argc, char **argv) {
  if (argc < 3) return 2;
  u32 mutations = (u32)atoi(argv[2]), files = 0;
  DIR *directory = opendir(argv[1]);
  if (!directory) return 2;
  while (dirent *entry = readdir(directory)) {
    FILE *f = fopen((std::string(argv[1]) + "/" + entry->d_name).c_str(), "rb");
    if (!f || entry->d_type == DT_DIR) continue;
    std::vector<u8> file;
    u8 buffer[65536];
    for (size_t n; (n = fread(buffer, 1, sizeof buffer, f)) > 0;) file.insert(file.end(), buffer, buffer + n);
    fclose(f);
    state = 88172645 + ++files;
    u64 before = failed;
    decode(file);
    if (failed != before) printf("%s does not decode\n", entry->d_name);
    for (u32 i = 0; i < mutations; i++) mutate(file);
  }
  report("images");
  for (u32 seed = 1; seed <= mutations; seed++) bake(seed);
  report("Meshes");
}
