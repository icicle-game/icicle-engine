#include "window_sdl3.h"

#include "dynlib.h"
#include "sdl3_dyn.h"

#include <cstdio>
#include <cstdlib>
#include <unordered_map>

namespace icicle::desktop {
namespace {

struct WindowRecord {
  std::string id;
  SDL_Window* handle = nullptr;
  SDL_WindowID sdlId = 0;
  void* metalView = nullptr;
  SDL_Renderer* renderer = nullptr;
  SDL_Texture* frameTexture = nullptr;
  int texWidth = 0;
  int texHeight = 0;
  uint32_t texFormat = 0;
  std::string rendererName;
  uint64_t frameCount = 0;
  uint64_t uploadedFrames = 0;
};

DynLibHandle g_sdlLib = nullptr;
Sdl3Api g_sdl{};
bool g_sdlInitialized = false;
std::unordered_map<std::string, WindowRecord> g_windowsById;
std::unordered_map<SDL_WindowID, std::string> g_idBySdlId;
std::unordered_map<int, SDL_Cursor*> g_cursors;

std::string ptrToHex(const void* ptr) {
  if (!ptr) return "";
  char buf[32];
  std::snprintf(buf, sizeof(buf), "0x%llx", static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(ptr)));
  return std::string(buf);
}

std::string u64ToHex(uint64_t value) {
  if (value == 0) return "";
  char buf[32];
  std::snprintf(buf, sizeof(buf), "0x%llx", static_cast<unsigned long long>(value));
  return std::string(buf);
}

int translateModifiers(uint16_t mod) {
  int bits = 0;
  if (mod & (ICICLE_SDL_KMOD_LSHIFT | ICICLE_SDL_KMOD_RSHIFT)) bits |= 1;
  if (mod & (ICICLE_SDL_KMOD_LCTRL | ICICLE_SDL_KMOD_RCTRL)) bits |= 2;
  if (mod & (ICICLE_SDL_KMOD_LALT | ICICLE_SDL_KMOD_RALT)) bits |= 4;
  if (mod & (ICICLE_SDL_KMOD_LGUI | ICICLE_SDL_KMOD_RGUI)) bits |= 8;
  return bits;
}

int translateButton(uint8_t sdlButton) {
  // SDL: 1=left, 2=middle, 3=right, 4=X1, 5=X2 -> DOM/HostInput: 0=left, 1=middle, 2=right, 3=X1, 4=X2
  if (sdlButton == 1) return 0;
  if (sdlButton == 2) return 1;
  if (sdlButton == 3) return 2;
  if (sdlButton == 4) return 3;
  if (sdlButton == 5) return 4;
  return static_cast<int>(sdlButton);
}

int translateButtonMask(uint32_t sdlState) {
  // DOM MouseEvent.buttons bitmask: left=1, right=2, middle=4, X1=8, X2=16.
  int mask = 0;
  if (sdlState & (1u << 0)) mask |= 1;   // left
  if (sdlState & (1u << 2)) mask |= 2;   // right
  if (sdlState & (1u << 1)) mask |= 4;   // middle
  if (sdlState & (1u << 3)) mask |= 8;   // X1
  if (sdlState & (1u << 4)) mask |= 16;  // X2
  return mask;
}

int buttonMaskForSdlButton(uint8_t sdlButton) {
  if (sdlButton == 0 || sdlButton >= 32) return 0;
  if (sdlButton == 1) return 1;   // left
  if (sdlButton == 3) return 2;   // right
  if (sdlButton == 2) return 4;   // middle
  if (sdlButton == 4) return 8;   // X1
  if (sdlButton == 5) return 16;  // X2
  return static_cast<int>(1u << (sdlButton - 1u));
}

SDL_SystemCursor mapSystemCursor(const std::string& name) {
  if (name == "text") return ICICLE_SDL_SYSTEM_CURSOR_TEXT;
  if (name == "wait") return ICICLE_SDL_SYSTEM_CURSOR_WAIT;
  if (name == "crosshair") return ICICLE_SDL_SYSTEM_CURSOR_CROSSHAIR;
  if (name == "progress") return ICICLE_SDL_SYSTEM_CURSOR_PROGRESS;
  if (name == "nwse-resize") return ICICLE_SDL_SYSTEM_CURSOR_NWSE_RESIZE;
  if (name == "nesw-resize") return ICICLE_SDL_SYSTEM_CURSOR_NESW_RESIZE;
  if (name == "ew-resize" || name == "col-resize") return ICICLE_SDL_SYSTEM_CURSOR_EW_RESIZE;
  if (name == "ns-resize" || name == "row-resize") return ICICLE_SDL_SYSTEM_CURSOR_NS_RESIZE;
  if (name == "move" || name == "grab" || name == "grabbing") return ICICLE_SDL_SYSTEM_CURSOR_MOVE;
  if (name == "not-allowed") return ICICLE_SDL_SYSTEM_CURSOR_NOT_ALLOWED;
  if (name == "pointer") return ICICLE_SDL_SYSTEM_CURSOR_POINTER;
  return ICICLE_SDL_SYSTEM_CURSOR_DEFAULT;
}

WindowMetrics queryMetricsFor(SDL_Window* win) {
  WindowMetrics m{};
  if (!win) return m;
  g_sdl.GetWindowSize(win, &m.width, &m.height);
  g_sdl.GetWindowSizeInPixels(win, &m.pixelWidth, &m.pixelHeight);
  if (m.pixelWidth <= 0) m.pixelWidth = m.width;
  if (m.pixelHeight <= 0) m.pixelHeight = m.height;
  float scale = 1.0f;
  if (g_sdl.GetWindowPixelDensity) {
    float density = g_sdl.GetWindowPixelDensity(win);
    if (density > 0.0f) scale = density;
  }
  if (scale <= 1.0f && g_sdl.GetWindowDisplayScale) {
    float displayScale = g_sdl.GetWindowDisplayScale(win);
    if (displayScale > 0.0f) scale = displayScale;
  }
  m.scaleFactor = scale > 0.0f ? scale : 1.0f;
  return m;
}

NativeWindowHandle queryNativeHandle(SDL_Window* win, void** metalViewOut) {
  NativeWindowHandle h{};
  if (!win || !g_sdl.GetWindowProperties || !g_sdl.GetPointerProperty) {
    return h;
  }
  SDL_PropertiesID props = g_sdl.GetWindowProperties(win);
  if (props == 0) return h;

#if defined(_WIN32)
  void* hwnd = g_sdl.GetPointerProperty(props, "SDL.window.win32.hwnd", nullptr);
  if (hwnd) {
    h.kind = "win32";
    h.windowHandle = ptrToHex(hwnd);
    return h;
  }
#elif defined(__APPLE__)
  void* nsWindow = g_sdl.GetPointerProperty(props, "SDL.window.cocoa.window", nullptr);
  if (nsWindow) {
    h.kind = "cocoa";
    h.windowHandle = ptrToHex(nsWindow);
    if (g_sdl.Metal_CreateView && g_sdl.Metal_GetLayer) {
      void* view = g_sdl.Metal_CreateView(win);
      if (metalViewOut) *metalViewOut = view;
      if (view) {
        h.metalLayerHandle = ptrToHex(g_sdl.Metal_GetLayer(view));
      }
    }
    return h;
  }
#else
  (void)metalViewOut;
  void* wlDisplay = g_sdl.GetPointerProperty(props, "SDL.window.wayland.display", nullptr);
  void* wlSurface = g_sdl.GetPointerProperty(props, "SDL.window.wayland.surface", nullptr);
  if (wlDisplay && wlSurface) {
    h.kind = "wayland";
    h.displayHandle = ptrToHex(wlDisplay);
    h.windowHandle = ptrToHex(wlSurface);
    return h;
  }
  void* x11Display = g_sdl.GetPointerProperty(props, "SDL.window.x11.display", nullptr);
  int64_t x11Window = g_sdl.GetNumberProperty
      ? g_sdl.GetNumberProperty(props, "SDL.window.x11.window", 0)
      : 0;
  if (x11Display && x11Window != 0) {
    h.kind = "x11";
    h.displayHandle = ptrToHex(x11Display);
    h.windowHandle = u64ToHex(static_cast<uint64_t>(x11Window));
    return h;
  }
#endif
  const char* driver = std::getenv("SDL_VIDEODRIVER");
  if (driver && std::string(driver) == "dummy") {
    h.kind = "dummy";
  }
  return h;
}

std::string lookupWindowId(SDL_WindowID sdlId) {
  auto it = g_idBySdlId.find(sdlId);
  return it != g_idBySdlId.end() ? it->second : std::string("main");
}

}  // namespace

