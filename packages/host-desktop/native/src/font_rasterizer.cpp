#include "font_rasterizer.h"

#include <ft2build.h>
#include FT_FREETYPE_H

#include <algorithm>
#include <cmath>
#include <cstring>
#include <filesystem>
#include <mutex>
#include <vector>

#if !defined(_WIN32)
#include <sys/stat.h>
#endif

namespace icicle::desktop {
namespace {

namespace fs = std::filesystem;

struct FontSlot {
  FT_Face face = nullptr;
  std::string path;
  std::string familyName;
  int32_t currentPixelSize = 0;
};

class NativeFontEngine {
 public:
  static NativeFontEngine& instance() {
    static NativeFontEngine engine;
    return engine;
  }

  FontSystemStatus status() {
    std::lock_guard<std::mutex> lock(mu_);
    ensureInitialized();
    FontSystemStatus out{};
    out.available = lib_ != nullptr && (sansRegular_.face != nullptr || cjkRegular_.face != nullptr);
    out.freetypeVersion = ftVersion_;
    out.sansRegular = sansRegular_.familyName.empty() ? sansRegular_.path : sansRegular_.familyName;
    out.sansBold = sansBold_.familyName.empty() ? sansBold_.path : sansBold_.familyName;
    out.mono = mono_.familyName.empty() ? mono_.path : mono_.familyName;
    out.cjkRegular = cjkRegular_.familyName.empty() ? cjkRegular_.path : cjkRegular_.familyName;
    out.cjkBold = cjkBold_.familyName.empty() ? cjkBold_.path : cjkBold_.familyName;
    return out;
  }

  RasterizedGlyphResult rasterize(
      uint32_t codePoint, int32_t fontSize, const std::string& family, const std::string& weight) {
    std::lock_guard<std::mutex> lock(mu_);
    ensureInitialized();
    RasterizedGlyphResult out{};
    if (!lib_) return out;

    const int32_t px = std::clamp(fontSize, 6, 128);
    const bool isMono = (family == "mono");
    const bool isBold = (weight == "bold" || weight == "semibold");
    const bool isCjk = isCjkCodePoint(codePoint);

    // Build ordered fallback chain prioritizing crisp native face match.
    std::vector<FontSlot*> chain;
    if (isMono) {
      pushUnique(chain, &mono_);
      pushUnique(chain, &sansRegular_);
      pushUnique(chain, &cjkRegular_);
    } else if (isCjk) {
      if (isBold) pushUnique(chain, &cjkBold_);
      pushUnique(chain, &cjkRegular_);
      if (isBold) pushUnique(chain, &sansBold_);
      pushUnique(chain, &sansRegular_);
    } else {
      if (isBold) pushUnique(chain, &sansBold_);
      pushUnique(chain, &sansRegular_);
      if (isBold) pushUnique(chain, &cjkBold_);
      pushUnique(chain, &cjkRegular_);
      pushUnique(chain, &mono_);
    }

    FontSlot* chosen = nullptr;
    FT_UInt glyphIndex = 0;
    for (FontSlot* slot : chain) {
      if (!slot || !slot->face) continue;
      FT_UInt idx = FT_Get_Char_Index(slot->face, codePoint);
      if (idx != 0) {
        chosen = slot;
        glyphIndex = idx;
        break;
      }
    }
    if (!chosen || glyphIndex == 0) {
      return out;
    }

    if (chosen->currentPixelSize != px) {
      if (FT_Set_Pixel_Sizes(chosen->face, 0, static_cast<FT_UInt>(px)) != 0) {
        return out;
      }
      chosen->currentPixelSize = px;
    }

    // FT_LOAD_TARGET_LIGHT produces crisp, natural stem weights at small 11-15px UI sizes.
    const FT_Int32 loadFlags = FT_LOAD_RENDER | FT_LOAD_TARGET_LIGHT;
    if (FT_Load_Glyph(chosen->face, glyphIndex, loadFlags) != 0) {
      return out;
    }

    FT_GlyphSlot g = chosen->face->glyph;
    const FT_Bitmap& bm = g->bitmap;

    const int32_t w = static_cast<int32_t>(bm.width);
    const int32_t h = static_cast<int32_t>(bm.rows);
    const int32_t adv = static_cast<int32_t>((g->advance.x + 32) >> 6);
    const int32_t ascent = static_cast<int32_t>((chosen->face->size->metrics.ascender + 32) >> 6);
    const int32_t descent = static_cast<int32_t>((-chosen->face->size->metrics.descender + 32) >> 6);

    out.ok = true;
    out.width = w;
    out.height = h;
    out.advance = std::max(1, adv);
    out.bearingX = g->bitmap_left;
    out.bearingY = g->bitmap_top;
    out.ascent = ascent > 0 ? ascent : static_cast<int32_t>(std::lround(px * 0.82));
    out.descent = descent >= 0 ? descent : static_cast<int32_t>(std::lround(px * 0.22));

    if (w > 0 && h > 0 && bm.buffer != nullptr) {
      out.alpha.resize(static_cast<size_t>(w) * static_cast<size_t>(h));
      const int32_t pitch = bm.pitch;
      for (int32_t row = 0; row < h; ++row) {
        const uint8_t* srcRow =
            pitch >= 0 ? (bm.buffer + static_cast<size_t>(row) * static_cast<size_t>(pitch))
                       : (bm.buffer + static_cast<size_t>(h - 1 - row) * static_cast<size_t>(-pitch));
        uint8_t* dstRow = out.alpha.data() + static_cast<size_t>(row) * static_cast<size_t>(w);
        if (bm.pixel_mode == FT_PIXEL_MODE_GRAY) {
          std::memcpy(dstRow, srcRow, static_cast<size_t>(w));
        } else if (bm.pixel_mode == FT_PIXEL_MODE_MONO) {
          for (int32_t col = 0; col < w; ++col) {
            const uint8_t byte = srcRow[col >> 3];
            dstRow[col] = (byte & (0x80u >> (col & 7))) ? 255 : 0;
          }
        }
      }
    }
    return out;
  }

