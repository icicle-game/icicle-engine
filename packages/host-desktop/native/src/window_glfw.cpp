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
#include <cmath>
#include <cstddef>
#include <cstdlib>
#include <cstring>
#include <optional>
#include <sstream>
#include <unordered_map>

namespace icicle::desktop {
namespace {

// Minimal OpenGL 3.3 Core types/constants loaded via glfwGetProcAddress (zero system GL headers).
using GLenum = unsigned int;
using GLuint = unsigned int;
using GLint = int;
using GLsizei = int;
using GLfloat = float;
using GLchar = char;

constexpr GLenum kGlTexture2D = 0x0DE1u;
constexpr GLenum kGlRgba = 0x1908u;
constexpr GLenum kGlRgba8 = 0x8058u;
constexpr GLenum kGlUnsignedByte = 0x1401u;
constexpr GLenum kGlLinear = 0x2601u;
constexpr GLenum kGlClampToEdge = 0x812Fu;
constexpr GLenum kGlTextureMinFilter = 0x2801u;
constexpr GLenum kGlTextureMagFilter = 0x2800u;
constexpr GLenum kGlTextureWrapS = 0x2802u;
constexpr GLenum kGlTextureWrapT = 0x2803u;
constexpr GLenum kGlUnpackAlignment = 0x0CF5u;
constexpr GLenum kGlUnpackRowLength = 0x0CF2u;
constexpr GLenum kGlVertexShader = 0x8B31u;
constexpr GLenum kGlFragmentShader = 0x8B30u;
constexpr GLenum kGlCompileStatus = 0x8B81u;
constexpr GLenum kGlLinkStatus = 0x8B82u;
constexpr GLenum kGlTriangles = 0x0004u;
constexpr GLenum kGlTexture0 = 0x84C0u;
constexpr GLenum kGlColorBufferBit = 0x00004000u;

using PFN_glViewport = void (*)(GLint, GLint, GLsizei, GLsizei);
using PFN_glClearColor = void (*)(GLfloat, GLfloat, GLfloat, GLfloat);
using PFN_glClear = void (*)(GLenum);
using PFN_glGenTextures = void (*)(GLsizei, GLuint*);
using PFN_glDeleteTextures = void (*)(GLsizei, const GLuint*);
using PFN_glActiveTexture = void (*)(GLenum);
using PFN_glBindTexture = void (*)(GLenum, GLuint);
using PFN_glTexParameteri = void (*)(GLenum, GLenum, GLint);
using PFN_glPixelStorei = void (*)(GLenum, GLint);
using PFN_glTexImage2D =
    void (*)(GLenum, GLint, GLint, GLsizei, GLsizei, GLint, GLenum, GLenum, const void*);
using PFN_glTexSubImage2D =
    void (*)(GLenum, GLint, GLint, GLint, GLsizei, GLsizei, GLenum, GLenum, const void*);
using PFN_glCreateShader = GLuint (*)(GLenum);
using PFN_glShaderSource = void (*)(GLuint, GLsizei, const GLchar* const*, const GLint*);
using PFN_glCompileShader = void (*)(GLuint);
using PFN_glGetShaderiv = void (*)(GLuint, GLenum, GLint*);
using PFN_glDeleteShader = void (*)(GLuint);
using PFN_glCreateProgram = GLuint (*)();
using PFN_glAttachShader = void (*)(GLuint, GLuint);
using PFN_glLinkProgram = void (*)(GLuint);
using PFN_glGetProgramiv = void (*)(GLuint, GLenum, GLint*);
using PFN_glDeleteProgram = void (*)(GLuint);
using PFN_glUseProgram = void (*)(GLuint);
using PFN_glGetUniformLocation = GLint (*)(GLuint, const GLchar*);
using PFN_glUniform1i = void (*)(GLint, GLint);
using PFN_glGenVertexArrays = void (*)(GLsizei, GLuint*);
using PFN_glDeleteVertexArrays = void (*)(GLsizei, const GLuint*);
using PFN_glBindVertexArray = void (*)(GLuint);
using PFN_glDrawArrays = void (*)(GLenum, GLint, GLsizei);

struct GlBlitApi {
  bool loaded = false;
  PFN_glViewport Viewport = nullptr;
  PFN_glClearColor ClearColor = nullptr;
  PFN_glClear Clear = nullptr;
  PFN_glGenTextures GenTextures = nullptr;
  PFN_glDeleteTextures DeleteTextures = nullptr;
  PFN_glActiveTexture ActiveTexture = nullptr;
  PFN_glBindTexture BindTexture = nullptr;
  PFN_glTexParameteri TexParameteri = nullptr;
  PFN_glPixelStorei PixelStorei = nullptr;
  PFN_glTexImage2D TexImage2D = nullptr;
  PFN_glTexSubImage2D TexSubImage2D = nullptr;
  PFN_glCreateShader CreateShader = nullptr;
  PFN_glShaderSource ShaderSource = nullptr;
  PFN_glCompileShader CompileShader = nullptr;
  PFN_glGetShaderiv GetShaderiv = nullptr;
  PFN_glDeleteShader DeleteShader = nullptr;
  PFN_glCreateProgram CreateProgram = nullptr;
  PFN_glAttachShader AttachShader = nullptr;
  PFN_glLinkProgram LinkProgram = nullptr;
  PFN_glGetProgramiv GetProgramiv = nullptr;
  PFN_glDeleteProgram DeleteProgram = nullptr;
  PFN_glUseProgram UseProgram = nullptr;
  PFN_glGetUniformLocation GetUniformLocation = nullptr;
  PFN_glUniform1i Uniform1i = nullptr;
  PFN_glGenVertexArrays GenVertexArrays = nullptr;
  PFN_glDeleteVertexArrays DeleteVertexArrays = nullptr;
  PFN_glBindVertexArray BindVertexArray = nullptr;
  PFN_glDrawArrays DrawArrays = nullptr;
};

template <typename Fn>
Fn loadGl(const char* name) {
  return reinterpret_cast<Fn>(glfwGetProcAddress(name));
}

bool ensureGlBlitApi(GlBlitApi& gl) {
  if (gl.loaded) return true;
  gl.Viewport = loadGl<PFN_glViewport>("glViewport");
  gl.ClearColor = loadGl<PFN_glClearColor>("glClearColor");
  gl.Clear = loadGl<PFN_glClear>("glClear");
  gl.GenTextures = loadGl<PFN_glGenTextures>("glGenTextures");
  gl.DeleteTextures = loadGl<PFN_glDeleteTextures>("glDeleteTextures");
  gl.ActiveTexture = loadGl<PFN_glActiveTexture>("glActiveTexture");
  gl.BindTexture = loadGl<PFN_glBindTexture>("glBindTexture");
  gl.TexParameteri = loadGl<PFN_glTexParameteri>("glTexParameteri");
  gl.PixelStorei = loadGl<PFN_glPixelStorei>("glPixelStorei");
  gl.TexImage2D = loadGl<PFN_glTexImage2D>("glTexImage2D");
  gl.TexSubImage2D = loadGl<PFN_glTexSubImage2D>("glTexSubImage2D");
  gl.CreateShader = loadGl<PFN_glCreateShader>("glCreateShader");
  gl.ShaderSource = loadGl<PFN_glShaderSource>("glShaderSource");
  gl.CompileShader = loadGl<PFN_glCompileShader>("glCompileShader");
  gl.GetShaderiv = loadGl<PFN_glGetShaderiv>("glGetShaderiv");
  gl.DeleteShader = loadGl<PFN_glDeleteShader>("glDeleteShader");
  gl.CreateProgram = loadGl<PFN_glCreateProgram>("glCreateProgram");
  gl.AttachShader = loadGl<PFN_glAttachShader>("glAttachShader");
  gl.LinkProgram = loadGl<PFN_glLinkProgram>("glLinkProgram");
  gl.GetProgramiv = loadGl<PFN_glGetProgramiv>("glGetProgramiv");
  gl.DeleteProgram = loadGl<PFN_glDeleteProgram>("glDeleteProgram");
  gl.UseProgram = loadGl<PFN_glUseProgram>("glUseProgram");
  gl.GetUniformLocation = loadGl<PFN_glGetUniformLocation>("glGetUniformLocation");
  gl.Uniform1i = loadGl<PFN_glUniform1i>("glUniform1i");
  gl.GenVertexArrays = loadGl<PFN_glGenVertexArrays>("glGenVertexArrays");
  gl.DeleteVertexArrays = loadGl<PFN_glDeleteVertexArrays>("glDeleteVertexArrays");
  gl.BindVertexArray = loadGl<PFN_glBindVertexArray>("glBindVertexArray");
  gl.DrawArrays = loadGl<PFN_glDrawArrays>("glDrawArrays");
  gl.loaded = gl.Viewport && gl.ClearColor && gl.Clear && gl.GenTextures && gl.DeleteTextures &&
              gl.ActiveTexture && gl.BindTexture && gl.TexParameteri && gl.PixelStorei &&
              gl.TexImage2D && gl.TexSubImage2D && gl.CreateShader && gl.ShaderSource &&
              gl.CompileShader && gl.GetShaderiv && gl.DeleteShader && gl.CreateProgram &&
              gl.AttachShader && gl.LinkProgram && gl.GetProgramiv && gl.DeleteProgram &&
              gl.UseProgram && gl.GetUniformLocation && gl.Uniform1i && gl.GenVertexArrays &&
              gl.DeleteVertexArrays && gl.BindVertexArray && gl.DrawArrays;
  return gl.loaded;
}

struct GlPresenter {
  bool ready = false;
  GLuint program = 0;
  GLuint vao = 0;
  GLuint texture = 0;
  GLint locTex = -1;
  GLint locSwapRb = -1;
  int texWidth = 0;
  int texHeight = 0;
};

struct GlfwWindowRecord {
  std::string id;
  uint32_t numericId = 0;
  GLFWwindow* handle = nullptr;
  bool hasGlContext = false;
  GlPresenter gl{};
  uint64_t frameCount = 0;
  uint64_t uploadedFrames = 0;
  std::string rendererName;
  double lastCursorX = 0.0;
  double lastCursorY = 0.0;
  int buttonMask = 0;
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
std::string g_lastGlfwError;
uint32_t g_nextWindowId = 1;
GlBlitApi g_gl{};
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

std::string uint64Hex(uint64_t v) {
  if (v == 0) return "";
  std::ostringstream os;
  os << "0x" << std::hex << v;
  return os.str();
}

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
  float sy = 1.0f;
  glfwGetWindowContentScale(win, &sx, &sy);
  if (m.pixelWidth <= 0) m.pixelWidth = m.width;
  if (m.pixelHeight <= 0) m.pixelHeight = m.height;
  if (m.width > 0 && m.pixelWidth > 0) {
    m.scaleFactor = static_cast<float>(m.pixelWidth) / static_cast<float>(m.width);
  } else {
    m.scaleFactor = sx > 0.0f ? sx : 1.0f;
  }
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

bool initGlPresenter(GlPresenter& p) {
  if (!ensureGlBlitApi(g_gl)) return false;

  static const char* kVertSrc =
      "#version 330 core\n"
      "out vec2 vUv;\n"
      "void main() {\n"
      "  vec2 pos = vec2((gl_VertexID == 1) ? 3.0 : -1.0, (gl_VertexID == 2) ? 3.0 : -1.0);\n"
      "  vUv = vec2(pos.x * 0.5 + 0.5, 0.5 - pos.y * 0.5);\n"
      "  gl_Position = vec4(pos, 0.0, 1.0);\n"
      "}\n";
  static const char* kFragSrc =
      "#version 330 core\n"
      "in vec2 vUv;\n"
      "out vec4 oColor;\n"
      "uniform sampler2D uTex;\n"
      "uniform int uSwapRb;\n"
      "void main() {\n"
      "  vec4 c = texture(uTex, vUv);\n"
      "  oColor = (uSwapRb != 0) ? vec4(c.b, c.g, c.r, 1.0) : vec4(c.rgb, 1.0);\n"
      "}\n";

  auto compile = [](GLenum type, const char* src) -> GLuint {
    GLuint s = g_gl.CreateShader(type);
    g_gl.ShaderSource(s, 1, &src, nullptr);
    g_gl.CompileShader(s);
    GLint ok = 0;
    g_gl.GetShaderiv(s, kGlCompileStatus, &ok);
    if (!ok) {
      g_gl.DeleteShader(s);
      return 0;
    }
    return s;
  };

  GLuint vs = compile(kGlVertexShader, kVertSrc);
  GLuint fs = compile(kGlFragmentShader, kFragSrc);
  if (!vs || !fs) {
    if (vs) g_gl.DeleteShader(vs);
    if (fs) g_gl.DeleteShader(fs);
    return false;
  }

  p.program = g_gl.CreateProgram();
  g_gl.AttachShader(p.program, vs);
  g_gl.AttachShader(p.program, fs);
  g_gl.LinkProgram(p.program);
  g_gl.DeleteShader(vs);
  g_gl.DeleteShader(fs);

  GLint linked = 0;
  g_gl.GetProgramiv(p.program, kGlLinkStatus, &linked);
  if (!linked) {
    g_gl.DeleteProgram(p.program);
    p.program = 0;
    return false;
  }

  p.locTex = g_gl.GetUniformLocation(p.program, "uTex");
  p.locSwapRb = g_gl.GetUniformLocation(p.program, "uSwapRb");
  g_gl.GenVertexArrays(1, &p.vao);
  g_gl.GenTextures(1, &p.texture);
  g_gl.BindTexture(kGlTexture2D, p.texture);
  g_gl.TexParameteri(kGlTexture2D, kGlTextureMinFilter, static_cast<GLint>(kGlLinear));
  g_gl.TexParameteri(kGlTexture2D, kGlTextureMagFilter, static_cast<GLint>(kGlLinear));
  g_gl.TexParameteri(kGlTexture2D, kGlTextureWrapS, static_cast<GLint>(kGlClampToEdge));
  g_gl.TexParameteri(kGlTexture2D, kGlTextureWrapT, static_cast<GLint>(kGlClampToEdge));
  p.ready = true;
  return true;
}

void destroyGlPresenter(GlPresenter& p) {
  if (!p.ready || !g_gl.loaded) return;
  if (p.texture) {
    g_gl.DeleteTextures(1, &p.texture);
    p.texture = 0;
  }
  if (p.vao) {
    g_gl.DeleteVertexArrays(1, &p.vao);
    p.vao = 0;
  }
  if (p.program) {
    g_gl.DeleteProgram(p.program);
    p.program = 0;
  }
  p.texWidth = 0;
  p.texHeight = 0;
  p.ready = false;
}

GlfwWindowRecord* recordFrom(GLFWwindow* win) {
  return static_cast<GlfwWindowRecord*>(glfwGetWindowUserPointer(win));
}

void cbClose(GLFWwindow* win) {
  if (auto* rec = recordFrom(win)) {
    g_pendingPoll.closeRequested.push_back(rec->id);
  }
}

void cbFramebufferSize(GLFWwindow* win, int /*fbW*/, int /*fbH*/) {
  if (auto* rec = recordFrom(win)) {
    WindowMetrics m = queryMetricsFor(win);
    g_pendingPoll.resized.push_back(
        WindowResizeEvent{rec->id, m.width, m.height, m.pixelWidth, m.pixelHeight, m.scaleFactor});
  }
}

void cbContentScale(GLFWwindow* win, float /*xscale*/, float /*yscale*/) {
  if (auto* rec = recordFrom(win)) {
    WindowMetrics m = queryMetricsFor(win);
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
    WindowMetrics m = queryMetricsFor(win);
    const double sx = (m.width > 0) ? (static_cast<double>(m.pixelWidth) / m.width) : 1.0;
    const double sy = (m.height > 0) ? (static_cast<double>(m.pixelHeight) / m.height) : 1.0;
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
/** An edge resize under way: the window and cursor where it began, in physical pixels. */
struct WindowResizeDrag {
  std::string windowId;
  WindowDragMode mode;
  RECT start{};
  POINT cursor{};
};
std::optional<WindowResizeDrag> g_resizeDrag;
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
    // The press that began the resize was cancelled, so its release says nothing either.
    if (action == GLFW_RELEASE && button == GLFW_MOUSE_BUTTON_LEFT && g_resizeDrag) return;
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
    glfwTerminate();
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

  const bool useGlPresenter =
      (!opts.hidden && !opts.noApi && g_activePlatform != GLFW_PLATFORM_NULL);
  if (useGlPresenter) {
    glfwWindowHint(GLFW_CLIENT_API, GLFW_OPENGL_API);
    glfwWindowHint(GLFW_CONTEXT_VERSION_MAJOR, 3);
    glfwWindowHint(GLFW_CONTEXT_VERSION_MINOR, 3);
    glfwWindowHint(GLFW_OPENGL_PROFILE, GLFW_OPENGL_CORE_PROFILE);
#if defined(__APPLE__)
    glfwWindowHint(GLFW_OPENGL_FORWARD_COMPAT, GLFW_TRUE);
#endif
  } else {
    glfwWindowHint(GLFW_CLIENT_API, GLFW_NO_API);
  }

  g_lastGlfwError.clear();
  GLFWwindow* win = glfwCreateWindow(
      opts.width > 0 ? opts.width : 1280, opts.height > 0 ? opts.height : 720, opts.title.c_str(),
      nullptr, nullptr);
  if (!win && useGlPresenter) {
    // Retry with GLFW_NO_API if OpenGL 3.3 Core context creation fails on exotic headless setups.
    glfwDefaultWindowHints();
    glfwWindowHint(GLFW_RESIZABLE, GLFW_TRUE);
    glfwWindowHint(GLFW_DECORATED, opts.decorated ? GLFW_TRUE : GLFW_FALSE);
    glfwWindowHint(GLFW_VISIBLE, opts.hidden ? GLFW_FALSE : GLFW_TRUE);
    glfwWindowHint(GLFW_CLIENT_API, GLFW_NO_API);
    win = glfwCreateWindow(
        opts.width > 0 ? opts.width : 1280, opts.height > 0 ? opts.height : 720, opts.title.c_str(),
        nullptr, nullptr);
  }
  if (!win) {
    errorOut = g_lastGlfwError.empty() ? "glfwCreateWindow() failed" : g_lastGlfwError;
    return false;
  }

  GlfwWindowRecord rec{};
  rec.id = opts.id;
  rec.numericId = g_nextWindowId++;
  rec.handle = win;
  rec.hasGlContext = (glfwGetWindowAttrib(win, GLFW_CLIENT_API) == GLFW_OPENGL_API);
  if (rec.hasGlContext) {
    glfwMakeContextCurrent(win);
    glfwSwapInterval(0);
    if (initGlPresenter(rec.gl)) {
      rec.rendererName = "glfw-gl3";
    } else {
      rec.rendererName = "glfw-gl3-fallback";
    }
  } else {
    rec.rendererName = "glfw-" + plat;
  }

  auto [it, _] = g_windowsById.emplace(opts.id, std::move(rec));
  GlfwWindowRecord* stored = &it->second;
  glfwSetWindowUserPointer(win, stored);
  glfwSetWindowCloseCallback(win, cbClose);
  glfwSetFramebufferSizeCallback(win, cbFramebufferSize);
  glfwSetWindowContentScaleCallback(win, cbContentScale);
  glfwSetWindowFocusCallback(win, cbFocus);
  glfwSetCursorPosCallback(win, cbCursorPos);
  glfwSetMouseButtonCallback(win, cbMouseButton);
  glfwSetScrollCallback(win, cbScroll);
  glfwSetKeyCallback(win, cbKey);
  glfwSetCharCallback(win, cbChar);
  glfwSetDropCallback(win, cbDrop);

  WindowMetrics metrics = queryMetricsFor(win);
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
  if (it->second.handle) {
    if (it->second.hasGlContext && it->second.gl.ready) {
      glfwMakeContextCurrent(it->second.handle);
      destroyGlPresenter(it->second.gl);
    }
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
/** Follows the cursor with the dragged edges, and ends once the button is released. */
void updateResizeDrag() {
  if (!g_resizeDrag) return;
  const auto& d = *g_resizeDrag;
  auto it = g_windowsById.find(d.windowId);
  GLFWwindow* win = it != g_windowsById.end() ? it->second.handle : nullptr;
  POINT at{};
  if (!win || !GetCursorPos(&at)) {
    g_resizeDrag.reset();
    return;
  }
  float scale = 1.0f;
  glfwGetWindowContentScale(win, &scale, nullptr);
  const LONG minW = static_cast<LONG>(320 * scale);
  const LONG minH = static_cast<LONG>(240 * scale);
  const LONG dx = at.x - d.cursor.x;
  const LONG dy = at.y - d.cursor.y;
  using M = WindowDragMode;
  const M m = d.mode;
  RECT r = d.start;
  if (m == M::W || m == M::NW || m == M::SW) r.left = std::min(r.left + dx, r.right - minW);
  if (m == M::E || m == M::NE || m == M::SE) r.right = std::max(r.right + dx, r.left + minW);
  if (m == M::N || m == M::NW || m == M::NE) r.top = std::min(r.top + dy, r.bottom - minH);
  if (m == M::S || m == M::SW || m == M::SE) r.bottom = std::max(r.bottom + dy, r.top + minH);
  HWND hwnd = glfwGetWin32Window(win);
  RECT now{};
  GetWindowRect(hwnd, &now);
  if (!EqualRect(&now, &r)) {
    SetWindowPos(hwnd, nullptr, r.left, r.top, r.right - r.left, r.bottom - r.top,
                 SWP_NOZORDER | SWP_NOACTIVATE);
  }
  if (glfwGetMouseButton(win, GLFW_MOUSE_BUTTON_LEFT) != GLFW_PRESS) g_resizeDrag.reset();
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
  if (!hwnd) return false;
  if (parsed != WindowDragMode::Move) {
    // Windows refuses SC_SIZE for a window without WS_THICKFRAME, and its modal loop would stop
    // rendering, so the poll resizes the window itself while the button is held.
    if (IsZoomed(hwnd) || glfwGetMouseButton(it->second.handle, GLFW_MOUSE_BUTTON_LEFT) != GLFW_PRESS) {
      return false;
    }
    WindowResizeDrag drag{windowId, parsed};
    GetWindowRect(hwnd, &drag.start);
    GetCursorPos(&drag.cursor);
    emitPointerCancel();
    g_resizeDrag = drag;
    return true;
  }
  POINT pt{};
  GetCursorPos(&pt);
  emitPointerCancel();
  ReleaseCapture();
  SendMessage(hwnd, WM_NCLBUTTONDOWN, HTCAPTION, MAKELPARAM(pt.x, pt.y));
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
    updateResizeDrag();
#endif
  }
  PollEventsResult out = std::move(g_pendingPoll);
  g_pendingPoll = PollEventsResult{};
  return out;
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
          const float invScale = (m.scaleFactor > 0.0f) ? (1.0f / m.scaleFactor) : 1.0f;
          XPoint spot{};
          spot.x = static_cast<short>(std::lround(state.x * invScale));
          spot.y = static_cast<short>(std::lround((state.y + state.h) * invScale));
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

PresentResult presentDesktopFrame(const std::string& windowId, const PresentFrameInput& frame) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) {
    return PresentResult{false, 0, false, 0, ""};
  }
  auto& rec = it->second;
  rec.frameCount += 1;

  bool uploaded = false;
  const bool validDims = frame.width > 0 && frame.height > 0 && frame.width <= 16384 &&
                         frame.height <= 16384 && frame.bytesPerRow > 0 &&
                         (frame.bytesPerRow % 4) == 0 &&
                         static_cast<size_t>(frame.bytesPerRow) >=
                             static_cast<size_t>(frame.width) * 4u &&
                         frame.byteLength >= static_cast<size_t>(frame.bytesPerRow) *
                                                 static_cast<size_t>(frame.height);

  if (frame.pixels != nullptr && validDims) {
    if (rec.hasGlContext && rec.gl.ready && g_gl.loaded) {
      glfwMakeContextCurrent(rec.handle);
      int fbW = 0;
      int fbH = 0;
      glfwGetFramebufferSize(rec.handle, &fbW, &fbH);
      g_gl.Viewport(0, 0, fbW > 0 ? fbW : frame.width, fbH > 0 ? fbH : frame.height);
      g_gl.ClearColor(0.0f, 0.0f, 0.0f, 1.0f);
      g_gl.Clear(kGlColorBufferBit);

      g_gl.ActiveTexture(kGlTexture0);
      g_gl.BindTexture(kGlTexture2D, rec.gl.texture);
      g_gl.PixelStorei(kGlUnpackAlignment, 4);
      g_gl.PixelStorei(kGlUnpackRowLength, frame.bytesPerRow / 4);
      if (rec.gl.texWidth != frame.width || rec.gl.texHeight != frame.height) {
        g_gl.TexImage2D(
            kGlTexture2D, 0, static_cast<GLint>(kGlRgba8), frame.width, frame.height, 0, kGlRgba,
            kGlUnsignedByte, frame.pixels);
        rec.gl.texWidth = frame.width;
        rec.gl.texHeight = frame.height;
      } else {
        g_gl.TexSubImage2D(
            kGlTexture2D, 0, 0, 0, frame.width, frame.height, kGlRgba, kGlUnsignedByte,
            frame.pixels);
      }
      g_gl.PixelStorei(kGlUnpackRowLength, 0);

      g_gl.UseProgram(rec.gl.program);
      g_gl.Uniform1i(rec.gl.locTex, 0);
      g_gl.Uniform1i(rec.gl.locSwapRb, frame.isBgra ? 1 : 0);
      g_gl.BindVertexArray(rec.gl.vao);
      g_gl.DrawArrays(kGlTriangles, 0, 3);
      glfwSwapBuffers(rec.handle);

      rec.uploadedFrames += 1;
      uploaded = true;
    } else if (g_activePlatform == GLFW_PLATFORM_NULL) {
      // Headless GLFW null platform validates the pixel upload contract without a display server.
      rec.uploadedFrames += 1;
      uploaded = true;
    }
  }

  return PresentResult{true, rec.frameCount, uploaded, rec.uploadedFrames, rec.rendererName};
}

}  // namespace icicle::desktop