bool ensureSdl3Loaded(std::string& versionOut, std::string& errorOut) {
  if (!g_sdlLib) {
#if defined(_WIN32)
    const char* candidates[] = {"SDL3.dll"};
#elif defined(__APPLE__)
    const char* candidates[] = {"libSDL3.0.dylib", "libSDL3.dylib", "/opt/homebrew/lib/libSDL3.0.dylib"};
#else
    const char* candidates[] = {"libSDL3.so.0", "libSDL3.so"};
#endif
    for (const char* name : candidates) {
      g_sdlLib = openDynLib(name);
      if (g_sdlLib) break;
    }
    if (!g_sdlLib) {
      errorOut = "Failed to load SDL3 runtime library: " + lastDynLibError();
      return false;
    }

    g_sdl.Init = loadDynSym<decltype(g_sdl.Init)>(g_sdlLib, "SDL_Init");
    g_sdl.Quit = loadDynSym<decltype(g_sdl.Quit)>(g_sdlLib, "SDL_Quit");
    g_sdl.GetVersion = loadDynSym<decltype(g_sdl.GetVersion)>(g_sdlLib, "SDL_GetVersion");
    g_sdl.GetError = loadDynSym<decltype(g_sdl.GetError)>(g_sdlLib, "SDL_GetError");
    g_sdl.CreateWindow = loadDynSym<decltype(g_sdl.CreateWindow)>(g_sdlLib, "SDL_CreateWindow");
    g_sdl.DestroyWindow = loadDynSym<decltype(g_sdl.DestroyWindow)>(g_sdlLib, "SDL_DestroyWindow");
    g_sdl.GetWindowID = loadDynSym<decltype(g_sdl.GetWindowID)>(g_sdlLib, "SDL_GetWindowID");
    g_sdl.SetWindowTitle = loadDynSym<decltype(g_sdl.SetWindowTitle)>(g_sdlLib, "SDL_SetWindowTitle");
    g_sdl.GetWindowSize = loadDynSym<decltype(g_sdl.GetWindowSize)>(g_sdlLib, "SDL_GetWindowSize");
    g_sdl.GetWindowSizeInPixels =
        loadDynSym<decltype(g_sdl.GetWindowSizeInPixels)>(g_sdlLib, "SDL_GetWindowSizeInPixels");
    g_sdl.GetWindowDisplayScale =
        loadDynSym<decltype(g_sdl.GetWindowDisplayScale)>(g_sdlLib, "SDL_GetWindowDisplayScale");
    g_sdl.GetWindowPixelDensity =
        loadDynSym<decltype(g_sdl.GetWindowPixelDensity)>(g_sdlLib, "SDL_GetWindowPixelDensity");
    g_sdl.GetWindowProperties =
        loadDynSym<decltype(g_sdl.GetWindowProperties)>(g_sdlLib, "SDL_GetWindowProperties");
    g_sdl.GetPointerProperty =
        loadDynSym<decltype(g_sdl.GetPointerProperty)>(g_sdlLib, "SDL_GetPointerProperty");
    g_sdl.GetNumberProperty =
        loadDynSym<decltype(g_sdl.GetNumberProperty)>(g_sdlLib, "SDL_GetNumberProperty");
    g_sdl.PollEvent = loadDynSym<decltype(g_sdl.PollEvent)>(g_sdlLib, "SDL_PollEvent");
    g_sdl.StartTextInput = loadDynSym<decltype(g_sdl.StartTextInput)>(g_sdlLib, "SDL_StartTextInput");
    g_sdl.StopTextInput = loadDynSym<decltype(g_sdl.StopTextInput)>(g_sdlLib, "SDL_StopTextInput");
    g_sdl.SetTextInputArea =
        loadDynSym<decltype(g_sdl.SetTextInputArea)>(g_sdlLib, "SDL_SetTextInputArea");
    g_sdl.CreateSystemCursor =
        loadDynSym<decltype(g_sdl.CreateSystemCursor)>(g_sdlLib, "SDL_CreateSystemCursor");
    g_sdl.SetCursor = loadDynSym<decltype(g_sdl.SetCursor)>(g_sdlLib, "SDL_SetCursor");
    g_sdl.DestroyCursor = loadDynSym<decltype(g_sdl.DestroyCursor)>(g_sdlLib, "SDL_DestroyCursor");
    g_sdl.GetScancodeName = loadDynSym<decltype(g_sdl.GetScancodeName)>(g_sdlLib, "SDL_GetScancodeName");
    g_sdl.GetKeyName = loadDynSym<decltype(g_sdl.GetKeyName)>(g_sdlLib, "SDL_GetKeyName");
    g_sdl.Metal_CreateView = loadDynSym<decltype(g_sdl.Metal_CreateView)>(g_sdlLib, "SDL_Metal_CreateView");
    g_sdl.Metal_DestroyView = loadDynSym<decltype(g_sdl.Metal_DestroyView)>(g_sdlLib, "SDL_Metal_DestroyView");
    g_sdl.Metal_GetLayer = loadDynSym<decltype(g_sdl.Metal_GetLayer)>(g_sdlLib, "SDL_Metal_GetLayer");
    g_sdl.CreateRenderer = loadDynSym<decltype(g_sdl.CreateRenderer)>(g_sdlLib, "SDL_CreateRenderer");
    g_sdl.DestroyRenderer = loadDynSym<decltype(g_sdl.DestroyRenderer)>(g_sdlLib, "SDL_DestroyRenderer");
    g_sdl.GetRendererName = loadDynSym<decltype(g_sdl.GetRendererName)>(g_sdlLib, "SDL_GetRendererName");
    g_sdl.CreateTexture = loadDynSym<decltype(g_sdl.CreateTexture)>(g_sdlLib, "SDL_CreateTexture");
    g_sdl.DestroyTexture = loadDynSym<decltype(g_sdl.DestroyTexture)>(g_sdlLib, "SDL_DestroyTexture");
    g_sdl.UpdateTexture = loadDynSym<decltype(g_sdl.UpdateTexture)>(g_sdlLib, "SDL_UpdateTexture");
    g_sdl.RenderClear = loadDynSym<decltype(g_sdl.RenderClear)>(g_sdlLib, "SDL_RenderClear");
    g_sdl.RenderTexture = loadDynSym<decltype(g_sdl.RenderTexture)>(g_sdlLib, "SDL_RenderTexture");
    g_sdl.RenderPresent = loadDynSym<decltype(g_sdl.RenderPresent)>(g_sdlLib, "SDL_RenderPresent");

    if (!g_sdl.Init || !g_sdl.CreateWindow || !g_sdl.DestroyWindow || !g_sdl.PollEvent ||
        !g_sdl.GetVersion || !g_sdl.GetWindowSize || !g_sdl.GetWindowSizeInPixels) {
      errorOut = "SDL3 library is missing required core entry points";
      closeDynLib(g_sdlLib);
      g_sdlLib = nullptr;
      return false;
    }
  }

  int v = g_sdl.GetVersion();
  int major = v / 1000000;
  int minor = (v / 1000) % 1000;
  int micro = v % 1000;
  versionOut = std::to_string(major) + "." + std::to_string(minor) + "." + std::to_string(micro);
  return true;
}