 private:
  ~NativeFontEngine() {
    auto release = [](FontSlot& s) {
      if (s.face) {
        FT_Done_Face(s.face);
        s.face = nullptr;
      }
    };
    release(sansRegular_);
    release(sansBold_);
    release(mono_);
    release(cjkRegular_);
    release(cjkBold_);
    if (lib_) {
      FT_Done_FreeType(lib_);
      lib_ = nullptr;
    }
  }

  static bool isCjkCodePoint(uint32_t cp) {
    return (cp >= 0x2E80 && cp <= 0x9FFF) ||
           (cp >= 0xF900 && cp <= 0xFAFF) ||
           (cp >= 0xFE30 && cp <= 0xFE4F) ||
           (cp >= 0xFF00 && cp <= 0xFFEF) ||
           (cp >= 0x20000 && cp <= 0x2FA1F);
  }

  static void pushUnique(std::vector<FontSlot*>& vec, FontSlot* slot) {
    if (!slot || !slot->face) return;
    for (FontSlot* existing : vec) {
      if (existing == slot) return;
    }
    vec.push_back(slot);
  }

  static bool isSafeTrustedFontFile(const std::string& candidate) {
    std::error_code ec;
    fs::path canonicalPath = fs::weakly_canonical(candidate, ec);
    if (ec) return false;
    const std::string resolved = canonicalPath.generic_string();

    // Enforce loading strictly from trusted OS read-only system font roots.
#if defined(_WIN32)
    const bool inSystemRoot =
        resolved.rfind("C:/Windows/Fonts/", 0) == 0 || resolved.rfind("c:/Windows/Fonts/", 0) == 0;
#elif defined(__APPLE__)
    const bool inSystemRoot =
        resolved.rfind("/System/Library/Fonts/", 0) == 0 ||
        resolved.rfind("/Library/Fonts/", 0) == 0;
#else
    const bool inSystemRoot =
        resolved.rfind("/usr/share/fonts/", 0) == 0 ||
        resolved.rfind("/usr/local/share/fonts/", 0) == 0;
#endif
    if (!inSystemRoot) return false;

    if (!fs::is_regular_file(canonicalPath, ec) || ec) return false;
    const auto sz = fs::file_size(canonicalPath, ec);
    constexpr uintmax_t kMinFontBytes = 1024;
    constexpr uintmax_t kMaxFontBytes = 64ULL * 1024ULL * 1024ULL;
    if (ec || sz < kMinFontBytes || sz > kMaxFontBytes) return false;

#if !defined(_WIN32)
    struct stat st {};
    if (::stat(canonicalPath.c_str(), &st) != 0) return false;
    if (!S_ISREG(st.st_mode)) return false;
    // Refuse group- or world-writable font binaries to prevent local tampering into FreeType.
    if ((st.st_mode & (S_IWGRP | S_IWOTH)) != 0) return false;
#endif
    return true;
  }

  bool tryLoadFont(FontSlot& slot, const std::vector<std::string>& candidates, const char* preferSubstring = nullptr) {
    for (const std::string& candidate : candidates) {
      std::error_code ec;
      if (!fs::exists(candidate, ec) || !isSafeTrustedFontFile(candidate)) continue;

      FT_Face probe = nullptr;
      if (FT_New_Face(lib_, candidate.c_str(), 0, &probe) != 0 || !probe) continue;

      FT_Long chosenIndex = 0;
      if (preferSubstring && probe->num_faces > 1) {
        const FT_Long totalFaces = probe->num_faces;
        for (FT_Long idx = 0; idx < totalFaces; ++idx) {
          FT_Face sub = nullptr;
          if (FT_New_Face(lib_, candidate.c_str(), idx, &sub) == 0 && sub) {
            const bool match =
                (sub->family_name != nullptr && std::strstr(sub->family_name, preferSubstring) != nullptr);
            FT_Done_Face(sub);
            if (match) {
              chosenIndex = idx;
              break;
            }
          }
        }
      }

      if (chosenIndex != 0) {
        FT_Done_Face(probe);
        probe = nullptr;
        if (FT_New_Face(lib_, candidate.c_str(), chosenIndex, &probe) != 0 || !probe) continue;
      }

      FT_Select_Charmap(probe, FT_ENCODING_UNICODE);
      slot.face = probe;
      slot.path = candidate;
      slot.familyName = probe->family_name ? std::string(probe->family_name) : candidate;
      slot.currentPixelSize = 0;
      return true;
    }
    return false;
  }

