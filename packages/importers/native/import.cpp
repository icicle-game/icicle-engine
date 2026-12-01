// The functions JavaScript calls. A call that fails traps, having left its message.
#include "import.h"

static const char *failed = nullptr;
static u32 failedValue = 0;

#ifdef __wasm__
void fail(const char *message, u32 value) {
  failed = message;
  failedValue = value;
  __builtin_trap();
}
#endif

EXPORT(failed_message) const char *failed_message() { return failed; }
EXPORT(failed_value) u32 failed_value() { return failedValue; }

#ifdef ICICLE_COUNTED
f64 workDone = 0;
EXPORT(work) f64 work() {
  const f64 done = workDone;
  workDone = 0;
  return done;
}
#endif

EXPORT(alloc) u8 *alloc(size_t size) { return Array<u8>(size).release(); }
EXPORT(release) void release(void *memory) { free(memory); }

static u32 imageWidth, imageHeight;
EXPORT(image_width) u32 image_width() { return imageWidth; }
EXPORT(image_height) u32 image_height() { return imageHeight; }

/** The RGBA8 pixels of a PNG or JPEG, for the caller to release. */
EXPORT(image_decode) u8 *image_decode(const u8 *bytes, size_t length) {
  Image image;
  if (isPng(bytes, length)) decodePng(bytes, length, image);
  else decodeJpeg(bytes, length, image);
  imageWidth = image.width;
  imageHeight = image.height;
  return image.pixels.release();
}
