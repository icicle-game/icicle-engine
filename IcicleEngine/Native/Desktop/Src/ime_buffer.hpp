#pragma once

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace icicle::desktop {

enum class ImeEventPhase : uint8_t {
  Start = 0,
  Update = 1,
  Commit = 2,
  Cancel = 3,
};

enum class ImeCaretDirection : int {
  ForwardChar = 0,
  BackwardChar = 1,
  ForwardWord = 2,
  BackwardWord = 3,
  CaretUp = 4,
  CaretDown = 5,
  NextLine = 6,
  PreviousLine = 7,
  LineStart = 8,
  LineEnd = 9,
  AbsolutePosition = 10,
  DontChange = 11,
};

struct ImeEvent {
  ImeEventPhase phase = ImeEventPhase::Cancel;
  std::string text;
  bool hasCursor = false;
  int cursor = 0;  // UTF-16 code-unit offset
};

inline const char* imePhaseName(ImeEventPhase phase) noexcept {
  switch (phase) {
    case ImeEventPhase::Start: return "start";
    case ImeEventPhase::Update: return "update";
    case ImeEventPhase::Commit: return "commit";
    case ImeEventPhase::Cancel: return "cancel";
  }
  return "cancel";
}

inline void appendUtf8Codepoint(std::string& out, uint32_t cp) {
  if (cp > 0x10FFFFu || (cp >= 0xD800u && cp <= 0xDFFFu)) {
    cp = 0xFFFDu;
  }
  if (cp <= 0x7Fu) {
    out.push_back(static_cast<char>(cp));
  } else if (cp <= 0x7FFu) {
    out.push_back(static_cast<char>(0xC0u | (cp >> 6)));
    out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
  } else if (cp <= 0xFFFFu) {
    out.push_back(static_cast<char>(0xE0u | (cp >> 12)));
    out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
    out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
  } else {
    out.push_back(static_cast<char>(0xF0u | (cp >> 18)));
    out.push_back(static_cast<char>(0x80u | ((cp >> 12) & 0x3Fu)));
    out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
    out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
  }
}

inline std::vector<char32_t> decodeUtf8Codepoints(std::string_view utf8) {
  std::vector<char32_t> out;
  out.reserve(utf8.size());
  size_t i = 0;
  const size_t n = utf8.size();
  while (i < n) {
    const uint8_t b0 = static_cast<uint8_t>(utf8[i]);
    if (b0 < 0x80u) {
      out.push_back(static_cast<char32_t>(b0));
      ++i;
      continue;
    }
    if ((b0 & 0xE0u) == 0xC0u && i + 1 < n) {
      const uint8_t b1 = static_cast<uint8_t>(utf8[i + 1]);
      if ((b1 & 0xC0u) == 0x80u) {
        const uint32_t cp = ((b0 & 0x1Fu) << 6) | (b1 & 0x3Fu);
        if (cp >= 0x80u) {
          out.push_back(static_cast<char32_t>(cp));
          i += 2;
          continue;
        }
      }
    } else if ((b0 & 0xF0u) == 0xE0u && i + 2 < n) {
      const uint8_t b1 = static_cast<uint8_t>(utf8[i + 1]);
      const uint8_t b2 = static_cast<uint8_t>(utf8[i + 2]);
      if ((b1 & 0xC0u) == 0x80u && (b2 & 0xC0u) == 0x80u) {
        const uint32_t cp = ((b0 & 0x0Fu) << 12) | ((b1 & 0x3Fu) << 6) | (b2 & 0x3Fu);
        if (cp >= 0x800u && !(cp >= 0xD800u && cp <= 0xDFFFu)) {
          out.push_back(static_cast<char32_t>(cp));
          i += 3;
          continue;
        }
      }
    } else if ((b0 & 0xF8u) == 0xF0u && i + 3 < n) {
      const uint8_t b1 = static_cast<uint8_t>(utf8[i + 1]);
      const uint8_t b2 = static_cast<uint8_t>(utf8[i + 2]);
      const uint8_t b3 = static_cast<uint8_t>(utf8[i + 3]);
      if ((b1 & 0xC0u) == 0x80u && (b2 & 0xC0u) == 0x80u && (b3 & 0xC0u) == 0x80u) {
        const uint32_t cp =
            ((b0 & 0x07u) << 18) | ((b1 & 0x3Fu) << 12) | ((b2 & 0x3Fu) << 6) | (b3 & 0x3Fu);
        if (cp >= 0x10000u && cp <= 0x10FFFFu) {
          out.push_back(static_cast<char32_t>(cp));
          i += 4;
          continue;
        }
      }
    }
    out.push_back(0xFFFDu);
    ++i;
  }
  return out;
}

inline std::string encodeUtf32ToUtf8(const std::vector<char32_t>& cps) {
  std::string out;
  out.reserve(cps.size() * 2);
  for (char32_t cp : cps) {
    appendUtf8Codepoint(out, static_cast<uint32_t>(cp));
  }
  return out;
}

inline int utf16OffsetForCodepointIndex(const std::vector<char32_t>& cps, size_t cpIndex) noexcept {
  const size_t limit = std::min(cpIndex, cps.size());
  int units = 0;
  for (size_t i = 0; i < limit; ++i) {
    units += (static_cast<uint32_t>(cps[i]) > 0xFFFFu) ? 2 : 1;
  }
  return units;
}

inline std::string utf16UnitsToUtf8(const uint16_t* units, size_t len) {
  if (!units || len == 0) return {};
  std::string out;
  out.reserve(len * 2);
  for (size_t i = 0; i < len; ++i) {
    const uint32_t u = units[i];
    if (u >= 0xD800u && u <= 0xDBFFu) {
      if (i + 1 < len) {
        const uint32_t lo = units[i + 1];
        if (lo >= 0xDC00u && lo <= 0xDFFFu) {
          const uint32_t cp = 0x10000u + (((u - 0xD800u) << 10) | (lo - 0xDC00u));
          appendUtf8Codepoint(out, cp);
          ++i;
          continue;
        }
      }
      appendUtf8Codepoint(out, 0xFFFDu);
    } else if (u >= 0xDC00u && u <= 0xDFFFu) {
      appendUtf8Codepoint(out, 0xFFFDu);
    } else {
      appendUtf8Codepoint(out, u);
    }
  }
  return out;
}

inline bool isCommitTextPrintable(std::string_view utf8) {
  if (utf8.empty()) return false;
  const auto cps = decodeUtf8Codepoints(utf8);
  if (cps.empty()) return false;
  for (char32_t cp : cps) {
    const uint32_t u = static_cast<uint32_t>(cp);
    // Match GLFW _glfwInputChar control-character filter (C0, DEL, C1).
    if (u < 0x20u || (u >= 0x7Fu && u < 0xA0u)) {
      return false;
    }
  }
  return true;
}

inline bool shouldAcceptX11Commit(
    unsigned int keycode, int plain, bool isComposing, std::string_view utf8) {
  if (keycode == 0) return true;
  return isComposing && plain != 0 && isCommitTextPrintable(utf8);
}

class ImeCompositionState {
 public:
  bool isComposing() const noexcept { return composing_; }

  ImeEvent start() {
    codepoints_.clear();
    caretCodepoint_ = 0;
    composing_ = true;
    return ImeEvent{ImeEventPhase::Start, {}, false, 0};
  }

  ImeEvent applyPreeditDraw(int chgFirst, int chgLength, std::string_view utf8Insert, int caretCp) {
    auto inserted = decodeUtf8Codepoints(utf8Insert);
    return applyPreeditDrawCodepoints(chgFirst, chgLength, inserted.data(), inserted.size(), caretCp);
  }

  ImeEvent applyPreeditDrawCodepoints(
      int chgFirst, int chgLength, const char32_t* inserted, size_t insertLen, int caretCp) {
    composing_ = true;
    const size_t first = static_cast<size_t>(std::clamp(chgFirst, 0, static_cast<int>(codepoints_.size())));
    const size_t maxDel = codepoints_.size() - first;
    const size_t delLen = static_cast<size_t>(std::clamp(chgLength, 0, static_cast<int>(maxDel)));
    if (delLen > 0) {
      codepoints_.erase(
          codepoints_.begin() + static_cast<std::ptrdiff_t>(first),
          codepoints_.begin() + static_cast<std::ptrdiff_t>(first + delLen));
    }
    if (inserted && insertLen > 0) {
      codepoints_.insert(
          codepoints_.begin() + static_cast<std::ptrdiff_t>(first),
          inserted,
          inserted + insertLen);
    }
    caretCodepoint_ = static_cast<size_t>(std::clamp(caretCp, 0, static_cast<int>(codepoints_.size())));
    return currentUpdate();
  }

  ImeEvent applyPreeditCaretOnly(int caretCp) {
    composing_ = true;
    caretCodepoint_ = static_cast<size_t>(std::clamp(caretCp, 0, static_cast<int>(codepoints_.size())));
    return currentUpdate();
  }

  std::optional<ImeEvent> applyPreeditCaret(int& positionInOut, ImeCaretDirection dir) {
    const size_t len = codepoints_.size();
    switch (dir) {
      case ImeCaretDirection::ForwardChar:
      case ImeCaretDirection::ForwardWord:
        if (caretCodepoint_ < len) ++caretCodepoint_;
        break;
      case ImeCaretDirection::BackwardChar:
      case ImeCaretDirection::BackwardWord:
        if (caretCodepoint_ > 0) --caretCodepoint_;
        break;
      case ImeCaretDirection::LineStart:
      case ImeCaretDirection::CaretUp:
      case ImeCaretDirection::PreviousLine:
        caretCodepoint_ = 0;
        break;
      case ImeCaretDirection::LineEnd:
      case ImeCaretDirection::CaretDown:
      case ImeCaretDirection::NextLine:
        caretCodepoint_ = len;
        break;
      case ImeCaretDirection::AbsolutePosition:
        caretCodepoint_ = static_cast<size_t>(std::clamp(positionInOut, 0, static_cast<int>(len)));
        break;
      case ImeCaretDirection::DontChange:
        break;
    }
    positionInOut = static_cast<int>(caretCodepoint_);
    if (!composing_) return std::nullopt;
    return currentUpdate();
  }

  ImeEvent updateFromUtf16(const uint16_t* units, size_t len, int cursorUtf16) {
    composing_ = true;
    codepoints_.clear();
    caretCodepoint_ = 0;
    const int clamped = std::clamp(cursorUtf16, 0, static_cast<int>(len));
    return ImeEvent{ImeEventPhase::Update, utf16UnitsToUtf8(units, len), true, clamped};
  }

  ImeEvent commitUtf8(std::string_view utf8) {
    codepoints_.clear();
    caretCodepoint_ = 0;
    composing_ = false;
    if (utf8.empty()) {
      return ImeEvent{ImeEventPhase::Cancel, {}, false, 0};
    }
    return ImeEvent{ImeEventPhase::Commit, std::string(utf8), false, 0};
  }

  ImeEvent commitUtf16(const uint16_t* units, size_t len) {
    return commitUtf8(utf16UnitsToUtf8(units, len));
  }

  std::optional<ImeEvent> cancelIfComposing() {
    if (!composing_) return std::nullopt;
    codepoints_.clear();
    caretCodepoint_ = 0;
    composing_ = false;
    return ImeEvent{ImeEventPhase::Cancel, {}, false, 0};
  }

 private:
  ImeEvent currentUpdate() const {
    return ImeEvent{
        ImeEventPhase::Update,
        encodeUtf32ToUtf8(codepoints_),
        true,
        utf16OffsetForCodepointIndex(codepoints_, caretCodepoint_),
    };
  }

  bool composing_ = false;
  std::vector<char32_t> codepoints_;
  size_t caretCodepoint_ = 0;
};

}  // namespace icicle::desktop