  void ensureInitialized() {
    if (initialized_) return;
    initialized_ = true;

    if (FT_Init_FreeType(&lib_) != 0 || !lib_) {
      lib_ = nullptr;
      return;
    }

    FT_Int major = 0, minor = 0, patch = 0;
    FT_Library_Version(lib_, &major, &minor, &patch);
    ftVersion_ = std::to_string(major) + "." + std::to_string(minor) + "." + std::to_string(patch);

#if defined(_WIN32)
    tryLoadFont(sansRegular_, {
      "C:/Windows/Fonts/segoeui.ttf",
      "C:/Windows/Fonts/arial.ttf",
    });
    tryLoadFont(sansBold_, {
      "C:/Windows/Fonts/segoeuib.ttf",
      "C:/Windows/Fonts/seguisb.ttf",
      "C:/Windows/Fonts/arialbd.ttf",
    });
    tryLoadFont(mono_, {
      "C:/Windows/Fonts/consola.ttf",
      "C:/Windows/Fonts/CascadiaMono.ttf",
      "C:/Windows/Fonts/lucon.ttf",
    });
    tryLoadFont(cjkRegular_, {
      "C:/Windows/Fonts/msyh.ttc",
      "C:/Windows/Fonts/simhei.ttf",
    });
    tryLoadFont(cjkBold_, {
      "C:/Windows/Fonts/msyhbd.ttc",
      "C:/Windows/Fonts/msyh.ttc",
    });
#elif defined(__APPLE__)
    tryLoadFont(sansRegular_, {
      "/System/Library/Fonts/SFNS.ttf",
      "/System/Library/Fonts/Helvetica.ttc",
    });
    tryLoadFont(sansBold_, {
      "/System/Library/Fonts/SFNS.ttf",
      "/System/Library/Fonts/HelveticaNeue.ttc",
    });
    tryLoadFont(mono_, {
      "/System/Library/Fonts/SFNSMono.ttf",
      "/System/Library/Fonts/Menlo.ttc",
    });
    tryLoadFont(cjkRegular_, {
      "/System/Library/Fonts/PingFang.ttc",
      "/System/Library/Fonts/STHeiti Light.ttc",
    }, "SC");
    tryLoadFont(cjkBold_, {
      "/System/Library/Fonts/PingFang.ttc",
    }, "SC");
#else
    // Prioritize permissive open-source fonts (SIL OFL 1.1 / Bitstream Vera) with zero legal risk.
    tryLoadFont(sansRegular_, {
      "/usr/share/fonts/truetype/inter/Inter-Regular.ttf",
      "/usr/share/fonts/opentype/inter/Inter-Regular.otf",
      "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf",
      "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
      "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
    });
    tryLoadFont(sansBold_, {
      "/usr/share/fonts/truetype/inter/Inter-SemiBold.ttf",
      "/usr/share/fonts/truetype/noto/NotoSans-Bold.ttf",
      "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
      "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
    });
    tryLoadFont(mono_, {
      "/usr/share/fonts/truetype/jetbrains-mono/JetBrainsMono-Regular.ttf",
      "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
      "/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf",
    });
    tryLoadFont(cjkRegular_, {
      "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
      "/usr/share/fonts/opentype/noto/NotoSansCJK-Medium.ttc",
      "/usr/share/fonts/truetype/noto/NotoSansCJK-Regular.ttc",
      "/usr/share/fonts/truetype/droid/DroidSansFallbackFull.ttf",
    }, "SC");
    tryLoadFont(cjkBold_, {
      "/usr/share/fonts/opentype/noto/NotoSansCJK-Bold.ttc",
      "/usr/share/fonts/opentype/noto/NotoSansCJK-Medium.ttc",
      "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
      "/usr/share/fonts/truetype/droid/DroidSansFallbackFull.ttf",
    }, "SC");
#endif
  }

  std::mutex mu_;
  bool initialized_ = false;
  FT_Library lib_ = nullptr;
  std::string ftVersion_;
  FontSlot sansRegular_{};
  FontSlot sansBold_{};
  FontSlot mono_{};
  FontSlot cjkRegular_{};
  FontSlot cjkBold_{};
};

}  // namespace

FontSystemStatus getNativeFontStatus() {
  return NativeFontEngine::instance().status();
}

RasterizedGlyphResult rasterizeNativeGlyph(
    uint32_t codePoint,
    int32_t fontSize,
    const std::string& family,
    const std::string& weight) {
  return NativeFontEngine::instance().rasterize(codePoint, fontSize, family, weight);
}

}  // namespace icicle::desktop