bool createDesktopWindow(const WindowCreateOptions& opts, WindowInfo& out, std::string& errorOut) {
  std::string version;
  if (!ensureSdl3Loaded(version, errorOut)) return false;

  if (!g_sdlInitialized) {
    if (!g_sdl.Init(ICICLE_SDL_INIT_VIDEO)) {
      errorOut = std::string("SDL_Init failed: ") + (g_sdl.GetError ? g_sdl.GetError() : "unknown");
      return false;
    }
    g_sdlInitialized = true;
  }

  if (g_windowsById.count(opts.id) > 0) {
    errorOut = "Desktop window already exists: " + opts.id;
    return false;
  }

  SDL_WindowFlags baseFlags = 0;
  if (opts.resizable) baseFlags |= ICICLE_SDL_WINDOW_RESIZABLE;
  if (opts.highDpi) baseFlags |= ICICLE_SDL_WINDOW_HIGH_PIXEL_DENSITY;
  if (opts.hidden) baseFlags |= ICICLE_SDL_WINDOW_HIDDEN;

  SDL_WindowFlags flags = baseFlags;
  const char* driver = std::getenv("SDL_VIDEODRIVER");
  bool isDummy = driver && std::string(driver) == "dummy";
#if defined(__APPLE__)
  if (!isDummy) flags |= ICICLE_SDL_WINDOW_METAL;
#else
  if (opts.vulkan && !isDummy) flags |= ICICLE_SDL_WINDOW_VULKAN;
#endif

  int w = opts.width > 0 ? opts.width : 1280;
  int h = opts.height > 0 ? opts.height : 720;

  SDL_Window* win = g_sdl.CreateWindow(opts.title.c_str(), w, h, flags);
  if (!win && flags != baseFlags) {
    // Fallback without Vulkan/Metal surface flag (for headless or non-Vulkan video drivers).
    win = g_sdl.CreateWindow(opts.title.c_str(), w, h, baseFlags);
  }
  if (!win) {
    errorOut = std::string("SDL_CreateWindow failed: ") + (g_sdl.GetError ? g_sdl.GetError() : "unknown");
    return false;
  }

  SDL_WindowID sdlId = g_sdl.GetWindowID ? g_sdl.GetWindowID(win) : 1;
  WindowRecord rec{};
  rec.id = opts.id;
  rec.handle = win;
  rec.sdlId = sdlId;
  if (g_sdl.CreateRenderer) {
    rec.renderer = g_sdl.CreateRenderer(win, nullptr);
    if (!rec.renderer) {
      rec.renderer = g_sdl.CreateRenderer(win, "software");
    }
    if (rec.renderer && g_sdl.GetRendererName) {
      const char* rname = g_sdl.GetRendererName(rec.renderer);
      if (rname) rec.rendererName = rname;
    }
  }

  WindowMetrics metrics = queryMetricsFor(win);
  out.id = opts.id;
  out.sdlWindowId = sdlId;
  out.width = metrics.width;
  out.height = metrics.height;
  out.pixelWidth = metrics.pixelWidth;
  out.pixelHeight = metrics.pixelHeight;
  out.scaleFactor = metrics.scaleFactor;
  out.nativeHandle = queryNativeHandle(win, &rec.metalView);

  g_windowsById[opts.id] = rec;
  g_idBySdlId[sdlId] = opts.id;
  return true;
}

