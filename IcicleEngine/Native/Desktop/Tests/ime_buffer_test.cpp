#include "ime_buffer.hpp"

#include <cassert>
#include <cstdint>
#include <iostream>
#include <string>
#include <vector>

namespace {

using namespace icicle::desktop;

void testAsciiIncrementalEditsAndCaret() {
  ImeCompositionState st;
  assert(!st.isComposing());
  assert(!st.cancelIfComposing().has_value());

  auto startEv = st.start();
  assert(st.isComposing());
  assert(startEv.phase == ImeEventPhase::Start);
  assert(startEv.text.empty());
  assert(!startEv.hasCursor);

  // Insert "ni" at 0, caret = 2
  auto ev1 = st.applyPreeditDraw(0, 0, "ni", 2);
  assert(ev1.phase == ImeEventPhase::Update);
  assert(ev1.text == "ni");
  assert(ev1.hasCursor);
  assert(ev1.cursor == 2);

  // Insert "hao" at 2 -> "nihao", caret = 5
  auto ev2 = st.applyPreeditDraw(2, 0, "hao", 5);
  assert(ev2.text == "nihao");
  assert(ev2.cursor == 5);

  // Replace "ha" (index 2, len 2) with "HA!" -> "niHA!o", caret = 3
  auto ev3 = st.applyPreeditDraw(2, 2, "HA!", 3);
  assert(ev3.text == "niHA!o");
  assert(ev3.cursor == 3);

  // Delete 3 chars at index 2 -> "nio", caret = 2
  auto ev4 = st.applyPreeditDraw(2, 3, "", 2);
  assert(ev4.text == "nio");
  assert(ev4.cursor == 2);

  // Caret move backward/forward/start/end/absolute
  int pos = 0;
  auto c1 = st.applyPreeditCaret(pos, ImeCaretDirection::BackwardChar);
  assert(c1.has_value());
  assert(pos == 1);
  assert(c1->cursor == 1);

  auto c2 = st.applyPreeditCaret(pos, ImeCaretDirection::LineEnd);
  assert(c2.has_value());
  assert(pos == 3);
  assert(c2->cursor == 3);

  auto c3 = st.applyPreeditCaret(pos, ImeCaretDirection::LineStart);
  assert(c3.has_value());
  assert(pos == 0);
  assert(c3->cursor == 0);

  pos = 99;
  auto c4 = st.applyPreeditCaret(pos, ImeCaretDirection::AbsolutePosition);
  assert(c4.has_value());
  assert(pos == 3);
  assert(c4->cursor == 3);

  // Out-of-range caret clamped to [0, utf16Len]
  auto ev5 = st.applyPreeditDraw(0, 0, "", -5);
  assert(ev5.cursor == 0);
  auto ev6 = st.applyPreeditDraw(0, 0, "", 999);
  assert(ev6.cursor == 3);
}

void testCjkAndEmojiSurrogateUtf16Offsets() {
  ImeCompositionState st;
  st.start();

  // "a" (1 UTF-16) + "中" (U+4E2D, 3 UTF-8 bytes, 1 UTF-16) + "😀" (U+1F600, 4 UTF-8 bytes, 2 UTF-16) + "b" (1 UTF-16)
  // Total codepoints: 4; Total UTF-16 code units: 1 + 1 + 2 + 1 = 5.
  const std::string sample = "a\xE4\xB8\xAD\xF0\x9F\x98\x80" "b";

  auto ev0 = st.applyPreeditDraw(0, 0, sample, 0);
  assert(ev0.text == sample);
  assert(ev0.cursor == 0);

  // After "a" (cp 1 -> UTF-16 1)
  auto ev1 = st.applyPreeditDraw(0, 0, "", 1);
  assert(ev1.cursor == 1);

  // After "a中" (cp 2 -> UTF-16 2)
  auto ev2 = st.applyPreeditDraw(0, 0, "", 2);
  assert(ev2.cursor == 2);

  // After "a中😀" (cp 3 -> UTF-16 4, because emoji is a surrogate pair!)
  auto ev3 = st.applyPreeditDraw(0, 0, "", 3);
  assert(ev3.cursor == 4);

  // After "a中😀b" (cp 4 -> UTF-16 5)
  auto ev4 = st.applyPreeditDraw(0, 0, "", 4);
  assert(ev4.cursor == 5);

  // Partial replace of the emoji (cp index 2, len 1) with "文" (U+6587)
  auto ev5 = st.applyPreeditDraw(2, 1, "\xE6\x96\x87", 3);
  assert(ev5.text == "a\xE4\xB8\xAD\xE6\x96\x87" "b");
  assert(ev5.cursor == 3);
}

void testFeedbackOnlyAndWideCharDraw() {
  ImeCompositionState st;
  st.start();
  st.applyPreeditDraw(0, 0, "\xE4\xBD\xA0\xE5\xA5\xBD", 2);  // "你好"

  // Feedback-only update must keep text intact while updating caret
  auto fb = st.applyPreeditCaretOnly(1);
  assert(fb.phase == ImeEventPhase::Update);
  assert(fb.text == "\xE4\xBD\xA0\xE5\xA5\xBD");
  assert(fb.cursor == 1);

  // UTF-32 direct draw (matching XIM encoding_is_wchar on Linux)
  const std::vector<char32_t> wide = {U'\x1F680', U'!'};  // 🚀!
  auto wEv = st.applyPreeditDrawCodepoints(1, 1, wide.data(), wide.size(), 2);
  assert(wEv.text == "\xE4\xBD\xA0\xF0\x9F\x9A\x80!");
  // cp 0: '你' (1 UTF-16), cp 1: '🚀' (2 UTF-16) -> caret at cp 2 => UTF-16 offset 3
  assert(wEv.cursor == 3);
}

void testCommitAndCancelTransitions() {
  ImeCompositionState st;

  // Non-empty commit while composing transitions to idle and emits Commit
  st.start();
  st.applyPreeditDraw(0, 0, "ni", 2);
  auto commitEv = st.commitUtf8("\xE4\xBD\xA0");
  assert(!st.isComposing());
  assert(commitEv.phase == ImeEventPhase::Commit);
  assert(commitEv.text == "\xE4\xBD\xA0");
  assert(!commitEv.hasCursor);

  // Cancel when idle emits nothing
  assert(!st.cancelIfComposing().has_value());

  // Empty commit emits Cancel (phase=3), NEVER Commit (phase=2)
  st.start();
  st.applyPreeditDraw(0, 0, "ni", 2);
  auto emptyCommit = st.commitUtf8("");
  assert(!st.isComposing());
  assert(emptyCommit.phase == ImeEventPhase::Cancel);
  assert(emptyCommit.text.empty());

  // Empty UTF-16 commit also emits Cancel
  st.start();
  auto emptyCommit16 = st.commitUtf16(nullptr, 0);
  assert(!st.isComposing());
  assert(emptyCommit16.phase == ImeEventPhase::Cancel);

  // Cancel while composing emits Cancel once, then nothing
  st.start();
  st.applyPreeditDraw(0, 0, "abc", 3);
  auto cancelEv = st.cancelIfComposing();
  assert(cancelEv.has_value());
  assert(cancelEv->phase == ImeEventPhase::Cancel);
  assert(cancelEv->text.empty());
  assert(!st.isComposing());
  assert(!st.cancelIfComposing().has_value());
}

void testUtf16ConversionAndUpdate() {
  // "Hi中😀" in UTF-16: 'H', 'i', 0x4E2D, 0xD83D, 0xDE00
  const uint16_t units[] = {0x0048, 0x0069, 0x4E2D, 0xD83D, 0xDE00};
  const std::string utf8 = utf16UnitsToUtf8(units, 5);
  assert(utf8 == "Hi\xE4\xB8\xAD\xF0\x9F\x98\x80");

  // Lone high surrogate and lone low surrogate map safely to U+FFFD (EF BF BD)
  const uint16_t broken[] = {0xD83D, 0x0041, 0xDE00};
  const std::string repaired = utf16UnitsToUtf8(broken, 3);
  assert(repaired == "\xEF\xBF\xBD" "A" "\xEF\xBF\xBD");

  // updateFromUtf16 clamps cursor to [0, utf16Len]
  ImeCompositionState st;
  auto u1 = st.updateFromUtf16(units, 5, 5);
  assert(st.isComposing());
  assert(u1.phase == ImeEventPhase::Update);
  assert(u1.text == utf8);
  assert(u1.hasCursor);
  assert(u1.cursor == 5);

  auto u2 = st.updateFromUtf16(units, 5, 99);
  assert(u2.cursor == 5);

  auto u3 = st.updateFromUtf16(units, 5, -3);
  assert(u3.cursor == 0);

  auto c = st.commitUtf16(units, 5);
  assert(!st.isComposing());
  assert(c.phase == ImeEventPhase::Commit);
  assert(c.text == utf8);
}

void testX11CommitFilter() {
  // Control characters (C0, DEL, C1) and empty text must not be accepted as printable commits.
  const char* rejected[] = {
      "",
      "\x03",      // Ctrl+C / ETX
      "\x08",      // Backspace
      "\t",        // Tab
      "\n",        // LF
      "\r",        // Enter / CR
      "\x1b",      // Escape
      "\x7f",      // DEL
      "\xC2\x80",  // U+0080 (first C1 control)
      "\xC2\x85",  // U+0085 (NEL, C1 control)
      "\xC2\x9F",  // U+009F (last C1 control)
      "a\x03",     // printable mixed with control byte
  };
  for (const char* s : rejected) {
    assert(!isCommitTextPrintable(s));
    assert(!shouldAcceptX11Commit(/*keycode=*/38, /*plain=*/1, /*isComposing=*/true, s));
  }

  // Printable ASCII, NBSP (U+00A0), CJK, and emoji must be accepted when composing and plain != 0.
  const char* accepted[] = {
      " ",
      "a",
      "~",
      "\xC2\xA0",          // U+00A0 NBSP (first codepoint past C1)
      "\xE4\xB8\xAD",      // "中"
      "\xF0\x9F\x98\x80",  // "😀"
  };
  for (const char* s : accepted) {
    assert(isCommitTextPrintable(s));
    assert(shouldAcceptX11Commit(/*keycode=*/38, /*plain=*/1, /*isComposing=*/true, s));
    // Non-plain (Ctrl/Alt held) or not composing must be rejected for hardware keycodes.
    assert(!shouldAcceptX11Commit(/*keycode=*/38, /*plain=*/0, /*isComposing=*/true, s));
    assert(!shouldAcceptX11Commit(/*keycode=*/38, /*plain=*/1, /*isComposing=*/false, s));
  }

  // Synthetic XIM commits (keycode == 0) are always accepted by IME commit handler.
  assert(shouldAcceptX11Commit(/*keycode=*/0, /*plain=*/0, /*isComposing=*/false, "\xE4\xB8\xAD"));
  assert(shouldAcceptX11Commit(/*keycode=*/0, /*plain=*/1, /*isComposing=*/true, ""));
}

}  // namespace

int main() {
  testAsciiIncrementalEditsAndCaret();
  testCjkAndEmojiSurrogateUtf16Offsets();
  testFeedbackOnlyAndWideCharDraw();
  testCommitAndCancelTransitions();
  testUtf16ConversionAndUpdate();
  testX11CommitFilter();
  std::cout << "ime_buffer_test: all assertions passed\n";
  return 0;
}
