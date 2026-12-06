#include "window_glfw.h"

#define GLFW_INCLUDE_NONE
#include <GLFW/glfw3.h>

#if defined(_WIN32)
#ifndef NOMINMAX
#define NOMINMAX
#endif
#define GLFW_EXPOSE_NATIVE_WIN32
#include <GLFW/glfw3native.h>
#elif defined(__APPLE__)
#define GLFW_EXPOSE_NATIVE_COCOA
#include <GLFW/glfw3native.h>
#elif defined(__linux__)
#define GLFW_EXPOSE_NATIVE_X11
#include <GLFW/glfw3native.h>
#include <clocale>
#endif

#include <algorithm>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstddef>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <optional>
#include <sstream>
#include <unordered_map>

namespace icicle::desktop {
namespace {

struct GlfwWindowRecord {
  std::string id;
  uint32_t numericId = 0;
  GLFWwindow* handle = nullptr;
  double lastCursorX = 0.0;
  double lastCursorY = 0.0;
  int buttonMask = 0;
  // Framebuffer pixels per window unit, refreshed on size/scale changes: querying it costs X11 round-trips.
  double cursorScaleX = 1.0;
  double cursorScaleY = 1.0;
  bool pointerLocked = false;
  double lockPrevX = 0.0;  // GLFW virtual cursor position (screen coordinates) while locked
  double lockPrevY = 0.0;
  // Where the window was before it went full screen, in screen coordinates.
  int windowedX = 0;
  int windowedY = 0;
  int windowedWidth = 0;
  int windowedHeight = 0;
  ImeStateInput imeState{};
#if defined(__linux__)
  XIM xim = nullptr;
  XIC xic = nullptr;
#endif
};

bool g_glfwInitialized = false;
int g_activePlatform = GLFW_ANY_PLATFORM;
// Lets any thread end waitDesktopEvents: glfwPostEmptyEvent while GLFW has an event queue, else the condition variable.
std::mutex g_wakeMutex;
std::condition_variable g_wakeCv;
bool g_wakePosted = false;
bool g_glfwPostable = false;  // guarded by g_wakeMutex
std::string g_lastGlfwError;
uint32_t g_nextWindowId = 1;
std::unordered_map<std::string, GlfwWindowRecord> g_windowsById;
std::unordered_map<int, GLFWcursor*> g_cursors;
PollEventsResult g_pendingPoll{};

void glfwErrorCallback(int code, const char* description) {
  g_lastGlfwError = "GLFW error " + std::to_string(code) + ": " +
                    (description ? std::string(description) : std::string("unknown"));
}

std::string glfwPlatformName(int platform) {
  switch (platform) {
    case GLFW_PLATFORM_WIN32: return "win32";
    case GLFW_PLATFORM_COCOA: return "cocoa";
    case GLFW_PLATFORM_WAYLAND: return "wayland";
    case GLFW_PLATFORM_X11: return "x11";
    case GLFW_PLATFORM_NULL: return "null";
    default: return "unknown";
  }
}

std::string ptrHex(const void* p) {
  if (!p) return "";
  std::ostringstream os;
  os << "0x" << std::hex << reinterpret_cast<uintptr_t>(p);
  return os.str();
}

#if defined(__linux__)
std::string uint64Hex(uint64_t v) {
  if (v == 0) return "";
  std::ostringstream os;
  os << "0x" << std::hex << v;
  return os.str();
}
#endif

std::string encodeUtf8(uint32_t cp) {
  std::string out;
  if (cp <= 0x7Fu) {
    out.push_back(static_cast<char>(cp));
  } else if (cp <= 0x7FFu) {
    out.push_back(static_cast<char>(0xC0u | (cp >> 6)));
    out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
  } else if (cp <= 0xFFFFu) {
    out.push_back(static_cast<char>(0xE0u | (cp >> 12)));
    out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
    out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
  } else if (cp <= 0x10FFFFu) {
    out.push_back(static_cast<char>(0xF0u | (cp >> 18)));
    out.push_back(static_cast<char>(0x80u | ((cp >> 12) & 0x3Fu)));
    out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
    out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
  }
  return out;
}

int translateModifiers(int mods) {
  int out = 0;
  if (mods & GLFW_MOD_SHIFT) out |= 1;
  if (mods & GLFW_MOD_CONTROL) out |= 2;
  if (mods & GLFW_MOD_ALT) out |= 4;
  if (mods & GLFW_MOD_SUPER) out |= 8;
  return out;
}

// GLFW passes no modifier state to the scroll and cursor callbacks, so read it from the keys.
int currentModifiers(GLFWwindow* win) {
  auto down = [win](int a, int b) {
    return glfwGetKey(win, a) == GLFW_PRESS || glfwGetKey(win, b) == GLFW_PRESS;
  };
  int out = 0;
  if (down(GLFW_KEY_LEFT_SHIFT, GLFW_KEY_RIGHT_SHIFT)) out |= 1;
  if (down(GLFW_KEY_LEFT_CONTROL, GLFW_KEY_RIGHT_CONTROL)) out |= 2;
  if (down(GLFW_KEY_LEFT_ALT, GLFW_KEY_RIGHT_ALT)) out |= 4;
  if (down(GLFW_KEY_LEFT_SUPER, GLFW_KEY_RIGHT_SUPER)) out |= 8;
  return out;
}

int translateMouseButton(int button) {
  switch (button) {
    case GLFW_MOUSE_BUTTON_LEFT: return 0;
    case GLFW_MOUSE_BUTTON_MIDDLE: return 1;
    case GLFW_MOUSE_BUTTON_RIGHT: return 2;
    case GLFW_MOUSE_BUTTON_4: return 3;
    case GLFW_MOUSE_BUTTON_5: return 4;
    default: return button;
  }
}

int mouseButtonBit(int button) {
  switch (button) {
    case GLFW_MOUSE_BUTTON_LEFT: return 1;
    case GLFW_MOUSE_BUTTON_RIGHT: return 2;
    case GLFW_MOUSE_BUTTON_MIDDLE: return 4;
    case GLFW_MOUSE_BUTTON_4: return 8;
    case GLFW_MOUSE_BUTTON_5: return 16;
    default: return 0;
  }
}

void translateKey(int key, int scancode, std::string& codeOut, std::string& keyOut) {
  if (key >= GLFW_KEY_A && key <= GLFW_KEY_Z) {
    char ch = static_cast<char>('A' + (key - GLFW_KEY_A));
    codeOut = std::string("Key") + ch;
    keyOut = std::string(1, static_cast<char>('a' + (key - GLFW_KEY_A)));
    return;
  }
  if (key >= GLFW_KEY_0 && key <= GLFW_KEY_9) {
    char ch = static_cast<char>('0' + (key - GLFW_KEY_0));
    codeOut = std::string("Digit") + ch;
    keyOut = std::string(1, ch);
    return;
  }
  if (key >= GLFW_KEY_F1 && key <= GLFW_KEY_F12) {
    std::string f = "F" + std::to_string(key - GLFW_KEY_F1 + 1);
    codeOut = f;
    keyOut = f;
    return;
  }
  switch (key) {
    case GLFW_KEY_SPACE: codeOut = "Space"; keyOut = " "; return;
    case GLFW_KEY_ENTER: codeOut = "Enter"; keyOut = "Enter"; return;
    case GLFW_KEY_ESCAPE: codeOut = "Escape"; keyOut = "Escape"; return;
    case GLFW_KEY_TAB: codeOut = "Tab"; keyOut = "Tab"; return;
    case GLFW_KEY_BACKSPACE: codeOut = "Backspace"; keyOut = "Backspace"; return;
    case GLFW_KEY_DELETE: codeOut = "Delete"; keyOut = "Delete"; return;
    case GLFW_KEY_INSERT: codeOut = "Insert"; keyOut = "Insert"; return;
    case GLFW_KEY_RIGHT: codeOut = "ArrowRight"; keyOut = "ArrowRight"; return;
    case GLFW_KEY_LEFT: codeOut = "ArrowLeft"; keyOut = "ArrowLeft"; return;
    case GLFW_KEY_DOWN: codeOut = "ArrowDown"; keyOut = "ArrowDown"; return;
    case GLFW_KEY_UP: codeOut = "ArrowUp"; keyOut = "ArrowUp"; return;
    case GLFW_KEY_PAGE_UP: codeOut = "PageUp"; keyOut = "PageUp"; return;
    case GLFW_KEY_PAGE_DOWN: codeOut = "PageDown"; keyOut = "PageDown"; return;
    case GLFW_KEY_HOME: codeOut = "Home"; keyOut = "Home"; return;
    case GLFW_KEY_END: codeOut = "End"; keyOut = "End"; return;
    case GLFW_KEY_LEFT_SHIFT: codeOut = "ShiftLeft"; keyOut = "Shift"; return;
    case GLFW_KEY_RIGHT_SHIFT: codeOut = "ShiftRight"; keyOut = "Shift"; return;
    case GLFW_KEY_LEFT_CONTROL: codeOut = "ControlLeft"; keyOut = "Control"; return;
    case GLFW_KEY_RIGHT_CONTROL: codeOut = "ControlRight"; keyOut = "Control"; return;
    case GLFW_KEY_LEFT_ALT: codeOut = "AltLeft"; keyOut = "Alt"; return;
    case GLFW_KEY_RIGHT_ALT: codeOut = "AltRight"; keyOut = "Alt"; return;
    case GLFW_KEY_LEFT_SUPER: codeOut = "MetaLeft"; keyOut = "Meta"; return;
    case GLFW_KEY_RIGHT_SUPER: codeOut = "MetaRight"; keyOut = "Meta"; return;
    case GLFW_KEY_MINUS: codeOut = "Minus"; keyOut = "-"; return;
    case GLFW_KEY_EQUAL: codeOut = "Equal"; keyOut = "="; return;
    case GLFW_KEY_LEFT_BRACKET: codeOut = "BracketLeft"; keyOut = "["; return;
    case GLFW_KEY_RIGHT_BRACKET: codeOut = "BracketRight"; keyOut = "]"; return;
    case GLFW_KEY_COMMA: codeOut = "Comma"; keyOut = ","; return;
    case GLFW_KEY_PERIOD: codeOut = "Period"; keyOut = "."; return;
    case GLFW_KEY_SLASH: codeOut = "Slash"; keyOut = "/"; return;
    case GLFW_KEY_SEMICOLON: codeOut = "Semicolon"; keyOut = ";"; return;
    case GLFW_KEY_APOSTROPHE: codeOut = "Quote"; keyOut = "'"; return;
    default: break;
  }
  const char* name = glfwGetKeyName(key, scancode);
  codeOut = "Scancode" + std::to_string(scancode);
  keyOut = name ? std::string(name) : codeOut;
}

WindowMetrics queryMetricsFor(GLFWwindow* win) {
  WindowMetrics m{};
  if (!win) return m;
  glfwGetWindowSize(win, &m.width, &m.height);
  glfwGetFramebufferSize(win, &m.pixelWidth, &m.pixelHeight);
  float sx = 1.0f;
  glfwGetWindowContentScale(win, &sx, nullptr);
  if (glfwGetWindowAttrib(win, GLFW_ICONIFIED) == GLFW_TRUE) {
    m.pixelWidth = 0;
    m.pixelHeight = 0;
  } else {
    if (m.pixelWidth <= 0) m.pixelWidth = m.width;
    if (m.pixelHeight <= 0) m.pixelHeight = m.height;
  }
  const float fbScale =
      (m.width > 0 && m.pixelWidth > 0)
          ? (static_cast<float>(m.pixelWidth) / static_cast<float>(m.width))
          : 0.0f;
  m.scaleFactor = std::max(fbScale, sx > 0.0f ? sx : 1.0f);
  return m;
}

NativeWindowHandle extractNativeHandle(GLFWwindow* win) {
  NativeWindowHandle out{};
  out.kind = glfwPlatformName(g_activePlatform);
  if (!win || g_activePlatform == GLFW_PLATFORM_NULL) return out;
#if defined(_WIN32)
  out.kind = "win32";
  out.windowHandle = ptrHex(glfwGetWin32Window(win));
#elif defined(__APPLE__)
  out.kind = "cocoa";
  out.windowHandle = ptrHex(glfwGetCocoaWindow(win));
#elif defined(__linux__)
  if (g_activePlatform == GLFW_PLATFORM_X11) {
    out.kind = "x11";
    out.displayHandle = ptrHex(glfwGetX11Display());
    out.windowHandle = uint64Hex(static_cast<uint64_t>(glfwGetX11Window(win)));
  }
#endif
  return out;
}

GlfwWindowRecord* recordFrom(GLFWwindow* win) {
  return static_cast<GlfwWindowRecord*>(glfwGetWindowUserPointer(win));
}

/** Keeps the last non-zero ratio, so an iconified window (0 pixels) does not zero pointer coordinates. */
void cacheCursorScale(GlfwWindowRecord* rec, const WindowMetrics& m) {
  if (m.width > 0 && m.pixelWidth > 0) rec->cursorScaleX = static_cast<double>(m.pixelWidth) / m.width;
  if (m.height > 0 && m.pixelHeight > 0) rec->cursorScaleY = static_cast<double>(m.pixelHeight) / m.height;
}

void cbClose(GLFWwindow* win) {
  if (auto* rec = recordFrom(win)) {
    g_pendingPoll.closeRequested.push_back(rec->id);
  }
}

void cbFramebufferSize(GLFWwindow* win, int /*fbW*/, int /*fbH*/) {
  if (auto* rec = recordFrom(win)) {
    WindowMetrics m = queryMetricsFor(win);
    cacheCursorScale(rec, m);
    g_pendingPoll.resized.push_back(
        WindowResizeEvent{rec->id, m.width, m.height, m.pixelWidth, m.pixelHeight, m.scaleFactor});
  }
}

/** Expose/damage: an on-demand presenter repaints only when asked, so report it as a resize to the current size. */
void cbRefresh(GLFWwindow* win) {
  if (glfwGetWindowAttrib(win, GLFW_ICONIFIED) == GLFW_TRUE) return;
  cbFramebufferSize(win, 0, 0);
}

void cbIconify(GLFWwindow* win, int iconified) {
  if (auto* rec = recordFrom(win)) {
    WindowMetrics m = queryMetricsFor(win);
    cacheCursorScale(rec, m);
    if (iconified == GLFW_TRUE) {
      m.pixelWidth = 0;
      m.pixelHeight = 0;
    }
    g_pendingPoll.resized.push_back(
        WindowResizeEvent{rec->id, m.width, m.height, m.pixelWidth, m.pixelHeight, m.scaleFactor});
  }
}

void cbContentScale(GLFWwindow* win, float /*xscale*/, float /*yscale*/) {
  if (auto* rec = recordFrom(win)) {
    WindowMetrics m = queryMetricsFor(win);
    cacheCursorScale(rec, m);
    g_pendingPoll.resized.push_back(
        WindowResizeEvent{rec->id, m.width, m.height, m.pixelWidth, m.pixelHeight, m.scaleFactor});
  }
}

void cbFocus(GLFWwindow* win, int focused) {
  if (auto* rec = recordFrom(win)) {
    HostInputEventData e{};
    e.kind = "focus";
    e.window = rec->id;
    e.focused = focused != 0;
    g_pendingPoll.events.push_back(std::move(e));
  }
}

void cbCursorPos(GLFWwindow* win, double xpos, double ypos) {
  if (auto* rec = recordFrom(win)) {
    const double sx = rec->cursorScaleX;
    const double sy = rec->cursorScaleY;
    HostInputEventData e{};
    if (rec->pointerLocked) {
      // Locked: report the raw motion and keep the position at the lock point.
      e.hasDelta = true;
      e.dx = (xpos - rec->lockPrevX) * sx;
      e.dy = (ypos - rec->lockPrevY) * sy;
      rec->lockPrevX = xpos;
      rec->lockPrevY = ypos;
    } else {
      rec->lastCursorX = xpos * sx;
      rec->lastCursorY = ypos * sy;
    }

    e.kind = "pointer";
    e.window = rec->id;
    e.phase = "move";
    e.pointerId = 1;
    e.x = rec->lastCursorX;
    e.y = rec->lastCursorY;
    e.button = -1;
    e.buttons = rec->buttonMask;
    e.modifiers = currentModifiers(win);
    g_pendingPoll.events.push_back(std::move(e));
  }
}

enum class WindowDragMode { Move, NW, N, NE, E, SE, S, SW, W };

#if defined(_WIN32)
/** A non-modal move or edge resize under way: the window and cursor where it began, in physical pixels. */
struct WindowDrag {
  std::string windowId;
  WindowDragMode mode;
  RECT start{};
  POINT cursor{};
};
std::optional<WindowDrag> g_windowDrag;

bool isPrimaryMouseDown() {
  const int vk = GetSystemMetrics(SM_SWAPBUTTON) ? VK_RBUTTON : VK_LBUTTON;
  return (GetAsyncKeyState(vk) & 0x8000) != 0;
}
#endif

void cbMouseButton(GLFWwindow* win, int button, int action, int mods) {
  if (auto* rec = recordFrom(win)) {
    const int bit = mouseButtonBit(button);
    if (action == GLFW_PRESS) {
      rec->buttonMask |= bit;
    } else {
      rec->buttonMask &= ~bit;
    }
#if defined(_WIN32)
    // The press that began the drag was cancelled, so its release says nothing either.
    if (action == GLFW_RELEASE && button == GLFW_MOUSE_BUTTON_LEFT && g_windowDrag && g_windowDrag->windowId == rec->id) return;
#endif
    HostInputEventData e{};
    e.kind = "pointer";
    e.window = rec->id;
    e.phase = (action == GLFW_PRESS) ? "down" : "up";
    e.pointerId = 1;
    e.x = rec->lastCursorX;
    e.y = rec->lastCursorY;
    e.button = translateMouseButton(button);
    e.buttons = rec->buttonMask;
    e.modifiers = translateModifiers(mods);
    g_pendingPoll.events.push_back(std::move(e));
  }
}

void cbScroll(GLFWwindow* win, double xoffset, double yoffset) {
  if (auto* rec = recordFrom(win)) {
    HostInputEventData e{};
    e.kind = "wheel";
    e.window = rec->id;
    e.x = rec->lastCursorX;
    e.y = rec->lastCursorY;
    e.dx = xoffset;
    e.dy = yoffset;
    e.modifiers = currentModifiers(win);
    g_pendingPoll.events.push_back(std::move(e));
  }
}

void cbKey(GLFWwindow* win, int key, int scancode, int action, int mods) {
  if (auto* rec = recordFrom(win)) {
    HostInputEventData e{};
    e.kind = "key";
    e.window = rec->id;
    e.phase = (action == GLFW_RELEASE) ? "up" : "down";
    translateKey(key, scancode, e.code, e.key);
    e.repeat = (action == GLFW_REPEAT);
    e.modifiers = translateModifiers(mods);
    g_pendingPoll.events.push_back(std::move(e));
  }
}

void cbChar(GLFWwindow* win, unsigned int codepoint) {
  if (auto* rec = recordFrom(win)) {
    HostInputEventData e{};
    e.kind = "text";
    e.window = rec->id;
    e.text = encodeUtf8(codepoint);
    g_pendingPoll.events.push_back(std::move(e));
  }
}

void cbDrop(GLFWwindow* win, int pathCount, const char** paths) {
  if (auto* rec = recordFrom(win)) {
    DroppedFilesEvent ev{};
    ev.window = rec->id;
    for (int i = 0; i < pathCount; ++i) {
      if (paths[i]) ev.paths.emplace_back(paths[i]);
    }
    if (!ev.paths.empty()) {
      g_pendingPoll.droppedFiles.push_back(std::move(ev));
    }
  }
}

int mapGlfwCursorShape(const std::string& cursorName) {
  if (cursorName == "text") return GLFW_IBEAM_CURSOR;
  if (cursorName == "crosshair") return GLFW_CROSSHAIR_CURSOR;
  if (cursorName == "pointer") return GLFW_POINTING_HAND_CURSOR;
  if (cursorName == "ew-resize" || cursorName == "col-resize") return GLFW_RESIZE_EW_CURSOR;
  if (cursorName == "ns-resize" || cursorName == "row-resize") return GLFW_RESIZE_NS_CURSOR;
  if (cursorName == "nwse-resize") return GLFW_RESIZE_NWSE_CURSOR;
  if (cursorName == "nesw-resize") return GLFW_RESIZE_NESW_CURSOR;
  if (cursorName == "move" || cursorName == "grab" || cursorName == "grabbing") {
    return GLFW_RESIZE_ALL_CURSOR;
  }
  if (cursorName == "not-allowed") return GLFW_NOT_ALLOWED_CURSOR;
  return GLFW_ARROW_CURSOR;
}

int chooseDesiredPlatform(bool preferHeadless) {
  if (const char* envPlat = std::getenv("ICICLE_GLFW_PLATFORM"); envPlat && envPlat[0] != '\0') {
    if (std::strcmp(envPlat, "null") == 0) return GLFW_PLATFORM_NULL;
    if (std::strcmp(envPlat, "x11") == 0) return GLFW_PLATFORM_X11;
    if (std::strcmp(envPlat, "win32") == 0) return GLFW_PLATFORM_WIN32;
    if (std::strcmp(envPlat, "cocoa") == 0) return GLFW_PLATFORM_COCOA;
  }
  if (preferHeadless) return GLFW_PLATFORM_NULL;
#if defined(__linux__)
  const char* display = std::getenv("DISPLAY");
  if (!display || display[0] == '\0') return GLFW_PLATFORM_NULL;
  return GLFW_PLATFORM_X11;
#else
  return GLFW_ANY_PLATFORM;
#endif
}

}  // namespace

bool ensureGlfwReady(
    bool preferHeadless, std::string& versionOut, std::string& platformOut, std::string& errorOut) {
  const int desired = chooseDesiredPlatform(preferHeadless);
  if (g_glfwInitialized && g_windowsById.empty() && desired != GLFW_ANY_PLATFORM &&
      g_activePlatform != desired) {
    for (auto& kv : g_cursors) {
      if (kv.second) glfwDestroyCursor(kv.second);
    }
    g_cursors.clear();
    {
      std::lock_guard<std::mutex> lock(g_wakeMutex);
      g_glfwPostable = false;
      glfwTerminate();
    }
    g_glfwInitialized = false;
  }

  if (!g_glfwInitialized) {
#if defined(__linux__)
    // XIM input methods need a UTF-8 character type; under a "C" environment GLFW keeps "C" and
    // the IME's committed text never arrives, so fall back to C.UTF-8.
    const char* ctype = std::setlocale(LC_CTYPE, nullptr);
    if (!ctype || std::strcmp(ctype, "C") == 0 || std::strcmp(ctype, "POSIX") == 0) {
      const char* env = std::setlocale(LC_CTYPE, "");
      if (!env || std::strcmp(env, "C") == 0 || std::strcmp(env, "POSIX") == 0) {
        std::setlocale(LC_CTYPE, "C.UTF-8");
      }
    }
#endif
    g_lastGlfwError.clear();
    glfwSetErrorCallback(glfwErrorCallback);
    glfwInitHint(GLFW_PLATFORM, desired);
    if (!glfwInit()) {
      // Fallback to GLFW_PLATFORM_NULL when native display server is unavailable.
      if (desired != GLFW_PLATFORM_NULL) {
        glfwInitHint(GLFW_PLATFORM, GLFW_PLATFORM_NULL);
        if (glfwInit()) {
          g_glfwInitialized = true;
        }
      }
      if (!g_glfwInitialized) {
        errorOut = g_lastGlfwError.empty() ? "glfwInit() failed" : g_lastGlfwError;
        return false;
      }
    } else {
      g_glfwInitialized = true;
    }
    g_activePlatform = glfwGetPlatform();
    std::lock_guard<std::mutex> lock(g_wakeMutex);
    g_glfwPostable = g_activePlatform != GLFW_PLATFORM_NULL;
  }

  int major = 0;
  int minor = 0;
  int rev = 0;
  glfwGetVersion(&major, &minor, &rev);
  versionOut =
      std::to_string(major) + "." + std::to_string(minor) + "." + std::to_string(rev);
  platformOut = glfwPlatformName(g_activePlatform);
  return true;
}

bool createDesktopWindow(const WindowCreateOptions& opts, WindowInfo& out, std::string& errorOut) {
  std::string ver;
  std::string plat;
  if (!ensureGlfwReady(opts.hidden, ver, plat, errorOut)) return false;

  if (g_windowsById.count(opts.id) > 0) {
    destroyDesktopWindow(opts.id);
  }
  for (auto it = g_pendingPoll.closeRequested.begin(); it != g_pendingPoll.closeRequested.end();) {
    if (*it == opts.id) {
      it = g_pendingPoll.closeRequested.erase(it);
    } else {
      ++it;
    }
  }

  glfwDefaultWindowHints();
  glfwWindowHint(GLFW_RESIZABLE, GLFW_TRUE);
  glfwWindowHint(GLFW_DECORATED, opts.decorated ? GLFW_TRUE : GLFW_FALSE);
  glfwWindowHint(GLFW_VISIBLE, opts.hidden ? GLFW_FALSE : GLFW_TRUE);
  glfwWindowHint(GLFW_SCALE_TO_MONITOR, GLFW_TRUE);

  glfwWindowHint(GLFW_CLIENT_API, GLFW_NO_API);

  g_lastGlfwError.clear();
  GLFWwindow* win = glfwCreateWindow(
      opts.width > 0 ? opts.width : 1280, opts.height > 0 ? opts.height : 720, opts.title.c_str(),
      nullptr, nullptr);
  if (!win) {
    errorOut = g_lastGlfwError.empty() ? "glfwCreateWindow() failed" : g_lastGlfwError;
    return false;
  }

  GlfwWindowRecord rec{};
  rec.id = opts.id;
  rec.numericId = g_nextWindowId++;
  rec.handle = win;

  auto [it, _] = g_windowsById.emplace(opts.id, std::move(rec));
  GlfwWindowRecord* stored = &it->second;
  glfwSetWindowUserPointer(win, stored);
  glfwSetWindowCloseCallback(win, cbClose);
  glfwSetFramebufferSizeCallback(win, cbFramebufferSize);
  glfwSetWindowRefreshCallback(win, cbRefresh);
  glfwSetWindowIconifyCallback(win, cbIconify);
  glfwSetWindowContentScaleCallback(win, cbContentScale);
  glfwSetWindowFocusCallback(win, cbFocus);
  glfwSetCursorPosCallback(win, cbCursorPos);
  glfwSetMouseButtonCallback(win, cbMouseButton);
  glfwSetScrollCallback(win, cbScroll);
  glfwSetKeyCallback(win, cbKey);
  glfwSetCharCallback(win, cbChar);
  glfwSetDropCallback(win, cbDrop);

  WindowMetrics metrics = queryMetricsFor(win);
  cacheCursorScale(stored, metrics);
  out.id = opts.id;
  out.windowId = stored->numericId;
  out.width = metrics.width;
  out.height = metrics.height;
  out.pixelWidth = metrics.pixelWidth;
  out.pixelHeight = metrics.pixelHeight;
  out.scaleFactor = metrics.scaleFactor;
  out.nativeHandle = extractNativeHandle(win);
  return true;
}

void scrubPendingPollForWindow(const std::string& windowId) {
  auto& ev = g_pendingPoll.events;
  ev.erase(
      std::remove_if(
          ev.begin(),
          ev.end(),
          [&](const HostInputEventData& item) { return item.window == windowId; }),
      ev.end());
  auto& rz = g_pendingPoll.resized;
  rz.erase(
      std::remove_if(
          rz.begin(),
          rz.end(),
          [&](const WindowResizeEvent& item) { return item.window == windowId; }),
      rz.end());
  auto& df = g_pendingPoll.droppedFiles;
  df.erase(
      std::remove_if(
          df.begin(),
          df.end(),
          [&](const DroppedFilesEvent& item) { return item.window == windowId; }),
      df.end());
  auto& cr = g_pendingPoll.closeRequested;
  cr.erase(std::remove(cr.begin(), cr.end(), windowId), cr.end());
}

bool parseWindowDragMode(const std::string& mode, WindowDragMode& out) {
  if (mode == "move") {
    out = WindowDragMode::Move;
    return true;
  }
  if (mode == "nw") {
    out = WindowDragMode::NW;
    return true;
  }
  if (mode == "n") {
    out = WindowDragMode::N;
    return true;
  }
  if (mode == "ne") {
    out = WindowDragMode::NE;
    return true;
  }
  if (mode == "e") {
    out = WindowDragMode::E;
    return true;
  }
  if (mode == "se") {
    out = WindowDragMode::SE;
    return true;
  }
  if (mode == "s") {
    out = WindowDragMode::S;
    return true;
  }
  if (mode == "sw") {
    out = WindowDragMode::SW;
    return true;
  }
  if (mode == "w") {
    out = WindowDragMode::W;
    return true;
  }
  return false;
}

bool destroyDesktopWindow(const std::string& windowId) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end()) return false;
#if defined(__linux__)
  if (it->second.xic) {
    XDestroyIC(it->second.xic);
    it->second.xic = nullptr;
  }
  if (it->second.xim) {
    XCloseIM(it->second.xim);
    it->second.xim = nullptr;
  }
