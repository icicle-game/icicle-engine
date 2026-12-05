#include "audio_miniaudio.h"
#include "upscaler_common.h"
#include "vulkan_probe.h"
#include "window_glfw.h"

#include <clocale>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <exception>
#include <iomanip>
#include <limits>
#include <locale>
#include <sstream>
#include <string>

#if defined(_WIN32)
#define ICICLE_API __declspec(dllexport)
#else
#define ICICLE_API __attribute__((visibility("default")))
#endif

namespace {

using namespace icicle::desktop;

thread_local std::string g_jsonBuf;
thread_local std::string g_errBuf;
thread_local std::string g_reasonBuf;
thread_local PollEventsResult g_stashedPoll;
thread_local bool g_hasStashedPoll = false;

enum IcicleDesktopEventKind : uint8_t {
  ICICLE_EV_NONE = 0,
  ICICLE_EV_POINTER = 1,
  ICICLE_EV_WHEEL = 2,
  ICICLE_EV_KEY = 3,
  ICICLE_EV_TEXT = 4,
  ICICLE_EV_IME = 5,
  ICICLE_EV_FOCUS = 6,
  ICICLE_EV_RESIZE = 7,
  ICICLE_EV_DROP_PATH = 8,
  ICICLE_EV_CLOSE = 9,
};

struct IcicleWindowMetrics {
  int32_t width;
  int32_t height;
  int32_t pixelWidth;
  int32_t pixelHeight;
  float scaleFactor;
};
static_assert(sizeof(IcicleWindowMetrics) == 20);

struct IcicleUpscalerEval {
  uint64_t contextId;
  uint32_t renderWidth;
  uint32_t renderHeight;
  uint32_t displayWidth;
  uint32_t displayHeight;
  float jitterX;
  float jitterY;
  float motionScaleX;
  float motionScaleY;
  float deltaTimeMs;
  float preExposure;
  float exposureScale;
  int32_t resetHistory;
  float cameraNear;
  float cameraFar;
  float cameraFovY;
  float sharpness;
  uint64_t colorImage;
  uint64_t colorView;
  uint64_t depthImage;
  uint64_t depthView;
  uint64_t motionImage;
  uint64_t motionView;
  uint64_t reactiveImage;
  uint64_t reactiveView;
  uint64_t outputImage;
  uint64_t outputView;
};
static_assert(sizeof(IcicleUpscalerEval) == 152);

struct IcicleDesktopEvent {
  uint8_t kind;
  uint8_t phase;
  uint8_t flags;
  uint8_t reserved;
  int32_t pointerId;
  int32_t button;
  int32_t buttons;
  int32_t modifiers;
  int32_t windowOffset;
  int32_t windowLength;
  int32_t str1Offset;
  int32_t str1Length;
  int32_t str2Offset;
  int32_t str2Length;
  int32_t pad;
  double x;
  double y;
  double dx;
  double dy;
};
static_assert(sizeof(IcicleDesktopEvent) == 80);

uint8_t encodeInputKind(const std::string& kind) {
  if (kind == "pointer") return ICICLE_EV_POINTER;
  if (kind == "wheel") return ICICLE_EV_WHEEL;
  if (kind == "key") return ICICLE_EV_KEY;
  if (kind == "text") return ICICLE_EV_TEXT;
  if (kind == "ime") return ICICLE_EV_IME;
  if (kind == "focus") return ICICLE_EV_FOCUS;
  return ICICLE_EV_NONE;
}

uint8_t encodePointerPhase(const std::string& phase) {
  if (phase == "down") return 1;
  if (phase == "up") return 2;
  if (phase == "cancel") return 3;
  return 0;
}

uint8_t encodeImePhase(const std::string& phase) {
  if (phase == "start") return 0;
  if (phase == "update") return 1;
  if (phase == "commit") return 2;
  return 3;
}

void appendUtf8(const std::string& s, uint8_t* outBuf, int32_t& cursor, int32_t& off, int32_t& len) {
  const auto n = static_cast<int32_t>(s.size());
  off = cursor;
  len = n;
  if (n > 0) {
    std::memcpy(outBuf + cursor, s.data(), static_cast<size_t>(n));
    cursor += n;
  }
}

void setErrNoexcept(const char* msg) noexcept {
  try {
    g_errBuf = msg ? msg : "Unexpected native exception.";
  } catch (...) {
  }
}

void setReasonNoexcept(const char* msg) noexcept {
  try {
    g_reasonBuf = msg ? msg : "Unexpected native exception.";
  } catch (...) {
  }
}

const char* retJson(std::string s) {
  g_jsonBuf = std::move(s);
  return g_jsonBuf.c_str();
}

void setErr(const std::string& e) {
  g_errBuf = e;
}

std::string jsonEscape(const std::string& s) {
  std::string out;
  out.reserve(s.size() + 2);
  out.push_back('"');
  for (unsigned char c : s) {
    switch (c) {
      case '"': out += "\\\""; break;
      case '\\': out += "\\\\"; break;
      case '\b': out += "\\b"; break;
      case '\f': out += "\\f"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      default:
        if (c < 0x20) {
          char buf[8];
          std::snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned>(c));
          out += buf;
        } else {
          out.push_back(static_cast<char>(c));
        }
        break;
    }
  }
  out.push_back('"');
  return out;
}

