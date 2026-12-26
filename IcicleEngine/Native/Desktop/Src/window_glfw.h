#pragma once

#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

namespace icicle::desktop {

struct WindowCreateOptions {
  std::string id = "main";
  std::string title = "Icicle Desktop";
  int width = 1280;
  int height = 720;
  bool decorated = true;
  bool hidden = false;
};

struct NativeWindowHandle {
  std::string kind = "unknown";
  std::string displayHandle;
  std::string windowHandle;
  std::string metalLayerHandle;
};

struct WindowInfo {
  std::string id;
  uint32_t windowId = 0;
  int width = 0;
  int height = 0;
  int pixelWidth = 0;
  int pixelHeight = 0;
  float scaleFactor = 1.0f;
  NativeWindowHandle nativeHandle;
};

struct WindowMetrics {
  int width = 0;
  int height = 0;
  int pixelWidth = 0;
  int pixelHeight = 0;
  float scaleFactor = 1.0f;
};

struct HostInputEventData {
  std::string kind;   // pointer | wheel | key | text | ime | focus
  std::string window;
  std::string phase;  // down | move | up | cancel | start | update | commit
  int pointerId = 0;
  double x = 0.0;
  double y = 0.0;
  double dx = 0.0;
  double dy = 0.0;
  bool hasDelta = false;  // pointer events carry dx/dy while the pointer is locked
  int button = 0;
  int buttons = 0;
  int modifiers = 0;
  int glfwKey = 0;  // GLFW_KEY_*; the managed host names the key
  int scancode = 0;
  bool repeat = false;
  std::string text;  // typed text, IME text, or the layout's name for a key
  bool hasCursor = false;
  int cursor = 0;
  bool focused = false;
};

struct WindowResizeEvent {
  std::string window;
  int width = 0;
  int height = 0;
  int pixelWidth = 0;
  int pixelHeight = 0;
  float scaleFactor = 1.0f;
};

struct DroppedFilesEvent {
  std::string window;
  std::vector<std::string> paths;
};

struct PollEventsResult {
  std::vector<HostInputEventData> events;
  std::vector<WindowResizeEvent> resized;
  std::vector<DroppedFilesEvent> droppedFiles;
  std::vector<std::string> closeRequested;
};

struct ImeStateInput {
  bool active = false;
  int x = 0;
  int y = 0;
  int w = 0;
  int h = 0;
  int cursor = 0;
};

bool ensureGlfwReady(
    bool preferHeadless, std::string& versionOut, std::string& platformOut, std::string& errorOut);
bool createDesktopWindow(const WindowCreateOptions& opts, WindowInfo& out, std::string& errorOut);
bool destroyDesktopWindow(const std::string& windowId);
bool getDesktopWindowMetrics(const std::string& windowId, WindowMetrics& out, std::string& errorOut);
bool setDesktopWindowSize(const std::string& windowId, int width, int height);
bool minimizeDesktopWindow(const std::string& windowId);
bool toggleMaximizeDesktopWindow(const std::string& windowId);
bool restoreDesktopWindow(const std::string& windowId);
bool setDesktopWindowFullscreen(const std::string& windowId, bool fullscreen);
struct WindowState {
  bool maximized = false;
  bool minimized = false;
  bool fullscreen = false;
  bool focused = false;
};
bool getDesktopWindowState(const std::string& windowId, WindowState& out);
bool startDesktopWindowDrag(const std::string& windowId, const std::string& mode);
std::string getDesktopClipboardText(const std::string& windowId);
bool setDesktopClipboardText(const std::string& windowId, const std::string& text);
PollEventsResult pollDesktopEvents();
/** Blocks until a window event arrives or timeoutSeconds elapses; the events are returned by the next pollDesktopEvents. */
void waitDesktopEvents(double timeoutSeconds);
/** Ends a blocked waitDesktopEvents early; safe from any thread. */
void wakeDesktopEvents();
bool setDesktopImeState(const std::string& windowId, const ImeStateInput& state);
bool setDesktopCursor(const std::string& windowId, const std::string& cursorName);
bool setDesktopPointerLock(const std::string& windowId, bool locked);
/** Writes connected standard gamepads into caller-provided buffers (up to maxSlots, 6 axes/slot). */
uint32_t pollDesktopGamepads(
    int32_t* outIds, uint32_t* outButtons, float* outAxes, uint32_t maxSlots);

}  // namespace icicle::desktop
