#pragma once

#include <cstdint>

namespace icicle::desktop {

struct SDL_Window;
struct SDL_Renderer;
struct SDL_Texture;
struct SDL_Cursor;
using SDL_WindowID = uint32_t;
using SDL_PropertiesID = uint32_t;
using SDL_WindowFlags = uint64_t;
using SDL_InitFlags = uint32_t;

struct SDL_Rect {
  int x;
  int y;
  int w;
  int h;
};

struct SDL_FRect {
  float x;
  float y;
  float w;
  float h;
};

// Little-endian byte-order RGBA32 (SDL_PIXELFORMAT_ABGR8888) and BGRA32 (SDL_PIXELFORMAT_ARGB8888).
constexpr uint32_t ICICLE_SDL_PIXELFORMAT_RGBA32 = 0x16762004u;
constexpr uint32_t ICICLE_SDL_PIXELFORMAT_BGRA32 = 0x16362004u;
constexpr int ICICLE_SDL_TEXTUREACCESS_STREAMING = 1;

constexpr SDL_InitFlags ICICLE_SDL_INIT_VIDEO = 0x00000020u;

constexpr SDL_WindowFlags ICICLE_SDL_WINDOW_HIDDEN = 0x0000000000000008ull;
constexpr SDL_WindowFlags ICICLE_SDL_WINDOW_RESIZABLE = 0x0000000000000020ull;
constexpr SDL_WindowFlags ICICLE_SDL_WINDOW_HIGH_PIXEL_DENSITY = 0x0000000000002000ull;
constexpr SDL_WindowFlags ICICLE_SDL_WINDOW_VULKAN = 0x0000000010000000ull;
constexpr SDL_WindowFlags ICICLE_SDL_WINDOW_METAL = 0x0000000020000000ull;

constexpr uint32_t ICICLE_SDL_EVENT_QUIT = 0x100u;
constexpr uint32_t ICICLE_SDL_EVENT_WINDOW_RESIZED = 0x206u;
constexpr uint32_t ICICLE_SDL_EVENT_WINDOW_PIXEL_SIZE_CHANGED = 0x207u;
constexpr uint32_t ICICLE_SDL_EVENT_WINDOW_FOCUS_GAINED = 0x20Eu;
constexpr uint32_t ICICLE_SDL_EVENT_WINDOW_FOCUS_LOST = 0x20Fu;
constexpr uint32_t ICICLE_SDL_EVENT_WINDOW_CLOSE_REQUESTED = 0x210u;

constexpr uint32_t ICICLE_SDL_EVENT_KEY_DOWN = 0x300u;
constexpr uint32_t ICICLE_SDL_EVENT_KEY_UP = 0x301u;
constexpr uint32_t ICICLE_SDL_EVENT_TEXT_EDITING = 0x302u;
constexpr uint32_t ICICLE_SDL_EVENT_TEXT_INPUT = 0x303u;

constexpr uint32_t ICICLE_SDL_EVENT_MOUSE_MOTION = 0x400u;
constexpr uint32_t ICICLE_SDL_EVENT_MOUSE_BUTTON_DOWN = 0x401u;
constexpr uint32_t ICICLE_SDL_EVENT_MOUSE_BUTTON_UP = 0x402u;
constexpr uint32_t ICICLE_SDL_EVENT_MOUSE_WHEEL = 0x403u;

constexpr uint16_t ICICLE_SDL_KMOD_LSHIFT = 0x0001u;
constexpr uint16_t ICICLE_SDL_KMOD_RSHIFT = 0x0002u;
constexpr uint16_t ICICLE_SDL_KMOD_LCTRL = 0x0040u;
constexpr uint16_t ICICLE_SDL_KMOD_RCTRL = 0x0080u;
constexpr uint16_t ICICLE_SDL_KMOD_LALT = 0x0100u;
constexpr uint16_t ICICLE_SDL_KMOD_RALT = 0x0200u;
constexpr uint16_t ICICLE_SDL_KMOD_LGUI = 0x0400u;
constexpr uint16_t ICICLE_SDL_KMOD_RGUI = 0x0800u;

enum SDL_SystemCursor : int32_t {
  ICICLE_SDL_SYSTEM_CURSOR_DEFAULT = 0,
  ICICLE_SDL_SYSTEM_CURSOR_TEXT = 1,
  ICICLE_SDL_SYSTEM_CURSOR_WAIT = 2,
  ICICLE_SDL_SYSTEM_CURSOR_CROSSHAIR = 3,
  ICICLE_SDL_SYSTEM_CURSOR_PROGRESS = 4,
  ICICLE_SDL_SYSTEM_CURSOR_NWSE_RESIZE = 5,
  ICICLE_SDL_SYSTEM_CURSOR_NESW_RESIZE = 6,
  ICICLE_SDL_SYSTEM_CURSOR_EW_RESIZE = 7,
  ICICLE_SDL_SYSTEM_CURSOR_NS_RESIZE = 8,
  ICICLE_SDL_SYSTEM_CURSOR_MOVE = 9,
  ICICLE_SDL_SYSTEM_CURSOR_NOT_ALLOWED = 10,
  ICICLE_SDL_SYSTEM_CURSOR_POINTER = 11,
};

struct SDL_CommonEvent {
  uint32_t type;
  uint32_t reserved;
  uint64_t timestamp;
};

struct SDL_WindowEvent {
  uint32_t type;
  uint32_t reserved;
  uint64_t timestamp;
  SDL_WindowID windowID;
  int32_t data1;
  int32_t data2;
};

struct SDL_KeyboardEvent {
  uint32_t type;
  uint32_t reserved;
  uint64_t timestamp;
  SDL_WindowID windowID;
  uint32_t which;
  uint32_t scancode;
  uint32_t key;
  uint16_t mod;
  uint16_t raw;
  bool down;
  bool repeat;
};

struct SDL_TextEditingEvent {
  uint32_t type;
  uint32_t reserved;
  uint64_t timestamp;
  SDL_WindowID windowID;
  const char* text;
  int32_t start;
  int32_t length;
};

struct SDL_TextInputEvent {
  uint32_t type;
  uint32_t reserved;
  uint64_t timestamp;
  SDL_WindowID windowID;
  const char* text;
};

struct SDL_MouseMotionEvent {
  uint32_t type;
  uint32_t reserved;
  uint64_t timestamp;
  SDL_WindowID windowID;
  uint32_t which;
  uint32_t state;
  float x;
  float y;
  float xrel;
  float yrel;
};

struct SDL_MouseButtonEvent {
  uint32_t type;
  uint32_t reserved;
  uint64_t timestamp;
  SDL_WindowID windowID;
  uint32_t which;
  uint8_t button;
  bool down;
  uint8_t clicks;
  uint8_t padding;
  float x;
  float y;
};

struct SDL_MouseWheelEvent {
  uint32_t type;
  uint32_t reserved;
  uint64_t timestamp;
  SDL_WindowID windowID;
  uint32_t which;
  float x;
  float y;
  uint32_t direction;
  float mouse_x;
  float mouse_y;
  int32_t integer_x;
  int32_t integer_y;
};

union SDL_Event {
  uint32_t type;
  SDL_CommonEvent common;
  SDL_WindowEvent window;
  SDL_KeyboardEvent key;
  SDL_TextEditingEvent edit;
  SDL_TextInputEvent text;
  SDL_MouseMotionEvent motion;
  SDL_MouseButtonEvent button;
  SDL_MouseWheelEvent wheel;
  uint8_t padding[128];
};

struct Sdl3Api {
  bool (*Init)(SDL_InitFlags flags) = nullptr;
  void (*Quit)() = nullptr;
  int (*GetVersion)() = nullptr;
  const char* (*GetError)() = nullptr;
  SDL_Window* (*CreateWindow)(const char* title, int w, int h, SDL_WindowFlags flags) = nullptr;
  void (*DestroyWindow)(SDL_Window* window) = nullptr;
  SDL_WindowID (*GetWindowID)(SDL_Window* window) = nullptr;
  bool (*SetWindowTitle)(SDL_Window* window, const char* title) = nullptr;
  bool (*GetWindowSize)(SDL_Window* window, int* w, int* h) = nullptr;
  bool (*GetWindowSizeInPixels)(SDL_Window* window, int* w, int* h) = nullptr;
  float (*GetWindowDisplayScale)(SDL_Window* window) = nullptr;
  float (*GetWindowPixelDensity)(SDL_Window* window) = nullptr;
  SDL_PropertiesID (*GetWindowProperties)(SDL_Window* window) = nullptr;
  void* (*GetPointerProperty)(SDL_PropertiesID props, const char* name, void* def) = nullptr;
  int64_t (*GetNumberProperty)(SDL_PropertiesID props, const char* name, int64_t def) = nullptr;
  bool (*PollEvent)(SDL_Event* event) = nullptr;
  bool (*StartTextInput)(SDL_Window* window) = nullptr;
  bool (*StopTextInput)(SDL_Window* window) = nullptr;
  bool (*SetTextInputArea)(SDL_Window* window, const SDL_Rect* rect, int cursor) = nullptr;
  SDL_Cursor* (*CreateSystemCursor)(SDL_SystemCursor id) = nullptr;
  bool (*SetCursor)(SDL_Cursor* cursor) = nullptr;
  void (*DestroyCursor)(SDL_Cursor* cursor) = nullptr;
  const char* (*GetScancodeName)(uint32_t scancode) = nullptr;
  const char* (*GetKeyName)(uint32_t key) = nullptr;
  void* (*Metal_CreateView)(SDL_Window* window) = nullptr;
  void (*Metal_DestroyView)(void* view) = nullptr;
  void* (*Metal_GetLayer)(void* view) = nullptr;
  SDL_Renderer* (*CreateRenderer)(SDL_Window* window, const char* name) = nullptr;
  void (*DestroyRenderer)(SDL_Renderer* renderer) = nullptr;
  const char* (*GetRendererName)(SDL_Renderer* renderer) = nullptr;
  SDL_Texture* (*CreateTexture)(SDL_Renderer* renderer, uint32_t format, int access, int w, int h) = nullptr;
  void (*DestroyTexture)(SDL_Texture* texture) = nullptr;
  bool (*UpdateTexture)(SDL_Texture* texture, const SDL_Rect* rect, const void* pixels, int pitch) = nullptr;
  bool (*RenderClear)(SDL_Renderer* renderer) = nullptr;
  bool (*RenderTexture)(SDL_Renderer* renderer, SDL_Texture* texture, const SDL_FRect* srcrect, const SDL_FRect* dstrect) = nullptr;
  bool (*RenderPresent)(SDL_Renderer* renderer) = nullptr;
};

}  // namespace icicle::desktop