bool destroyDesktopWindow(const std::string& windowId) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end()) return false;
  if (it->second.frameTexture && g_sdl.DestroyTexture) {
    g_sdl.DestroyTexture(it->second.frameTexture);
    it->second.frameTexture = nullptr;
  }
  if (it->second.renderer && g_sdl.DestroyRenderer) {
    g_sdl.DestroyRenderer(it->second.renderer);
    it->second.renderer = nullptr;
  }
  if (it->second.metalView != nullptr && g_sdl.Metal_DestroyView) {
    g_sdl.Metal_DestroyView(it->second.metalView);
    it->second.metalView = nullptr;
  }
  if (it->second.handle && g_sdl.DestroyWindow) {
    g_sdl.DestroyWindow(it->second.handle);
  }
  g_idBySdlId.erase(it->second.sdlId);
  g_windowsById.erase(it);
  return true;
}

bool getDesktopWindowMetrics(const std::string& windowId, WindowMetrics& out, std::string& errorOut) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) {
    errorOut = "Unknown desktop window: " + windowId;
    return false;
  }
  out = queryMetricsFor(it->second.handle);
  return true;
}

PollEventsResult pollDesktopEvents() {
  PollEventsResult result{};
  if (!g_sdlInitialized || !g_sdl.PollEvent) return result;

  SDL_Event ev{};
  while (g_sdl.PollEvent(&ev)) {
    switch (ev.type) {
      case ICICLE_SDL_EVENT_QUIT:
        result.quit = true;
        break;
      case ICICLE_SDL_EVENT_WINDOW_CLOSE_REQUESTED:
        result.closeRequested.push_back(lookupWindowId(ev.window.windowID));
        break;
      case ICICLE_SDL_EVENT_WINDOW_RESIZED:
      case ICICLE_SDL_EVENT_WINDOW_PIXEL_SIZE_CHANGED: {
        std::string winId = lookupWindowId(ev.window.windowID);
        auto it = g_windowsById.find(winId);
        if (it != g_windowsById.end() && it->second.handle) {
          WindowMetrics m = queryMetricsFor(it->second.handle);
          result.resized.push_back(WindowResizeEvent{
              winId, m.width, m.height, m.pixelWidth, m.pixelHeight, m.scaleFactor});
        }
        break;
      }
      case ICICLE_SDL_EVENT_WINDOW_FOCUS_GAINED:
      case ICICLE_SDL_EVENT_WINDOW_FOCUS_LOST: {
        HostInputEventData e{};
        e.kind = "focus";
        e.window = lookupWindowId(ev.window.windowID);
        e.focused = (ev.type == ICICLE_SDL_EVENT_WINDOW_FOCUS_GAINED);
        result.events.push_back(std::move(e));
        break;
      }
      case ICICLE_SDL_EVENT_MOUSE_MOTION: {
        HostInputEventData e{};
        e.kind = "pointer";
        e.window = lookupWindowId(ev.motion.windowID);
        auto it = g_windowsById.find(e.window);
        const double sf = (it != g_windowsById.end() && it->second.handle)
                              ? queryMetricsFor(it->second.handle).scaleFactor
                              : 1.0;
        e.phase = "move";
        e.pointerId = 1;
        e.x = ev.motion.x * sf;
        e.y = ev.motion.y * sf;
        e.button = -1;
        e.buttons = translateButtonMask(ev.motion.state);
        e.modifiers = 0;
        result.events.push_back(std::move(e));
        break;
      }
      case ICICLE_SDL_EVENT_MOUSE_BUTTON_DOWN:
      case ICICLE_SDL_EVENT_MOUSE_BUTTON_UP: {
        HostInputEventData e{};
        e.kind = "pointer";
        e.window = lookupWindowId(ev.button.windowID);
        auto it = g_windowsById.find(e.window);
        const double sf = (it != g_windowsById.end() && it->second.handle)
                              ? queryMetricsFor(it->second.handle).scaleFactor
                              : 1.0;
        e.phase = (ev.type == ICICLE_SDL_EVENT_MOUSE_BUTTON_DOWN) ? "down" : "up";
        e.pointerId = 1;
        e.x = ev.button.x * sf;
        e.y = ev.button.y * sf;
        e.button = translateButton(ev.button.button);
        e.buttons = ev.button.down ? buttonMaskForSdlButton(ev.button.button) : 0;
        e.modifiers = 0;
        result.events.push_back(std::move(e));
        break;
      }
      case ICICLE_SDL_EVENT_MOUSE_WHEEL: {
        HostInputEventData e{};
        e.kind = "wheel";
        e.window = lookupWindowId(ev.wheel.windowID);
        auto it = g_windowsById.find(e.window);
        const double sf = (it != g_windowsById.end() && it->second.handle)
                              ? queryMetricsFor(it->second.handle).scaleFactor
                              : 1.0;
        e.x = ev.wheel.mouse_x * sf;
        e.y = ev.wheel.mouse_y * sf;
        e.dx = ev.wheel.x;
        e.dy = ev.wheel.y;
        e.modifiers = 0;
        result.events.push_back(std::move(e));
        break;
      }
      case ICICLE_SDL_EVENT_KEY_DOWN:
      case ICICLE_SDL_EVENT_KEY_UP: {
        HostInputEventData e{};
        e.kind = "key";
        e.window = lookupWindowId(ev.key.windowID);
        e.phase = (ev.type == ICICLE_SDL_EVENT_KEY_DOWN) ? "down" : "up";
        const char* scName = g_sdl.GetScancodeName ? g_sdl.GetScancodeName(ev.key.scancode) : nullptr;
        const char* keyName = g_sdl.GetKeyName ? g_sdl.GetKeyName(ev.key.key) : nullptr;
        e.code = scName ? std::string(scName) : ("Scancode" + std::to_string(ev.key.scancode));
        e.key = keyName ? std::string(keyName) : e.code;
        e.repeat = ev.key.repeat;
        e.modifiers = translateModifiers(ev.key.mod);
        result.events.push_back(std::move(e));
        break;
      }
      case ICICLE_SDL_EVENT_TEXT_INPUT: {
        HostInputEventData e{};
        e.kind = "text";
        e.window = lookupWindowId(ev.text.windowID);
        e.text = ev.text.text ? std::string(ev.text.text) : std::string();
        result.events.push_back(std::move(e));
        break;
      }
      case ICICLE_SDL_EVENT_TEXT_EDITING: {
        HostInputEventData e{};
        e.kind = "ime";
        e.window = lookupWindowId(ev.edit.windowID);
        e.phase = "update";
        e.text = ev.edit.text ? std::string(ev.edit.text) : std::string();
        e.hasCursor = true;
        e.cursor = ev.edit.start;
        result.events.push_back(std::move(e));
        break;
      }
      default:
        break;
    }
  }
  return result;
}