#endif
#if defined(_WIN32)
  if (g_windowDrag && g_windowDrag->windowId == windowId) {
    g_windowDrag.reset();
  }
#endif
  if (it->second.handle) {
    glfwDestroyWindow(it->second.handle);
    it->second.handle = nullptr;
  }
  g_windowsById.erase(it);
  scrubPendingPollForWindow(windowId);
  return true;
}

bool getDesktopWindowMetrics(
    const std::string& windowId, WindowMetrics& out, std::string& errorOut) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) {
    errorOut = "Unknown desktop window: " + windowId;
    return false;
  }
  out = queryMetricsFor(it->second.handle);
  return true;
}

bool setDesktopWindowSize(const std::string& windowId, int width, int height) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle || width <= 0 || height <= 0) return false;
  glfwSetWindowSize(it->second.handle, width, height);
  return true;
}

bool minimizeDesktopWindow(const std::string& windowId) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;
  glfwIconifyWindow(it->second.handle);
  return true;
}

bool toggleMaximizeDesktopWindow(const std::string& windowId) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;
  if (glfwGetWindowAttrib(it->second.handle, GLFW_MAXIMIZED) == GLFW_TRUE) {
    glfwRestoreWindow(it->second.handle);
  } else {
    glfwMaximizeWindow(it->second.handle);
  }
  return true;
}