std::string jsonDouble(double v) {
  if (!std::isfinite(v)) return "0";
  std::ostringstream os;
  os.imbue(std::locale::classic());
  os << std::setprecision(15) << v;
  return os.str();
}

const char* platformName() {
#if defined(_WIN32)
  return "win32";
#elif defined(__APPLE__)
  return "darwin";
#else
  return "linux";
#endif
}

const char* archName() {
#if defined(__aarch64__) || defined(_M_ARM64)
  return "arm64";
#elif defined(__x86_64__) || defined(_M_X64)
  return "x64";
#else
  return "unknown";
#endif
}

std::string safeStr(const char* p, const char* fallback = "") {
  return p ? std::string(p) : std::string(fallback);
}

bool isAllowedEnvName(const char* name) {
  if (!name || name[0] == '\0' || std::strchr(name, '=') != nullptr) return false;
  static constexpr const char* kAllowed[] = {
      "ICICLE_GLFW_PLATFORM",
      "ICICLE_FSR_DLL",
      "ICICLE_FSR3_SO",
      "ICICLE_FSR3_DLL",
      "ICICLE_FSR3_SHA256",
      "ICICLE_FSR4_SO",
      "ICICLE_FSR4_DLL",
      "ICICLE_FSR4_SHA256",
      "ICICLE_DLSS_SO",
      "ICICLE_DLSS_DLL",
      "ICICLE_DLSS_SHA256",
      "ICICLE_XESS_DLL",
      "ICICLE_XESS_SHA256",
      "ICICLE_DIRECTSR_DLL",
      "ICICLE_DIRECTSR_SHA256",
  };
  for (const char* allowed : kAllowed) {
    if (std::strcmp(name, allowed) == 0) return true;
  }
  return false;
}

}  // namespace