bool setDesktopImeState(const std::string& windowId, const ImeStateInput& state) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) return false;
  SDL_Window* win = it->second.handle;
  if (!state.active) {
    if (g_sdl.StopTextInput) g_sdl.StopTextInput(win);
    return true;
  }
  if (g_sdl.SetTextInputArea) {
    SDL_Rect rect{state.x, state.y, state.w, state.h};
    g_sdl.SetTextInputArea(win, &rect, state.cursor);
  }
  if (g_sdl.StartTextInput) {
    g_sdl.StartTextInput(win);
  }
  return true;
}

bool setDesktopCursor(const std::string& windowId, const std::string& cursorName) {
  if (g_windowsById.count(windowId) == 0) return false;
  if (!g_sdl.CreateSystemCursor || !g_sdl.SetCursor) return true;
  SDL_SystemCursor id = mapSystemCursor(cursorName);
  auto it = g_cursors.find(static_cast<int>(id));
  SDL_Cursor* cursor = nullptr;
  if (it != g_cursors.end()) {
    cursor = it->second;
  } else {
    cursor = g_sdl.CreateSystemCursor(id);
    if (cursor) g_cursors[static_cast<int>(id)] = cursor;
  }
  if (cursor) {
    g_sdl.SetCursor(cursor);
  }
  return true;
}

