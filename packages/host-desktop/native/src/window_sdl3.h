#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace icicle::desktop {

struct WindowCreateOptions {
  std::string id = "main";
  std::string title = "Icicle Desktop";
  int width = 1280;
  int height = 720;
  bool resizable = true;
  bool highDpi = true;
  bool hidden = false;
  bool vulkan = true;
};

struct NativeWindowHandle {
  std::string kind = "unknown";
  std::string displayHandle;
  std::string windowHandle;
  std::string metalLayerHandle;
};

struct WindowInfo {
  std::string id;
  uint32_t sdlWindowId = 0;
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
  int button = 0;
  int buttons = 0;
  int modifiers = 0;
  std::string code;
  std::string key;
  bool repeat = false;
  std::string text;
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

struct PollEventsResult {
  std::vector<HostInputEventData> events;
  std::vector<WindowResizeEvent> resized;
  std::vector<std::string> closeRequested;
  bool quit = false;
};

struct ImeStateInput {
  bool active = false;
  int x = 0;
  int y = 0;
  int w = 0;
  int h = 0;
  int cursor = 0;
};

struct PresentResult {
  bool presented = false;
  uint64_t frameCount = 0;
  bool uploadedPixels = false;
  uint64_t uploadedFrames = 0;
  std::string rendererName;
};

bool ensureSdl3Loaded(std::string& versionOut, std::string& errorOut);
bool createDesktopWindow(const WindowCreateOptions& opts, WindowInfo& out, std::string& errorOut);
bool destroyDesktopWindow(const std::string& windowId);
bool getDesktopWindowMetrics(const std::string& windowId, WindowMetrics& out, std::string& errorOut);
PollEventsResult pollDesktopEvents();
bool setDesktopImeState(const std::string& windowId, const ImeStateInput& state);
bool setDesktopCursor(const std::string& windowId, const std::string& cursorName);
PresentResult presentDesktopFrame(
    const std::string& windowId,
    int width,
    int height,
    uint64_t frameIndex,
    const uint8_t* pixels = nullptr,
    size_t byteLength = 0,
    int bytesPerRow = 0,
    bool isBgra = false);

}  // namespace icicle::desktop