bool restoreDesktopWindow(const std::string& windowId) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;
  glfwRestoreWindow(it->second.handle);
  return true;
}

// The monitor the window's windowed rectangle overlaps most, the primary one when it overlaps none.
static GLFWmonitor* monitorOf(const GlfwWindowRecord& rec) {
  GLFWmonitor* best = glfwGetPrimaryMonitor();
  int count = 0;
  GLFWmonitor** monitors = glfwGetMonitors(&count);
  long bestArea = 0;
  for (int i = 0; i < count; i++) {
    const GLFWvidmode* mode = glfwGetVideoMode(monitors[i]);
    if (!mode) continue;
    int mx = 0;
    int my = 0;
    glfwGetMonitorPos(monitors[i], &mx, &my);
    const long w = std::min(rec.windowedX + rec.windowedWidth, mx + mode->width) - std::max(rec.windowedX, mx);
    const long h = std::min(rec.windowedY + rec.windowedHeight, my + mode->height) - std::max(rec.windowedY, my);
    if (w <= 0 || h <= 0 || w * h <= bestArea) continue;
    bestArea = w * h;
    best = monitors[i];
  }
  return best;
}

bool setDesktopWindowFullscreen(const std::string& windowId, bool fullscreen) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;
  GlfwWindowRecord& rec = it->second;
  if ((glfwGetWindowMonitor(rec.handle) != nullptr) == fullscreen) return true;
  if (!fullscreen) {
    glfwSetWindowMonitor(
        rec.handle, nullptr, rec.windowedX, rec.windowedY, rec.windowedWidth, rec.windowedHeight, GLFW_DONT_CARE);
    return true;
  }
  glfwGetWindowPos(rec.handle, &rec.windowedX, &rec.windowedY);
  glfwGetWindowSize(rec.handle, &rec.windowedWidth, &rec.windowedHeight);
  GLFWmonitor* monitor = monitorOf(rec);
  const GLFWvidmode* mode = monitor ? glfwGetVideoMode(monitor) : nullptr;
  if (!mode) return false;
  // It stays on screen when a file dialog or another window takes the keyboard.
  glfwSetWindowAttrib(rec.handle, GLFW_AUTO_ICONIFY, GLFW_FALSE);
  glfwSetWindowMonitor(rec.handle, monitor, 0, 0, mode->width, mode->height, mode->refreshRate);
  return glfwGetWindowMonitor(rec.handle) != nullptr;
}

