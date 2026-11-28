#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace icicle::desktop {

struct RasterizedGlyphResult {
  bool ok = false;
  int32_t width = 0;
  int32_t height = 0;
  int32_t advance = 0;
  int32_t bearingX = 0;
  int32_t bearingY = 0;
  int32_t ascent = 0;
  int32_t descent = 0;
  std::vector<uint8_t> alpha;
};

struct FontSystemStatus {
  bool available = false;
  std::string freetypeVersion;
  std::string sansRegular;
  std::string sansBold;
  std::string mono;
  std::string cjkRegular;
  std::string cjkBold;
};

/** Returns loaded OS TrueType/OpenType font face metadata. */
FontSystemStatus getNativeFontStatus();

/**
 * Rasterizes `codePoint` at integer `fontSize` pixels using FreeType light auto-hinting and
 * OS system fonts (Latin Sans/Bold, Monospace, and CJK SC fallback).
 */
RasterizedGlyphResult rasterizeNativeGlyph(
    uint32_t codePoint,
    int32_t fontSize,
    const std::string& family = "sans",
    const std::string& weight = "normal");

}  // namespace icicle::desktop