extern "C" {

ICICLE_API void icicle_desktop_set_env(const char* name, const char* value) {
  try {
    if (!isAllowedEnvName(name)) {
      setErr("Rejected disallowed environment variable name.");
      return;
    }
#if defined(_WIN32)
    _putenv_s(name, value ? value : "");
#else
    if (!value) {
      unsetenv(name);
    } else {
      setenv(name, value, 1);
    }
#endif
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
  }
}

ICICLE_API const char* icicle_desktop_last_error() {
  try {
    return g_errBuf.c_str();
  } catch (...) {
    return "";
  }
}

ICICLE_API const char* icicle_desktop_last_reason() {
  try {
    return g_reasonBuf.c_str();
  } catch (...) {
    return "";
  }
}

ICICLE_API const char* icicle_desktop_get_version() {
  try {
    std::string glfwVer;
    std::string glfwPlat;
    std::string glfwErr;
    bool glfwOk = ensureGlfwReady(true, glfwVer, glfwPlat, glfwErr);
    const char* ctype = std::setlocale(LC_CTYPE, nullptr);

    std::ostringstream os;
    os.imbue(std::locale::classic());
    os << "{"
       << "\"addonVersion\":\"0.3.0\","
       << "\"ffiAbiVersion\":1,"
       << "\"platform\":" << jsonEscape(platformName()) << ","
       << "\"arch\":" << jsonEscape(archName()) << ","
       << "\"glfwLoaded\":" << (glfwOk ? "true" : "false") << ","
       << "\"glfwVersion\":" << jsonEscape(glfwOk ? glfwVer : "") << ","
       << "\"glfwPlatform\":" << jsonEscape(glfwOk ? glfwPlat : "") << ","
       << "\"textLocale\":" << jsonEscape(ctype ? ctype : "")
       << "}";
    return retJson(os.str());
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return nullptr;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return nullptr;
  }
}

ICICLE_API const char* icicle_desktop_probe_vulkan() {
  try {
    VulkanProbeReport report = probeVulkanDevices();
    std::ostringstream os;
    os.imbue(std::locale::classic());
    os << "{"
       << "\"available\":" << (report.available ? "true" : "false") << ","
       << "\"loaderPath\":" << jsonEscape(report.loaderPath) << ","
       << "\"error\":" << jsonEscape(report.error) << ","
       << "\"devices\":[";
    for (size_t i = 0; i < report.devices.size(); ++i) {
      if (i > 0) os << ",";
      const auto& d = report.devices[i];
      os << "{"
         << "\"index\":" << d.index << ","
         << "\"vendorId\":" << d.vendorId << ","
         << "\"deviceId\":" << d.deviceId << ","
         << "\"deviceName\":" << jsonEscape(d.deviceName) << ","
         << "\"deviceType\":" << jsonEscape(d.deviceType) << ","
         << "\"apiVersion\":" << jsonEscape(d.apiVersion) << ","
         << "\"apiVersionRaw\":" << d.apiVersionRaw << ","
         << "\"driverName\":" << jsonEscape(d.driverName) << ","
         << "\"driverInfo\":" << jsonEscape(d.driverInfo) << ","
         << "\"extensionCount\":" << d.extensionCount << ","
         << "\"cooperativeMatrix\":" << (d.cooperativeMatrix ? "true" : "false") << ","
         << "\"cooperativeMatrixConfigs\":[";
      for (size_t j = 0; j < d.cooperativeMatrixConfigs.size(); ++j) {
        if (j > 0) os << ",";
        const auto& c = d.cooperativeMatrixConfigs[j];
        os << "{"
           << "\"m\":" << c.m << ","
           << "\"n\":" << c.n << ","
           << "\"k\":" << c.k << ","
           << "\"aType\":" << jsonEscape(c.aType) << ","
           << "\"bType\":" << jsonEscape(c.bType) << ","
           << "\"cType\":" << jsonEscape(c.cType) << ","
           << "\"resultType\":" << jsonEscape(c.resultType) << ","
           << "\"scope\":" << jsonEscape(c.scope)
           << "}";
      }
      os << "],"
         << "\"dp4a\":" << (d.dp4a ? "true" : "false") << ","
         << "\"externalMemoryFd\":" << (d.externalMemoryFd ? "true" : "false") << ","
         << "\"externalMemoryDmaBuf\":" << (d.externalMemoryDmaBuf ? "true" : "false") << ","
         << "\"externalSemaphoreFd\":" << (d.externalSemaphoreFd ? "true" : "false") << ","
         << "\"nvxBinaryImport\":" << (d.nvxBinaryImport ? "true" : "false") << ","
         << "\"mutableDescriptorType\":" << (d.mutableDescriptorType ? "true" : "false") << ","
         << "\"shaderFloat16Int8\":" << (d.shaderFloat16Int8 ? "true" : "false")
         << "}";
    }
    os << "]}";
    return retJson(os.str());
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return nullptr;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return nullptr;
  }
}

ICICLE_API const char* icicle_desktop_probe_upscalers() {
  try {
    UpscalerProbeReport report = probeAllUpscalers();
    std::ostringstream os;
    os.imbue(std::locale::classic());
    os << "{"
       << "\"platform\":" << jsonEscape(report.platform) << ","
       << "\"preferredNative\":"
       << (report.preferredNative.empty() ? "null" : jsonEscape(report.preferredNative)) << ","
       << "\"backends\":[";
    for (size_t i = 0; i < report.backends.size(); ++i) {
      if (i > 0) os << ",";
      const auto& b = report.backends[i];
      os << "{"
         << "\"kind\":" << jsonEscape(b.kind) << ","
         << "\"displayName\":" << jsonEscape(b.displayName) << ","
         << "\"available\":" << (b.available ? "true" : "false") << ","
         << "\"reason\":" << jsonEscape(b.reason) << ","
         << "\"libraryName\":" << jsonEscape(b.libraryName) << ","
         << "\"libraryPath\":" << jsonEscape(b.libraryPath) << ","
         << "\"hardwareMatch\":" << (b.hardwareMatch ? "true" : "false") << ","
         << "\"jitterSign\":" << b.jitterSign << ","
         << "\"mipBiasOffset\":" << jsonDouble(b.mipBiasOffset) << ","
         << "\"mvScaleMode\":" << jsonEscape(b.mvScaleMode) << ","
         << "\"temporal\":" << (b.temporal ? "true" : "false") << ","
         << "\"supportsDynamicResolution\":" << (b.supportsDynamicResolution ? "true" : "false") << ","
         << "\"supportsReactiveMask\":" << (b.supportsReactiveMask ? "true" : "false") << ","
         << "\"supportsExposureTexture\":" << (b.supportsExposureTexture ? "true" : "false") << ","
         << "\"supportsAutoExposure\":" << (b.supportsAutoExposure ? "true" : "false") << ","
         << "\"supportsSharpness\":" << (b.supportsSharpness ? "true" : "false") << ","
         << "\"preservesAlpha\":" << (b.preservesAlpha ? "true" : "false") << ","
         << "\"requiresCameraParams\":" << (b.requiresCameraParams ? "true" : "false") << ","
         << "\"hardwareDetails\":" << jsonEscape(b.hardwareDetails)
         << "}";
    }
    os << "]}";
    return retJson(os.str());
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return nullptr;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return nullptr;
  }
}

ICICLE_API const char* icicle_desktop_create_window(
    const char* id,
    const char* title,
    int32_t width,
    int32_t height,
    int32_t decorated,
    int32_t hidden) {
  try {
    WindowCreateOptions opts{};
    opts.id = safeStr(id, "main");
    opts.title = safeStr(title, "Icicle Desktop");
    if (width > 0) opts.width = width;
    if (height > 0) opts.height = height;
    opts.decorated = decorated != 0;
    opts.hidden = hidden != 0;

    WindowInfo created{};
    std::string err;
    if (!createDesktopWindow(opts, created, err)) {
      setErr(err);
      return nullptr;
    }
    std::ostringstream os;
    os.imbue(std::locale::classic());
    os << "{"
       << "\"id\":" << jsonEscape(created.id) << ","
       << "\"windowId\":" << created.windowId << ","
       << "\"width\":" << created.width << ","
       << "\"height\":" << created.height << ","
       << "\"pixelWidth\":" << created.pixelWidth << ","
       << "\"pixelHeight\":" << created.pixelHeight << ","
       << "\"scaleFactor\":" << jsonDouble(created.scaleFactor) << ","
       << "\"nativeHandle\":{"
       << "\"kind\":" << jsonEscape(created.nativeHandle.kind) << ","
       << "\"displayHandle\":" << jsonEscape(created.nativeHandle.displayHandle) << ","
       << "\"windowHandle\":" << jsonEscape(created.nativeHandle.windowHandle) << ","
       << "\"metalLayerHandle\":" << jsonEscape(created.nativeHandle.metalLayerHandle)
       << "}}";
    return retJson(os.str());
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return nullptr;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return nullptr;
  }
}

ICICLE_API int32_t icicle_desktop_destroy_window(const char* windowId) {
  try {
    return destroyDesktopWindow(safeStr(windowId, "main")) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_get_window_metrics_bin(
    const char* windowId, IcicleWindowMetrics* outMetrics) {
  try {
    if (!outMetrics) {
      setErr("Null outMetrics pointer.");
      return 0;
    }
    WindowMetrics m{};
    std::string err;
    if (!getDesktopWindowMetrics(safeStr(windowId, "main"), m, err)) {
      setErr(err);
      return 0;
    }
    outMetrics->width = m.width;
    outMetrics->height = m.height;
    outMetrics->pixelWidth = m.pixelWidth;
    outMetrics->pixelHeight = m.pixelHeight;
    outMetrics->scaleFactor = m.scaleFactor;
    return 1;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_set_window_size(
    const char* windowId, int32_t width, int32_t height) {
  try {
    return setDesktopWindowSize(safeStr(windowId, "main"), width, height) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_minimize_window(const char* windowId) {
  try {
    return minimizeDesktopWindow(safeStr(windowId, "main")) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_toggle_maximize_window(const char* windowId) {
  try {
    return toggleMaximizeDesktopWindow(safeStr(windowId, "main")) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_restore_window(const char* windowId) {
  try {
    return restoreDesktopWindow(safeStr(windowId, "main")) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_set_window_fullscreen(const char* windowId, int32_t fullscreen) {
  try {
    return setDesktopWindowFullscreen(safeStr(windowId, "main"), fullscreen != 0) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API const char* icicle_desktop_get_window_state(const char* windowId) {
  try {
    std::string id = safeStr(windowId, "main");
    WindowState st{};
    if (!getDesktopWindowState(id, st)) {
      setErr("Unknown window id: " + id);
      return nullptr;
    }
    std::ostringstream os;
    os.imbue(std::locale::classic());
    os << "{"
       << "\"maximized\":" << (st.maximized ? "true" : "false") << ","
       << "\"minimized\":" << (st.minimized ? "true" : "false") << ","
       << "\"fullscreen\":" << (st.fullscreen ? "true" : "false") << ","
       << "\"focused\":" << (st.focused ? "true" : "false")
       << "}";
    return retJson(os.str());
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return nullptr;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return nullptr;
  }
}

ICICLE_API int32_t icicle_desktop_start_window_drag(const char* windowId, const char* mode) {
  try {
    return startDesktopWindowDrag(safeStr(windowId, "main"), safeStr(mode, "move")) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API const char* icicle_desktop_get_clipboard_text(const char* windowId) {
  try {
    return retJson(getDesktopClipboardText(safeStr(windowId, "main")));
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return "";
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return "";
  }
}

ICICLE_API int32_t icicle_desktop_set_clipboard_text(const char* windowId, const char* text) {
  try {
    return setDesktopClipboardText(safeStr(windowId, "main"), safeStr(text)) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_poll_events_bin(
    IcicleDesktopEvent* outBuf,
    int32_t capacity,
    uint8_t* outTextBuf,
    int32_t textCapacity,
    int32_t* outTextLen,
    int32_t* outTotalEvents) {
  try {
    PollEventsResult res{};
    if (g_hasStashedPoll) {
      res = std::move(g_stashedPoll);
      g_stashedPoll = PollEventsResult{};
      g_hasStashedPoll = false;
    } else {
      res = pollDesktopEvents();
    }

    if (res.events.empty() && res.resized.empty() && res.droppedFiles.empty() && res.closeRequested.empty()) {
      if (outTextLen) *outTextLen = 0;
      if (outTotalEvents) *outTotalEvents = 0;
      return 0;
    }

    size_t totalEvents = 0;
    size_t totalText = 0;
    for (const auto& e : res.events) {
      const uint8_t kind = encodeInputKind(e.kind);
      if (kind == ICICLE_EV_NONE) continue;
      ++totalEvents;
      totalText += e.window.size();
      if (kind == ICICLE_EV_KEY) {
        totalText += e.code.size() + e.key.size();
      } else if (kind == ICICLE_EV_TEXT || kind == ICICLE_EV_IME) {
        totalText += e.text.size();
      }
    }
    for (const auto& r : res.resized) {
      ++totalEvents;
      totalText += r.window.size();
    }
    for (const auto& d : res.droppedFiles) {
      if (d.paths.empty()) {
        ++totalEvents;
        totalText += d.window.size();
      } else {
        for (const auto& p : d.paths) {
          ++totalEvents;
          totalText += d.window.size() + p.size();
        }
      }
    }
    for (const auto& w : res.closeRequested) {
      ++totalEvents;
      totalText += w.size();
    }

    if (totalEvents > static_cast<size_t>(std::numeric_limits<int32_t>::max()) ||
        totalText > static_cast<size_t>(std::numeric_limits<int32_t>::max())) {
      return -2;
    }
    const auto needEvents = static_cast<int32_t>(totalEvents);
    const auto needText = static_cast<int32_t>(totalText);
    if (outTotalEvents) *outTotalEvents = needEvents;
    if (outTextLen) *outTextLen = needText;
    if (needEvents == 0) return 0;

    if (!outBuf || capacity < needEvents || (needText > 0 && (!outTextBuf || textCapacity < needText))) {
      g_stashedPoll = std::move(res);
      g_hasStashedPoll = true;
      return -1;
    }

    int32_t evPos = 0;
    int32_t txtPos = 0;

    for (const auto& e : res.events) {
      const uint8_t kind = encodeInputKind(e.kind);
      if (kind == ICICLE_EV_NONE) continue;
      IcicleDesktopEvent rec{};
      rec.kind = kind;
      appendUtf8(e.window, outTextBuf, txtPos, rec.windowOffset, rec.windowLength);
      switch (kind) {
        case ICICLE_EV_POINTER:
          rec.phase = encodePointerPhase(e.phase);
          rec.flags = e.hasDelta ? 1 : 0;
          rec.pointerId = e.pointerId;
          rec.button = e.button;
          rec.buttons = e.buttons;
          rec.modifiers = e.modifiers;
          rec.x = e.x;
          rec.y = e.y;
          rec.dx = e.dx;
          rec.dy = e.dy;
          break;
        case ICICLE_EV_WHEEL:
          rec.modifiers = e.modifiers;
          rec.x = e.x;
          rec.y = e.y;
          rec.dx = e.dx;
          rec.dy = e.dy;
          break;
        case ICICLE_EV_KEY:
          rec.phase = (e.phase == "up") ? 1 : 0;
          rec.flags = e.repeat ? 1 : 0;
          rec.modifiers = e.modifiers;
          appendUtf8(e.code, outTextBuf, txtPos, rec.str1Offset, rec.str1Length);
          appendUtf8(e.key, outTextBuf, txtPos, rec.str2Offset, rec.str2Length);
          break;
        case ICICLE_EV_TEXT:
          appendUtf8(e.text, outTextBuf, txtPos, rec.str1Offset, rec.str1Length);
          break;
        case ICICLE_EV_IME:
          rec.phase = encodeImePhase(e.phase);
          rec.flags = e.hasCursor ? 2 : 0;
          rec.pointerId = e.cursor;
          appendUtf8(e.text, outTextBuf, txtPos, rec.str1Offset, rec.str1Length);
          break;
        case ICICLE_EV_FOCUS:
          rec.flags = e.focused ? 1 : 0;
          break;
        default:
          break;
      }
      outBuf[evPos++] = rec;
    }

    for (const auto& r : res.resized) {
      IcicleDesktopEvent rec{};
      rec.kind = ICICLE_EV_RESIZE;
      appendUtf8(r.window, outTextBuf, txtPos, rec.windowOffset, rec.windowLength);
      rec.pointerId = r.width;
      rec.button = r.height;
      rec.buttons = r.pixelWidth;
      rec.modifiers = r.pixelHeight;
      rec.x = r.scaleFactor;
      outBuf[evPos++] = rec;
    }

    for (size_t g = 0; g < res.droppedFiles.size(); ++g) {
      const auto& d = res.droppedFiles[g];
      if (d.paths.empty()) {
        IcicleDesktopEvent rec{};
        rec.kind = ICICLE_EV_DROP_PATH;
        rec.flags = 1; // empty path group sentinel
        rec.pointerId = static_cast<int32_t>(g);
        appendUtf8(d.window, outTextBuf, txtPos, rec.windowOffset, rec.windowLength);
        outBuf[evPos++] = rec;
      } else {
        for (const auto& p : d.paths) {
          IcicleDesktopEvent rec{};
          rec.kind = ICICLE_EV_DROP_PATH;
          rec.pointerId = static_cast<int32_t>(g);
          appendUtf8(d.window, outTextBuf, txtPos, rec.windowOffset, rec.windowLength);
          appendUtf8(p, outTextBuf, txtPos, rec.str1Offset, rec.str1Length);
          outBuf[evPos++] = rec;
        }
      }
    }

    for (const auto& w : res.closeRequested) {
      IcicleDesktopEvent rec{};
      rec.kind = ICICLE_EV_CLOSE;
      appendUtf8(w, outTextBuf, txtPos, rec.windowOffset, rec.windowLength);
      outBuf[evPos++] = rec;
    }

    if (outTextLen) *outTextLen = txtPos;
    return evPos;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return -2;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return -2;
  }
}

ICICLE_API int32_t icicle_desktop_set_ime_state(
    const char* windowId,
    int32_t active,
    int32_t x,
    int32_t y,
    int32_t w,
    int32_t h,
    int32_t cursor) {
  try {
    ImeStateInput state{};
    state.active = active != 0;
    state.x = x;
    state.y = y;
    state.w = w;
    state.h = h;
    state.cursor = cursor;
    return setDesktopImeState(safeStr(windowId, "main"), state) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_set_cursor(const char* windowId, const char* cursor) {
  try {
    return setDesktopCursor(safeStr(windowId, "main"), safeStr(cursor, "default")) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_set_pointer_lock(const char* windowId, int32_t locked) {
  try {
    return setDesktopPointerLock(safeStr(windowId, "main"), locked != 0) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API uint64_t icicle_desktop_create_upscaler_context(
    const char* kind,
    uint32_t renderWidth,
    uint32_t renderHeight,
    uint32_t displayWidth,
    uint32_t displayHeight,
    const char* quality,
    int32_t hdr,
    int32_t depthInverted,
    uint64_t vkInstance,
    uint64_t vkPhysicalDevice,
    uint64_t vkDevice,
    uint64_t vkQueue,
    uint32_t vkQueueFamilyIndex,
    uint64_t vkGetInstanceProcAddr,
    uint64_t vkGetDeviceProcAddr) {
  try {
    UpscalerCreateParams params{};
    params.kind = safeStr(kind);
    params.renderWidth = renderWidth;
    params.renderHeight = renderHeight;
    params.displayWidth = displayWidth;
    params.displayHeight = displayHeight;
    params.quality = safeStr(quality, "quality");
    params.hdr = hdr != 0;
    params.depthInverted = depthInverted != 0;
    params.vulkan.instance = vkInstance;
    params.vulkan.physicalDevice = vkPhysicalDevice;
    params.vulkan.device = vkDevice;
    params.vulkan.queue = vkQueue;
    params.vulkan.queueFamilyIndex = vkQueueFamilyIndex;
    params.vulkan.getInstanceProcAddr = vkGetInstanceProcAddr;
    params.vulkan.getDeviceProcAddr = vkGetDeviceProcAddr;

    std::string err;
    uint64_t id = createNativeUpscalerContext(params, err);
    if (id == 0) {
      setErr(err);
    }
    return id;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_evaluate_upscaler_bin(const IcicleUpscalerEval* desc) {
  try {
    if (!desc) {
      g_reasonBuf = "Null upscaler evaluation descriptor.";
      return -1;
    }
    const auto& d = *desc;
    UpscalerEvaluateParams params{};
    params.renderWidth = d.renderWidth;
    params.renderHeight = d.renderHeight;
    params.displayWidth = d.displayWidth;
    params.displayHeight = d.displayHeight;
    params.jitterX = d.jitterX;
    params.jitterY = d.jitterY;
    params.motionScaleX = d.motionScaleX;
    params.motionScaleY = d.motionScaleY;
    params.deltaTimeMs = d.deltaTimeMs;
    params.preExposure = d.preExposure;
    params.exposureScale = d.exposureScale;
    params.resetHistory = d.resetHistory != 0;
    params.cameraNear = d.cameraNear;
    params.cameraFar = d.cameraFar;
    params.cameraFovY = d.cameraFovY;
    params.sharpness = d.sharpness;
    params.vulkan.colorImage = d.colorImage;
    params.vulkan.colorView = d.colorView;
    params.vulkan.depthImage = d.depthImage;
    params.vulkan.depthView = d.depthView;
    params.vulkan.motionImage = d.motionImage;
    params.vulkan.motionView = d.motionView;
    params.vulkan.reactiveImage = d.reactiveImage;
    params.vulkan.reactiveView = d.reactiveView;
    params.vulkan.outputImage = d.outputImage;
    params.vulkan.outputView = d.outputView;

    auto res = evaluateNativeUpscalerContext(d.contextId, params);
    g_reasonBuf = res.reason;
    if (!res.ok) return -1;
    return res.executed ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    setReasonNoexcept(ex.what());
    return -1;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    setReasonNoexcept("Unexpected native exception.");
    return -1;
  }
}

ICICLE_API int32_t icicle_desktop_destroy_upscaler_context(uint64_t contextId) {
  try {
    return destroyNativeUpscalerContext(contextId) ? 1 : 0;
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API uint64_t icicle_desktop_audio_create(int32_t headlessNull) {
  try {
    return createNativeAudioEngine(headlessNull);
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API void icicle_desktop_audio_destroy(uint64_t handle) {
  try {
    destroyNativeAudioEngine(handle);
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
  }
}

ICICLE_API int32_t icicle_desktop_audio_get_state(uint64_t handle) {
  try {
    return nativeAudioGetState(handle);
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API uint32_t icicle_desktop_audio_get_sample_rate(uint64_t handle) {
  try {
    return nativeAudioGetSampleRate(handle);
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API int32_t icicle_desktop_audio_load_clip(
    uint64_t handle, uint32_t clipId, const uint8_t* data, uint32_t size) {
  try {
    return nativeAudioLoadClip(handle, clipId, data, static_cast<size_t>(size));
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API void icicle_desktop_audio_unload_clip(uint64_t handle, uint32_t clipId) {
  try {
    nativeAudioUnloadClip(handle, clipId);
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
  }
}

ICICLE_API int32_t icicle_desktop_audio_play_voice(
    uint64_t handle,
    uint32_t voiceId,
    uint32_t clipId,
    float gain,
    float pitch,
    int32_t loop,
    float offsetSeconds,
    int32_t spatial,
    float posX,
    float posY,
    float posZ,
    float refDistance,
    float maxDistance,
    float rolloff) {
  try {
    NativeAudioVoiceParams p{
        clipId, gain, pitch, loop, offsetSeconds, spatial,
        posX, posY, posZ, refDistance, maxDistance, rolloff};
    return nativeAudioPlayVoice(handle, voiceId, p);
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

ICICLE_API void icicle_desktop_audio_update_voice(
    uint64_t handle,
    uint32_t voiceId,
    float gain,
    float pitch,
    int32_t loop,
    int32_t spatial,
    float posX,
    float posY,
    float posZ,
    float refDistance,
    float maxDistance,
    float rolloff) {
  try {
    NativeAudioVoiceParams p{
        0, gain, pitch, loop, 0.0f, spatial,
        posX, posY, posZ, refDistance, maxDistance, rolloff};
    nativeAudioUpdateVoice(handle, voiceId, p);
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
  }
}

ICICLE_API void icicle_desktop_audio_stop_voice(uint64_t handle, uint32_t voiceId) {
  try {
    nativeAudioStopVoice(handle, voiceId);
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
  }
}

ICICLE_API void icicle_desktop_audio_set_listener(
    uint64_t handle,
    float px, float py, float pz,
    float fx, float fy, float fz,
    float ux, float uy, float uz,
    float gain) {
  try {
    nativeAudioSetListener(handle, px, py, pz, fx, fy, fz, ux, uy, uz, gain);
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
  }
}

ICICLE_API uint32_t icicle_desktop_poll_gamepads(
    int32_t* outIds, uint32_t* outButtons, float* outAxes, uint32_t maxSlots) {
  try {
    return pollDesktopGamepads(outIds, outButtons, outAxes, maxSlots);
  } catch (const std::exception& ex) {
    setErrNoexcept(ex.what());
    return 0;
  } catch (...) {
    setErrNoexcept("Unexpected native exception.");
    return 0;
  }
}

}  // extern "C"