bool getDesktopWindowState(const std::string& windowId, WindowState& out) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;
  GLFWwindow* win = it->second.handle;
  out.maximized = glfwGetWindowAttrib(win, GLFW_MAXIMIZED) == GLFW_TRUE;
  out.minimized = glfwGetWindowAttrib(win, GLFW_ICONIFIED) == GLFW_TRUE;
  out.fullscreen = glfwGetWindowMonitor(win) != nullptr;
  out.focused = glfwGetWindowAttrib(win, GLFW_FOCUSED) == GLFW_TRUE;
  return true;
}

#if defined(_WIN32)
/** Follows the cursor for non-modal frameless window move or edge resize until the primary button is released. */
void updateWindowDrag() {
  if (!g_windowDrag) return;
  const auto& d = *g_windowDrag;
  auto it = g_windowsById.find(d.windowId);
  GLFWwindow* win = it != g_windowsById.end() ? it->second.handle : nullptr;
  HWND hwnd = win ? glfwGetWin32Window(win) : nullptr;
  POINT at{};
  if (!win || !hwnd || IsIconic(hwnd) || glfwGetWindowMonitor(win) != nullptr ||
      glfwGetWindowAttrib(win, GLFW_FOCUSED) == GLFW_FALSE || !GetCursorPos(&at)) {
    g_windowDrag.reset();
    return;
  }
  const LONG dx = at.x - d.cursor.x;
  const LONG dy = at.y - d.cursor.y;
  using M = WindowDragMode;
  const M m = d.mode;
  RECT target = d.start;
  UINT flags = SWP_NOZORDER | SWP_NOACTIVATE;
  if (m == M::Move) {
    OffsetRect(&target, dx, dy);
    flags |= SWP_NOSIZE;
  } else {
    float scale = 1.0f;
    glfwGetWindowContentScale(win, &scale, nullptr);
    const LONG minW = static_cast<LONG>(320 * scale);
    const LONG minH = static_cast<LONG>(240 * scale);
    if (m == M::W || m == M::NW || m == M::SW) target.left = std::min(target.left + dx, target.right - minW);
    if (m == M::E || m == M::NE || m == M::SE) target.right = std::max(target.right + dx, target.left + minW);
    if (m == M::N || m == M::NW || m == M::NE) target.top = std::min(target.top + dy, target.bottom - minH);
    if (m == M::S || m == M::SW || m == M::SE) target.bottom = std::max(target.bottom + dy, target.top + minH);
  }
  RECT now{};
  GetWindowRect(hwnd, &now);
  if ((flags & SWP_NOSIZE) ? (now.left != target.left || now.top != target.top) : !EqualRect(&now, &target)) {
    SetWindowPos(hwnd, nullptr, target.left, target.top, target.right - target.left, target.bottom - target.top, flags);
  }
  if (!isPrimaryMouseDown()) g_windowDrag.reset();
}
#endif