PresentResult presentDesktopFrame(
    const std::string& windowId,
    int width,
    int height,
    uint64_t /*frameIndex*/,
    const uint8_t* pixels,
    size_t byteLength,
    int bytesPerRow,
    bool isBgra) {
  auto it = g_windowsById.find(windowId);
  if (it == g_windowsById.end() || !it->second.handle) {
    return PresentResult{false, 0, false, 0, ""};
  }
  auto& rec = it->second;
  rec.frameCount += 1;

  bool uploaded = false;
  const bool validDims = width > 0 && height > 0 && width <= 16384 && height <= 16384 &&
                         bytesPerRow > 0 &&
                         static_cast<size_t>(bytesPerRow) >= static_cast<size_t>(width) * 4u &&
                         byteLength >= static_cast<size_t>(bytesPerRow) * static_cast<size_t>(height);
  if (pixels != nullptr && validDims && rec.renderer != nullptr && g_sdl.CreateTexture &&
      g_sdl.UpdateTexture && g_sdl.RenderTexture && g_sdl.RenderPresent) {
    uint32_t desiredFormat =
        isBgra ? ICICLE_SDL_PIXELFORMAT_BGRA32 : ICICLE_SDL_PIXELFORMAT_RGBA32;
    if (!rec.frameTexture || rec.texWidth != width || rec.texHeight != height ||
        rec.texFormat != desiredFormat) {
      if (rec.frameTexture && g_sdl.DestroyTexture) {
        g_sdl.DestroyTexture(rec.frameTexture);
        rec.frameTexture = nullptr;
      }
      rec.frameTexture = g_sdl.CreateTexture(
          rec.renderer, desiredFormat, ICICLE_SDL_TEXTUREACCESS_STREAMING, width, height);
      rec.texWidth = width;
      rec.texHeight = height;
      rec.texFormat = desiredFormat;
    }
    if (rec.frameTexture && g_sdl.UpdateTexture(rec.frameTexture, nullptr, pixels, bytesPerRow)) {
      if (g_sdl.RenderClear) g_sdl.RenderClear(rec.renderer);
      g_sdl.RenderTexture(rec.renderer, rec.frameTexture, nullptr, nullptr);
      g_sdl.RenderPresent(rec.renderer);
      rec.uploadedFrames += 1;
      uploaded = true;
    }
  }

  return PresentResult{true, rec.frameCount, uploaded, rec.uploadedFrames, rec.rendererName};
}

}  // namespace icicle::desktop