bool startDesktopWindowDrag(const std::string& windowId, const std::string& mode) {
  WindowDragMode parsed = WindowDragMode::Move;
  if (!parseWindowDragMode(mode, parsed)) return false;
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;

  auto emitPointerCancel = [&]() {
    it->second.buttonMask = 0;
    HostInputEventData cancelEv{};
    cancelEv.kind = "pointer";
    cancelEv.window = windowId;
    cancelEv.phase = "cancel";
    cancelEv.pointerId = 1;
    cancelEv.x = it->second.lastCursorX;
    cancelEv.y = it->second.lastCursorY;
    cancelEv.button = 0;
    cancelEv.buttons = 0;
    cancelEv.modifiers = 0;
    g_pendingPoll.events.push_back(std::move(cancelEv));
  };

  if (g_activePlatform == GLFW_PLATFORM_NULL) {
    emitPointerCancel();
    return true;
  }

#if defined(__linux__)
  if (g_activePlatform == GLFW_PLATFORM_X11) {
    long dir = 8;  // _NET_WM_MOVERESIZE_MOVE
    switch (parsed) {
      case WindowDragMode::NW: dir = 0; break;
      case WindowDragMode::N: dir = 1; break;
      case WindowDragMode::NE: dir = 2; break;
      case WindowDragMode::E: dir = 3; break;
      case WindowDragMode::SE: dir = 4; break;
      case WindowDragMode::S: dir = 5; break;
      case WindowDragMode::SW: dir = 6; break;
      case WindowDragMode::W: dir = 7; break;
      case WindowDragMode::Move: dir = 8; break;
    }

    Display* dpy = glfwGetX11Display();
    Window xwin = glfwGetX11Window(it->second.handle);
    if (!dpy || !xwin) return false;
    Atom moveResizeAtom = XInternAtom(dpy, "_NET_WM_MOVERESIZE", False);
    if (moveResizeAtom == None) return false;
    Window root = DefaultRootWindow(dpy);
    Window rootRet = 0;
    Window childRet = 0;
    int rootX = 0;
    int rootY = 0;
    int winX = 0;
    int winY = 0;
    unsigned int mask = 0;
    if (!XQueryPointer(dpy, root, &rootRet, &childRet, &rootX, &rootY, &winX, &winY, &mask)) {
      return false;
    }

    emitPointerCancel();
    XUngrabPointer(dpy, CurrentTime);
    XEvent ev{};
    ev.xclient.type = ClientMessage;
    ev.xclient.window = xwin;
    ev.xclient.message_type = moveResizeAtom;
    ev.xclient.format = 32;
    ev.xclient.data.l[0] = rootX;
    ev.xclient.data.l[1] = rootY;
    ev.xclient.data.l[2] = dir;
    ev.xclient.data.l[3] = Button1;
    ev.xclient.data.l[4] = 1;
    XSendEvent(dpy, root, False, SubstructureRedirectMask | SubstructureNotifyMask, &ev);
    XFlush(dpy);
    return true;
  }
  return false;
#elif defined(_WIN32)
  HWND hwnd = glfwGetWin32Window(it->second.handle);
  if (!hwnd || IsIconic(hwnd) || glfwGetWindowMonitor(it->second.handle) != nullptr || !isPrimaryMouseDown()) return false;
  POINT pt{};
  if (!GetCursorPos(&pt)) return false;
  if (parsed != WindowDragMode::Move) {
    if (IsZoomed(hwnd)) return false;
  } else if (IsZoomed(hwnd)) {
    RECT maxRect{};
    GetWindowRect(hwnd, &maxRect);
    const LONG maxW = std::max<LONG>(1, maxRect.right - maxRect.left);
    const double ratio = std::clamp(static_cast<double>(pt.x - maxRect.left) / static_cast<double>(maxW), 0.0, 1.0);
    const LONG grabY = std::max<LONG>(0, pt.y - maxRect.top);
    glfwRestoreWindow(it->second.handle);
    RECT restored{};
    GetWindowRect(hwnd, &restored);
    const LONG w = std::max<LONG>(1, restored.right - restored.left);
    const LONG h = std::max<LONG>(1, restored.bottom - restored.top);
    SetWindowPos(hwnd, nullptr, pt.x - static_cast<LONG>(ratio * static_cast<double>(w)),
                 pt.y - std::min<LONG>(grabY, h / 4), 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    // Re-anchor once if moving onto a different-DPI monitor triggered WM_DPICHANGED scaling.
    RECT after{};
    GetWindowRect(hwnd, &after);
    const LONG w2 = std::max<LONG>(1, after.right - after.left);
    const LONG h2 = std::max<LONG>(1, after.bottom - after.top);
    if (w2 != w || h2 != h) {
      SetWindowPos(hwnd, nullptr, pt.x - static_cast<LONG>(ratio * static_cast<double>(w2)),
                   pt.y - std::min<LONG>(grabY, h2 / 4), 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }
  }
  // Drive frameless move and resize non-modally from pollDesktopEvents() so Windows WS_POPUP
  // windows drag reliably after async RPC dispatch without stalling the render loop.
  WindowDrag drag{windowId, parsed};
  GetWindowRect(hwnd, &drag.start);
  drag.cursor = pt;
  ReleaseCapture();
  emitPointerCancel();
  g_windowDrag = drag;
  return true;
#else
  (void)parsed;
  (void)emitPointerCancel;
  return false;
#endif
}

std::string getDesktopClipboardText(const std::string& windowId) {
  auto it = g_windowsById.find(windowId);
  GLFWwindow* win = (it != g_windowsById.end()) ? it->second.handle : nullptr;
  const char* s = glfwGetClipboardString(win);
  return s ? std::string(s) : std::string();
}

bool setDesktopClipboardText(const std::string& windowId, const std::string& text) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;
  glfwSetClipboardString(it->second.handle, text.c_str());
  return true;
}

PollEventsResult pollDesktopEvents() {
  if (g_glfwInitialized) {
    glfwPollEvents();
#if defined(_WIN32)
    updateWindowDrag();
#endif
  }
  PollEventsResult out = std::move(g_pendingPoll);
  g_pendingPoll = PollEventsResult{};
  return out;
}

void waitDesktopEvents(double timeoutSeconds) {
  if (!(timeoutSeconds > 0.0)) return;
  {
    std::unique_lock<std::mutex> lock(g_wakeMutex);
    if (!g_glfwPostable) {
      // No event source: GLFW's null platform returns at once, so wait out the timeout or a wake here.
      g_wakeCv.wait_for(lock, std::chrono::duration<double>(timeoutSeconds), [] { return g_wakePosted; });
      g_wakePosted = false;
      return;
    }
  }
  const auto& p = g_pendingPoll;
  if (!p.events.empty() || !p.resized.empty() || !p.droppedFiles.empty() || !p.closeRequested.empty()) return;
  glfwWaitEventsTimeout(timeoutSeconds);
}

void wakeDesktopEvents() {
  std::lock_guard<std::mutex> lock(g_wakeMutex);
  if (g_glfwPostable) {
    glfwPostEmptyEvent();
  } else {
    g_wakePosted = true;
    g_wakeCv.notify_all();
  }
}

bool setDesktopImeState(const std::string& windowId, const ImeStateInput& state) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;
  auto& rec = it->second;
  rec.imeState = state;
#if defined(__linux__)
  if (g_activePlatform == GLFW_PLATFORM_X11) {
    Display* dpy = glfwGetX11Display();
    Window xwin = glfwGetX11Window(rec.handle);
    if (dpy && xwin) {
      if (!rec.xim) {
        std::setlocale(LC_CTYPE, "");
        XSetLocaleModifiers("");
        rec.xim = XOpenIM(dpy, nullptr, nullptr, nullptr);
      }
      if (rec.xim && !rec.xic) {
        rec.xic = XCreateIC(
            rec.xim, XNInputStyle, XIMPreeditNothing | XIMStatusNothing, XNClientWindow, xwin,
            XNFocusWindow, xwin, nullptr);
      }
      if (rec.xic) {
        if (state.active) {
          WindowMetrics m = queryMetricsFor(rec.handle);
          const float xScale = (m.pixelWidth > 0 && m.width > 0)
                                   ? (static_cast<float>(m.width) / static_cast<float>(m.pixelWidth))
                                   : 1.0f;
          const float yScale =
              (m.pixelHeight > 0 && m.height > 0)
                  ? (static_cast<float>(m.height) / static_cast<float>(m.pixelHeight))
                  : 1.0f;
          XPoint spot{};
          spot.x = static_cast<short>(std::lround(state.x * xScale));
          spot.y = static_cast<short>(std::lround((state.y + state.h) * yScale));
          XVaNestedList preeditAttr = XVaCreateNestedList(0, XNSpotLocation, &spot, nullptr);
          if (preeditAttr) {
            XSetICValues(rec.xic, XNPreeditAttributes, preeditAttr, nullptr);
            XFree(preeditAttr);
          }
          XSetICFocus(rec.xic);
        } else {
          XUnsetICFocus(rec.xic);
        }
      }
    }
  }
#endif
  return true;
}

bool setDesktopCursor(const std::string& windowId, const std::string& cursorName) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;
  if (g_activePlatform == GLFW_PLATFORM_NULL) return true;
  const int shape = mapGlfwCursorShape(cursorName);
  GLFWcursor* cursor = nullptr;
  auto cit = g_cursors.find(shape);
  if (cit != g_cursors.end()) {
    cursor = cit->second;
  } else {
    cursor = glfwCreateStandardCursor(shape);
    if (cursor) g_cursors[shape] = cursor;
  }
  glfwSetCursor(it->second.handle, cursor);
  return true;
}

bool setDesktopPointerLock(const std::string& windowId, bool locked) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;
  auto& rec = it->second;
  if (rec.pointerLocked == locked) return true;
  // Leaving GLFW_CURSOR_DISABLED warps the cursor back to where the lock began.
  glfwSetInputMode(rec.handle, GLFW_CURSOR, locked ? GLFW_CURSOR_DISABLED : GLFW_CURSOR_NORMAL);
  if (glfwRawMouseMotionSupported()) {
    glfwSetInputMode(rec.handle, GLFW_RAW_MOUSE_MOTION, locked ? GLFW_TRUE : GLFW_FALSE);
  }
  if (locked) glfwGetCursorPos(rec.handle, &rec.lockPrevX, &rec.lockPrevY);
  rec.pointerLocked = locked;
  return true;
}

uint32_t pollDesktopGamepads(
    int32_t* outIds, uint32_t* outButtons, float* outAxes, uint32_t maxSlots) {
  if (!g_glfwInitialized || !outIds || !outButtons || !outAxes || maxSlots == 0) return 0;
  uint32_t count = 0;
  for (int jid = GLFW_JOYSTICK_1; jid <= GLFW_JOYSTICK_LAST && count < maxSlots; ++jid) {
    if (!glfwJoystickIsGamepad(jid)) continue;
    GLFWgamepadstate state{};
    if (!glfwGetGamepadState(jid, &state)) continue;
    outIds[count] = jid - GLFW_JOYSTICK_1;
    uint32_t mask = 0;
    for (int b = 0; b <= GLFW_GAMEPAD_BUTTON_LAST && b < 32; ++b) {
      if (state.buttons[b] == GLFW_PRESS) mask |= (1u << static_cast<uint32_t>(b));
    }
    outButtons[count] = mask;
    float* axes = outAxes + static_cast<size_t>(count) * 6;
    axes[0] = state.axes[GLFW_GAMEPAD_AXIS_LEFT_X];
    axes[1] = state.axes[GLFW_GAMEPAD_AXIS_LEFT_Y];
    axes[2] = state.axes[GLFW_GAMEPAD_AXIS_RIGHT_X];
    axes[3] = state.axes[GLFW_GAMEPAD_AXIS_RIGHT_Y];
    // Normalize triggers from [-1, 1] to [0, 1] to match the W3C Gamepad API.
    axes[4] = (state.axes[GLFW_GAMEPAD_AXIS_LEFT_TRIGGER] + 1.0f) * 0.5f;
    axes[5] = (state.axes[GLFW_GAMEPAD_AXIS_RIGHT_TRIGGER] + 1.0f) * 0.5f;
    ++count;
  }
  return count;
}

}  // namespace icicle::desktop
