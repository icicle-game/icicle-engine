#include <node_api.h>

#include "font_rasterizer.h"
#include "upscaler_common.h"
#include "vulkan_probe.h"
#include "window_glfw.h"

#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <string>

namespace {

using namespace icicle::desktop;

napi_value makeString(napi_env env, const std::string& s) {
  napi_value out = nullptr;
  napi_create_string_utf8(env, s.c_str(), s.size(), &out);
  return out;
}

napi_value makeBool(napi_env env, bool b) {
  napi_value out = nullptr;
  napi_get_boolean(env, b, &out);
  return out;
}

napi_value makeInt32(napi_env env, int32_t v) {
  napi_value out = nullptr;
  napi_create_int32(env, v, &out);
  return out;
}

napi_value makeUint32(napi_env env, uint32_t v) {
  napi_value out = nullptr;
  napi_create_uint32(env, v, &out);
  return out;
}

napi_value makeDouble(napi_env env, double v) {
  napi_value out = nullptr;
  napi_create_double(env, v, &out);
  return out;
}

void setProp(napi_env env, napi_value obj, const char* key, napi_value val) {
  napi_set_named_property(env, obj, key, val);
}

std::string readString(napi_env env, napi_value val, const std::string& fallback = "") {
  napi_valuetype t = napi_undefined;
  if (napi_typeof(env, val, &t) != napi_ok || t != napi_string) return fallback;
  size_t len = 0;
  napi_get_value_string_utf8(env, val, nullptr, 0, &len);
  std::string out(len, '\0');
  napi_get_value_string_utf8(env, val, out.data(), len + 1, &len);
  return out;
}

bool readProp(napi_env env, napi_value obj, const char* key, napi_value* out) {
  bool has = false;
  if (napi_has_named_property(env, obj, key, &has) != napi_ok || !has) return false;
  if (napi_get_named_property(env, obj, key, out) != napi_ok) return false;
  napi_valuetype t = napi_undefined;
  napi_typeof(env, *out, &t);
  return t != napi_undefined && t != napi_null;
}

std::string readStringProp(napi_env env, napi_value obj, const char* key, const std::string& def) {
  napi_value v = nullptr;
  if (!readProp(env, obj, key, &v)) return def;
  return readString(env, v, def);
}

int32_t readIntProp(napi_env env, napi_value obj, const char* key, int32_t def) {
  napi_value v = nullptr;
  if (!readProp(env, obj, key, &v)) return def;
  int32_t out = def;
  napi_get_value_int32(env, v, &out);
  return out;
}

double readDoubleProp(napi_env env, napi_value obj, const char* key, double def) {
  napi_value v = nullptr;
  if (!readProp(env, obj, key, &v)) return def;
  double out = def;
  napi_get_value_double(env, v, &out);
  return out;
}

bool readBoolProp(napi_env env, napi_value obj, const char* key, bool def) {
  napi_value v = nullptr;
  if (!readProp(env, obj, key, &v)) return def;
  bool out = def;
  napi_get_value_bool(env, v, &out);
  return out;
}

template <typename T>
bool readTypedArrayProp(
    napi_env env, napi_value obj, const char* key, napi_typedarray_type expectedType,
    T*& dataOut, size_t& lenOut) {
  napi_value val = nullptr;
  if (!readProp(env, obj, key, &val)) return false;
  bool isTyped = false;
  if (napi_is_typedarray(env, val, &isTyped) != napi_ok || !isTyped) return false;
  napi_typedarray_type arrType{};
  size_t len = 0;
  void* data = nullptr;
  if (napi_get_typedarray_info(env, val, &arrType, &len, &data, nullptr, nullptr) != napi_ok ||
      arrType != expectedType || data == nullptr) {
    return false;
  }
  dataOut = static_cast<T*>(data);
  lenOut = len;
  return true;
}

bool isPlainObject(napi_env env, napi_value val) {
  napi_valuetype t = napi_undefined;
  return val != nullptr && napi_typeof(env, val, &t) == napi_ok && t == napi_object;
}

bool readNonNegativeUint32Prop(
    napi_env env, napi_value obj, const char* key, uint32_t def, uint32_t& out,
    std::string& errOut) {
  napi_value v = nullptr;
  if (!readProp(env, obj, key, &v)) {
    out = def;
    return true;
  }
  napi_valuetype t = napi_undefined;
  if (napi_typeof(env, v, &t) != napi_ok || t != napi_number) {
    errOut = std::string(key) + " must be a non-negative integer";
    return false;
  }
  double d = 0.0;
  if (napi_get_value_double(env, v, &d) != napi_ok || !std::isfinite(d) || d < 0.0 ||
      d > static_cast<double>(std::numeric_limits<uint32_t>::max())) {
    errOut = std::string(key) + " must be a non-negative 32-bit integer";
    return false;
  }
  out = static_cast<uint32_t>(d);
  return true;
}

bool readNonNegativeHandle(napi_env env, napi_value val, uint64_t& out, bool& isTypeErrorOut) {
  isTypeErrorOut = false;
  napi_valuetype t = napi_undefined;
  if (val == nullptr || napi_typeof(env, val, &t) != napi_ok || t != napi_number) {
    isTypeErrorOut = true;
    return false;
  }
  double d = 0.0;
  if (napi_get_value_double(env, val, &d) != napi_ok || !std::isfinite(d) || d < 0.0 ||
      d > 9007199254740991.0) {
    return false;
  }
  out = static_cast<uint64_t>(d);
  return true;
}

std::string platformName() {
#if defined(_WIN32)
  return "win32";
#elif defined(__APPLE__)
  return "darwin";
#else
  return "linux";
#endif
}

std::string archName() {
#if defined(__aarch64__) || defined(_M_ARM64)
  return "arm64";
#elif defined(__x86_64__) || defined(_M_X64)
  return "x64";
#else
  return "unknown";
#endif
}

napi_value fnGetVersion(napi_env env, napi_callback_info /*info*/) {
  std::string glfwVer;
  std::string glfwPlat;
  std::string glfwErr;
  bool glfwOk = ensureGlfwReady(true, glfwVer, glfwPlat, glfwErr);

  napi_value obj = nullptr;
  napi_create_object(env, &obj);
  setProp(env, obj, "addonVersion", makeString(env, "0.2.0"));
  setProp(env, obj, "napiVersion", makeInt32(env, NAPI_VERSION));
  setProp(env, obj, "platform", makeString(env, platformName()));
  setProp(env, obj, "arch", makeString(env, archName()));
  setProp(env, obj, "glfwLoaded", makeBool(env, glfwOk));
  setProp(env, obj, "glfwVersion", makeString(env, glfwOk ? glfwVer : ""));
  setProp(env, obj, "glfwPlatform", makeString(env, glfwOk ? glfwPlat : ""));
  return obj;
}

napi_value fnProbeVulkan(napi_env env, napi_callback_info /*info*/) {
  VulkanProbeReport report = probeVulkanDevices();
  napi_value obj = nullptr;
  napi_create_object(env, &obj);
  setProp(env, obj, "available", makeBool(env, report.available));
  setProp(env, obj, "loaderPath", makeString(env, report.loaderPath));
  setProp(env, obj, "error", makeString(env, report.error));

  napi_value devicesArr = nullptr;
  napi_create_array_with_length(env, report.devices.size(), &devicesArr);
  for (size_t i = 0; i < report.devices.size(); ++i) {
    const auto& d = report.devices[i];
    napi_value item = nullptr;
    napi_create_object(env, &item);
    setProp(env, item, "index", makeUint32(env, d.index));
    setProp(env, item, "vendorId", makeUint32(env, d.vendorId));
    setProp(env, item, "deviceId", makeUint32(env, d.deviceId));
    setProp(env, item, "deviceName", makeString(env, d.deviceName));
    setProp(env, item, "deviceType", makeString(env, d.deviceType));
    setProp(env, item, "apiVersion", makeString(env, d.apiVersion));
    setProp(env, item, "apiVersionRaw", makeUint32(env, d.apiVersionRaw));
    setProp(env, item, "driverName", makeString(env, d.driverName));
    setProp(env, item, "driverInfo", makeString(env, d.driverInfo));
    setProp(env, item, "extensionCount", makeUint32(env, d.extensionCount));
    setProp(env, item, "cooperativeMatrix", makeBool(env, d.cooperativeMatrix));

    napi_value cfgs = nullptr;
    napi_create_array_with_length(env, d.cooperativeMatrixConfigs.size(), &cfgs);
    for (size_t j = 0; j < d.cooperativeMatrixConfigs.size(); ++j) {
      const auto& c = d.cooperativeMatrixConfigs[j];
      napi_value cfgObj = nullptr;
      napi_create_object(env, &cfgObj);
      setProp(env, cfgObj, "m", makeUint32(env, c.m));
      setProp(env, cfgObj, "n", makeUint32(env, c.n));
      setProp(env, cfgObj, "k", makeUint32(env, c.k));
      setProp(env, cfgObj, "aType", makeString(env, c.aType));
      setProp(env, cfgObj, "bType", makeString(env, c.bType));
      setProp(env, cfgObj, "cType", makeString(env, c.cType));
      setProp(env, cfgObj, "resultType", makeString(env, c.resultType));
      setProp(env, cfgObj, "scope", makeString(env, c.scope));
      napi_set_element(env, cfgs, static_cast<uint32_t>(j), cfgObj);
    }
    setProp(env, item, "cooperativeMatrixConfigs", cfgs);
    setProp(env, item, "dp4a", makeBool(env, d.dp4a));
    setProp(env, item, "externalMemoryFd", makeBool(env, d.externalMemoryFd));
    setProp(env, item, "externalMemoryDmaBuf", makeBool(env, d.externalMemoryDmaBuf));
    setProp(env, item, "externalSemaphoreFd", makeBool(env, d.externalSemaphoreFd));
    setProp(env, item, "nvxBinaryImport", makeBool(env, d.nvxBinaryImport));
    setProp(env, item, "mutableDescriptorType", makeBool(env, d.mutableDescriptorType));
    setProp(env, item, "shaderFloat16Int8", makeBool(env, d.shaderFloat16Int8));
    napi_set_element(env, devicesArr, static_cast<uint32_t>(i), item);
  }
  setProp(env, obj, "devices", devicesArr);
  return obj;
}

napi_value fnProbeUpscalers(napi_env env, napi_callback_info /*info*/) {
  UpscalerProbeReport report = probeAllUpscalers();
  napi_value obj = nullptr;
  napi_create_object(env, &obj);
  setProp(env, obj, "platform", makeString(env, report.platform));
  if (report.preferredNative.empty()) {
    napi_value nullVal = nullptr;
    napi_get_null(env, &nullVal);
    setProp(env, obj, "preferredNative", nullVal);
  } else {
    setProp(env, obj, "preferredNative", makeString(env, report.preferredNative));
  }

  napi_value arr = nullptr;
  napi_create_array_with_length(env, report.backends.size(), &arr);
  for (size_t i = 0; i < report.backends.size(); ++i) {
    const auto& b = report.backends[i];
    napi_value item = nullptr;
    napi_create_object(env, &item);
    setProp(env, item, "kind", makeString(env, b.kind));
    setProp(env, item, "displayName", makeString(env, b.displayName));
    setProp(env, item, "available", makeBool(env, b.available));
    setProp(env, item, "reason", makeString(env, b.reason));
    setProp(env, item, "libraryName", makeString(env, b.libraryName));
    setProp(env, item, "libraryPath", makeString(env, b.libraryPath));
    setProp(env, item, "hardwareMatch", makeBool(env, b.hardwareMatch));
    setProp(env, item, "jitterSign", makeInt32(env, b.jitterSign));
    setProp(env, item, "mipBiasOffset", makeDouble(env, b.mipBiasOffset));
    setProp(env, item, "mvScaleMode", makeString(env, b.mvScaleMode));
    setProp(env, item, "temporal", makeBool(env, b.temporal));
    setProp(env, item, "supportsDynamicResolution", makeBool(env, b.supportsDynamicResolution));
    setProp(env, item, "supportsReactiveMask", makeBool(env, b.supportsReactiveMask));
    setProp(env, item, "supportsExposureTexture", makeBool(env, b.supportsExposureTexture));
    setProp(env, item, "supportsAutoExposure", makeBool(env, b.supportsAutoExposure));
    setProp(env, item, "supportsSharpness", makeBool(env, b.supportsSharpness));
    setProp(env, item, "preservesAlpha", makeBool(env, b.preservesAlpha));
    setProp(env, item, "requiresCameraParams", makeBool(env, b.requiresCameraParams));
    setProp(env, item, "hardwareDetails", makeString(env, b.hardwareDetails));
    napi_set_element(env, arr, static_cast<uint32_t>(i), item);
  }
  setProp(env, obj, "backends", arr);
  return obj;
}

napi_value fnCreateWindow(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);

  WindowCreateOptions opts{};
  if (argc >= 1) {
    napi_valuetype t = napi_undefined;
    napi_typeof(env, args[0], &t);
    if (t == napi_object) {
      opts.id = readStringProp(env, args[0], "id", opts.id);
      opts.title = readStringProp(env, args[0], "title", opts.title);
      opts.width = readIntProp(env, args[0], "width", opts.width);
      opts.height = readIntProp(env, args[0], "height", opts.height);
      opts.resizable = readBoolProp(env, args[0], "resizable", opts.resizable);
      opts.decorated = readBoolProp(env, args[0], "decorated", opts.decorated);
      opts.highDpi = readBoolProp(env, args[0], "highDpi", opts.highDpi);
      opts.hidden = readBoolProp(env, args[0], "hidden", opts.hidden);
      opts.vulkan = readBoolProp(env, args[0], "vulkan", opts.vulkan);
    }
  }

  WindowInfo created{};
  std::string err;
  if (!createDesktopWindow(opts, created, err)) {
    napi_throw_error(env, "ICICLE_DESKTOP_WINDOW", err.c_str());
    return nullptr;
  }

  napi_value obj = nullptr;
  napi_create_object(env, &obj);
  setProp(env, obj, "id", makeString(env, created.id));
  setProp(env, obj, "windowId", makeUint32(env, created.windowId));
  setProp(env, obj, "width", makeInt32(env, created.width));
  setProp(env, obj, "height", makeInt32(env, created.height));
  setProp(env, obj, "pixelWidth", makeInt32(env, created.pixelWidth));
  setProp(env, obj, "pixelHeight", makeInt32(env, created.pixelHeight));
  setProp(env, obj, "scaleFactor", makeDouble(env, created.scaleFactor));

  napi_value handle = nullptr;
  napi_create_object(env, &handle);
  setProp(env, handle, "kind", makeString(env, created.nativeHandle.kind));
  setProp(env, handle, "displayHandle", makeString(env, created.nativeHandle.displayHandle));
  setProp(env, handle, "windowHandle", makeString(env, created.nativeHandle.windowHandle));
  setProp(env, handle, "metalLayerHandle", makeString(env, created.nativeHandle.metalLayerHandle));
  setProp(env, obj, "nativeHandle", handle);
  return obj;
}

napi_value fnDestroyWindow(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string id = argc >= 1 ? readString(env, args[0], "main") : "main";
  return makeBool(env, destroyDesktopWindow(id));
}

napi_value fnGetWindowMetrics(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string id = argc >= 1 ? readString(env, args[0], "main") : "main";
  WindowMetrics m{};
  std::string err;
  if (!getDesktopWindowMetrics(id, m, err)) {
    napi_throw_error(env, "ICICLE_DESKTOP_WINDOW", err.c_str());
    return nullptr;
  }
  napi_value obj = nullptr;
  napi_create_object(env, &obj);
  setProp(env, obj, "width", makeInt32(env, m.width));
  setProp(env, obj, "height", makeInt32(env, m.height));
  setProp(env, obj, "pixelWidth", makeInt32(env, m.pixelWidth));
  setProp(env, obj, "pixelHeight", makeInt32(env, m.pixelHeight));
  setProp(env, obj, "scaleFactor", makeDouble(env, m.scaleFactor));
  return obj;
}

napi_value fnPollEvents(napi_env env, napi_callback_info /*info*/) {
  PollEventsResult res = pollDesktopEvents();
  napi_value obj = nullptr;
  napi_create_object(env, &obj);

  napi_value eventsArr = nullptr;
  napi_create_array_with_length(env, res.events.size(), &eventsArr);
  for (size_t i = 0; i < res.events.size(); ++i) {
    const auto& e = res.events[i];
    napi_value item = nullptr;
    napi_create_object(env, &item);
    setProp(env, item, "kind", makeString(env, e.kind));
    setProp(env, item, "window", makeString(env, e.window));
    if (e.kind == "pointer") {
      setProp(env, item, "phase", makeString(env, e.phase));
      setProp(env, item, "pointerId", makeInt32(env, e.pointerId));
      setProp(env, item, "x", makeDouble(env, e.x));
      setProp(env, item, "y", makeDouble(env, e.y));
      setProp(env, item, "button", makeInt32(env, e.button));
      setProp(env, item, "buttons", makeInt32(env, e.buttons));
      setProp(env, item, "modifiers", makeInt32(env, e.modifiers));
    } else if (e.kind == "wheel") {
      setProp(env, item, "x", makeDouble(env, e.x));
      setProp(env, item, "y", makeDouble(env, e.y));
      setProp(env, item, "dx", makeDouble(env, e.dx));
      setProp(env, item, "dy", makeDouble(env, e.dy));
      setProp(env, item, "modifiers", makeInt32(env, e.modifiers));
    } else if (e.kind == "key") {
      setProp(env, item, "phase", makeString(env, e.phase));
      setProp(env, item, "code", makeString(env, e.code));
      setProp(env, item, "key", makeString(env, e.key));
      setProp(env, item, "repeat", makeBool(env, e.repeat));
      setProp(env, item, "modifiers", makeInt32(env, e.modifiers));
    } else if (e.kind == "text") {
      setProp(env, item, "text", makeString(env, e.text));
    } else if (e.kind == "ime") {
      setProp(env, item, "phase", makeString(env, e.phase));
      setProp(env, item, "text", makeString(env, e.text));
      if (e.hasCursor) setProp(env, item, "cursor", makeInt32(env, e.cursor));
    } else if (e.kind == "focus") {
      setProp(env, item, "focused", makeBool(env, e.focused));
    }
    napi_set_element(env, eventsArr, static_cast<uint32_t>(i), item);
  }
  setProp(env, obj, "events", eventsArr);

  napi_value resizedArr = nullptr;
  napi_create_array_with_length(env, res.resized.size(), &resizedArr);
  for (size_t i = 0; i < res.resized.size(); ++i) {
    const auto& r = res.resized[i];
    napi_value item = nullptr;
    napi_create_object(env, &item);
    setProp(env, item, "window", makeString(env, r.window));
    setProp(env, item, "width", makeInt32(env, r.width));
    setProp(env, item, "height", makeInt32(env, r.height));
    setProp(env, item, "pixelWidth", makeInt32(env, r.pixelWidth));
    setProp(env, item, "pixelHeight", makeInt32(env, r.pixelHeight));
    setProp(env, item, "scaleFactor", makeDouble(env, r.scaleFactor));
    napi_set_element(env, resizedArr, static_cast<uint32_t>(i), item);
  }
  setProp(env, obj, "resized", resizedArr);

  napi_value droppedArr = nullptr;
  napi_create_array_with_length(env, res.droppedFiles.size(), &droppedArr);
  for (size_t i = 0; i < res.droppedFiles.size(); ++i) {
    const auto& d = res.droppedFiles[i];
    napi_value item = nullptr;
    napi_create_object(env, &item);
    setProp(env, item, "window", makeString(env, d.window));
    napi_value pathsArr = nullptr;
    napi_create_array_with_length(env, d.paths.size(), &pathsArr);
    for (size_t j = 0; j < d.paths.size(); ++j) {
      napi_set_element(env, pathsArr, static_cast<uint32_t>(j), makeString(env, d.paths[j]));
    }
    setProp(env, item, "paths", pathsArr);
    napi_set_element(env, droppedArr, static_cast<uint32_t>(i), item);
  }
  setProp(env, obj, "droppedFiles", droppedArr);

  napi_value closeArr = nullptr;
  napi_create_array_with_length(env, res.closeRequested.size(), &closeArr);
  for (size_t i = 0; i < res.closeRequested.size(); ++i) {
    napi_set_element(env, closeArr, static_cast<uint32_t>(i), makeString(env, res.closeRequested[i]));
  }
  setProp(env, obj, "closeRequested", closeArr);
  setProp(env, obj, "quit", makeBool(env, res.quit));
  return obj;
}

napi_value fnSetImeState(napi_env env, napi_callback_info info) {
  size_t argc = 2;
  napi_value args[2] = {nullptr, nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";

  ImeStateInput state{};
  if (argc >= 2) {
    napi_valuetype t = napi_undefined;
    napi_typeof(env, args[1], &t);
    if (t == napi_object) {
      state.active = true;
      napi_value rectVal = nullptr;
      if (readProp(env, args[1], "rect", &rectVal)) {
        bool isArr = false;
        napi_is_array(env, rectVal, &isArr);
        if (isArr) {
          napi_value el = nullptr;
          if (napi_get_element(env, rectVal, 0, &el) == napi_ok) napi_get_value_int32(env, el, &state.x);
          if (napi_get_element(env, rectVal, 1, &el) == napi_ok) napi_get_value_int32(env, el, &state.y);
          if (napi_get_element(env, rectVal, 2, &el) == napi_ok) napi_get_value_int32(env, el, &state.w);
          if (napi_get_element(env, rectVal, 3, &el) == napi_ok) napi_get_value_int32(env, el, &state.h);
        }
      }
      napi_value selVal = nullptr;
      if (readProp(env, args[1], "selection", &selVal)) {
        bool isArr = false;
        napi_is_array(env, selVal, &isArr);
        if (isArr) {
          napi_value el = nullptr;
          if (napi_get_element(env, selVal, 1, &el) == napi_ok) {
            napi_get_value_int32(env, el, &state.cursor);
          }
        }
      }
    }
  }
  return makeBool(env, setDesktopImeState(winId, state));
}

napi_value fnSetCursor(napi_env env, napi_callback_info info) {
  size_t argc = 2;
  napi_value args[2] = {nullptr, nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  std::string cursor = argc >= 2 ? readString(env, args[1], "default") : "default";
  return makeBool(env, setDesktopCursor(winId, cursor));
}

napi_value fnSetWindowTitle(napi_env env, napi_callback_info info) {
  size_t argc = 2;
  napi_value args[2] = {nullptr, nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  std::string title = argc >= 2 ? readString(env, args[1], "") : "";
  return makeBool(env, setDesktopWindowTitle(winId, title));
}

napi_value fnSetWindowSize(napi_env env, napi_callback_info info) {
  size_t argc = 3;
  napi_value args[3] = {nullptr, nullptr, nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  int32_t w = 0;
  int32_t h = 0;
  if (argc >= 2) napi_get_value_int32(env, args[1], &w);
  if (argc >= 3) napi_get_value_int32(env, args[2], &h);
  return makeBool(env, setDesktopWindowSize(winId, w, h));
}

napi_value fnFocusWindow(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  return makeBool(env, focusDesktopWindow(winId));
}

napi_value fnMinimizeWindow(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  return makeBool(env, minimizeDesktopWindow(winId));
}

napi_value fnToggleMaximizeWindow(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  return makeBool(env, toggleMaximizeDesktopWindow(winId));
}

napi_value fnIsWindowMaximized(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  return makeBool(env, isDesktopWindowMaximized(winId));
}

napi_value fnCloseWindow(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  return makeBool(env, closeDesktopWindow(winId));
}

napi_value fnStartWindowDrag(napi_env env, napi_callback_info info) {
  size_t argc = 2;
  napi_value args[2] = {nullptr, nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  std::string mode = argc >= 2 ? readString(env, args[1], "") : "move";
  return makeBool(env, startDesktopWindowDrag(winId, mode));
}

napi_value fnGetClipboardText(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  return makeString(env, getDesktopClipboardText(winId));
}

napi_value fnSetClipboardText(napi_env env, napi_callback_info info) {
  size_t argc = 2;
  napi_value args[2] = {nullptr, nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  std::string text = argc >= 2 ? readString(env, args[1], "") : "";
  return makeBool(env, setDesktopClipboardText(winId, text));
}

napi_value fnPresentFrame(napi_env env, napi_callback_info info) {
  size_t argc = 2;
  napi_value args[2] = {nullptr, nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  std::string winId = argc >= 1 ? readString(env, args[0], "main") : "main";
  PresentFrameInput frame{};
  if (argc >= 2) {
    napi_valuetype t = napi_undefined;
    napi_typeof(env, args[1], &t);
    if (t == napi_object) {
      frame.width = readIntProp(env, args[1], "width", 0);
      frame.height = readIntProp(env, args[1], "height", 0);
      double rawFrame = readDoubleProp(env, args[1], "frameIndex", 0.0);
      frame.frameIndex =
          (std::isfinite(rawFrame) && rawFrame >= 0.0) ? static_cast<uint64_t>(rawFrame) : 0;
      const int defaultStride = (frame.width > 0 && frame.width <= 16384) ? frame.width * 4 : 0;
      frame.bytesPerRow = readIntProp(env, args[1], "bytesPerRow", defaultStride);
      std::string format = readStringProp(env, args[1], "format", "rgba8unorm");
      frame.isBgra = format.rfind("bgra", 0) == 0;
      readTypedArrayProp<const uint8_t>(
          env, args[1], "pixels", napi_uint8_array, frame.pixels, frame.byteLength);
    }
  }
  PresentResult res = presentDesktopFrame(winId, frame);
  napi_value obj = nullptr;
  napi_create_object(env, &obj);
  setProp(env, obj, "presented", makeBool(env, res.presented));
  setProp(env, obj, "frameCount", makeDouble(env, static_cast<double>(res.frameCount)));
  setProp(env, obj, "uploadedPixels", makeBool(env, res.uploadedPixels));
  setProp(env, obj, "uploadedFrames", makeDouble(env, static_cast<double>(res.uploadedFrames)));
  setProp(env, obj, "rendererName", makeString(env, res.rendererName));
  return obj;
}

napi_value fnCreateUpscalerContext(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  if (argc < 1 || !isPlainObject(env, args[0])) {
    napi_throw_type_error(env, nullptr, "createUpscalerContext requires a config object");
    return nullptr;
  }
  UpscalerCreateParams params{};
  params.kind = readStringProp(env, args[0], "kind", "");
  std::string dimErr;
  if (!readNonNegativeUint32Prop(env, args[0], "renderWidth", 0, params.renderWidth, dimErr) ||
      !readNonNegativeUint32Prop(env, args[0], "renderHeight", 0, params.renderHeight, dimErr) ||
      !readNonNegativeUint32Prop(env, args[0], "displayWidth", 0, params.displayWidth, dimErr) ||
      !readNonNegativeUint32Prop(env, args[0], "displayHeight", 0, params.displayHeight, dimErr)) {
    napi_throw_range_error(env, nullptr, dimErr.c_str());
    return nullptr;
  }
  params.quality = readStringProp(env, args[0], "quality", "quality");
  params.hdr = readBoolProp(env, args[0], "hdr", true);
  params.depthInverted = readBoolProp(env, args[0], "depthInverted", true);

  std::string err;
  uint64_t id = createNativeUpscalerContext(params, err);
  if (id == 0) {
    napi_throw_error(env, "ICICLE_DESKTOP_UPSCALER", err.c_str());
    return nullptr;
  }
  return makeDouble(env, static_cast<double>(id));
}

napi_value fnEvaluateUpscaler(napi_env env, napi_callback_info info) {
  size_t argc = 2;
  napi_value args[2] = {nullptr, nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  if (argc < 2 || !isPlainObject(env, args[1])) {
    napi_throw_type_error(env, nullptr, "evaluateUpscaler requires (contextId, params)");
    return nullptr;
  }
  uint64_t id = 0;
  bool isTypeErr = false;
  if (!readNonNegativeHandle(env, args[0], id, isTypeErr)) {
    if (isTypeErr) {
      napi_throw_type_error(env, nullptr, "evaluateUpscaler contextId must be a number");
    } else {
      napi_throw_range_error(env, nullptr, "evaluateUpscaler contextId must be a non-negative integer");
    }
    return nullptr;
  }

  UpscalerEvaluateParams params{};
  std::string dimErr;
  if (!readNonNegativeUint32Prop(env, args[1], "renderWidth", 0, params.renderWidth, dimErr) ||
      !readNonNegativeUint32Prop(env, args[1], "renderHeight", 0, params.renderHeight, dimErr) ||
      !readNonNegativeUint32Prop(env, args[1], "displayWidth", 0, params.displayWidth, dimErr) ||
      !readNonNegativeUint32Prop(env, args[1], "displayHeight", 0, params.displayHeight, dimErr)) {
    napi_throw_range_error(env, nullptr, dimErr.c_str());
    return nullptr;
  }
  params.jitterX = static_cast<float>(readDoubleProp(env, args[1], "jitterX", 0.0));
  params.jitterY = static_cast<float>(readDoubleProp(env, args[1], "jitterY", 0.0));
  params.motionScaleX = static_cast<float>(readDoubleProp(env, args[1], "motionScaleX", 1.0));
  params.motionScaleY = static_cast<float>(readDoubleProp(env, args[1], "motionScaleY", 1.0));
  params.deltaTimeMs = static_cast<float>(readDoubleProp(env, args[1], "deltaTimeMs", 16.6667));
  params.preExposure = static_cast<float>(readDoubleProp(env, args[1], "preExposure", 1.0));
  params.exposureScale = static_cast<float>(readDoubleProp(env, args[1], "exposureScale", 1.0));
  params.resetHistory = readBoolProp(env, args[1], "resetHistory", false);
  params.cameraNear = static_cast<float>(readDoubleProp(env, args[1], "cameraNear", 0.1));
  params.cameraFar = static_cast<float>(readDoubleProp(env, args[1], "cameraFar", 1000.0));
  params.cameraFovY = static_cast<float>(readDoubleProp(env, args[1], "cameraFovY", 0.785398));
  params.sharpness = static_cast<float>(readDoubleProp(env, args[1], "sharpness", 0.0));

  readTypedArrayProp<const float>(
      env, args[1], "colorData", napi_float32_array, params.colorData, params.colorFloatCount);
  readTypedArrayProp<float>(
      env, args[1], "outputData", napi_float32_array, params.outputData, params.outputFloatCount);

  UpscalerEvaluateResult res = evaluateNativeUpscalerContext(id, params);
  napi_value obj = nullptr;
  napi_create_object(env, &obj);
  setProp(env, obj, "ok", makeBool(env, res.ok));
  setProp(env, obj, "executed", makeBool(env, res.executed));
  setProp(env, obj, "reason", makeString(env, res.reason));
  return obj;
}

napi_value fnDestroyUpscalerContext(napi_env env, napi_callback_info info) {
  size_t argc = 1;
  napi_value args[1] = {nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  if (argc < 1) return makeBool(env, false);
  uint64_t id = 0;
  bool isTypeErr = false;
  if (!readNonNegativeHandle(env, args[0], id, isTypeErr)) {
    if (isTypeErr) {
      napi_throw_type_error(env, nullptr, "destroyUpscalerContext contextId must be a number");
    } else {
      napi_throw_range_error(
          env, nullptr, "destroyUpscalerContext contextId must be a non-negative integer");
    }
    return nullptr;
  }
  return makeBool(env, destroyNativeUpscalerContext(id));
}

napi_value fnGetFontStatus(napi_env env, napi_callback_info /*info*/) {
  FontSystemStatus st = getNativeFontStatus();
  napi_value obj = nullptr;
  napi_create_object(env, &obj);
  setProp(env, obj, "available", makeBool(env, st.available));
  setProp(env, obj, "freetypeVersion", makeString(env, st.freetypeVersion));
  setProp(env, obj, "sansRegular", makeString(env, st.sansRegular));
  setProp(env, obj, "sansBold", makeString(env, st.sansBold));
  setProp(env, obj, "mono", makeString(env, st.mono));
  setProp(env, obj, "cjkRegular", makeString(env, st.cjkRegular));
  setProp(env, obj, "cjkBold", makeString(env, st.cjkBold));
  return obj;
}

napi_value fnRasterizeGlyph(napi_env env, napi_callback_info info) {
  size_t argc = 4;
  napi_value args[4] = {nullptr, nullptr, nullptr, nullptr};
  napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
  if (argc < 2) {
    napi_value undef = nullptr;
    napi_get_undefined(env, &undef);
    return undef;
  }
  uint32_t codePoint = 0;
  int32_t fontSize = 14;
  napi_get_value_uint32(env, args[0], &codePoint);
  napi_get_value_int32(env, args[1], &fontSize);
  std::string family = argc >= 3 ? readString(env, args[2], "sans") : "sans";
  std::string weight = argc >= 4 ? readString(env, args[3], "normal") : "normal";

  RasterizedGlyphResult res = rasterizeNativeGlyph(codePoint, fontSize, family, weight);
  if (!res.ok) {
    napi_value undef = nullptr;
    napi_get_undefined(env, &undef);
    return undef;
  }

  void* bufData = nullptr;
  napi_value arrBuf = nullptr;
  napi_create_arraybuffer(env, res.alpha.size(), &bufData, &arrBuf);
  if (bufData != nullptr && !res.alpha.empty()) {
    std::memcpy(bufData, res.alpha.data(), res.alpha.size());
  }
  napi_value alphaArr = nullptr;
  napi_create_typedarray(env, napi_uint8_array, res.alpha.size(), arrBuf, 0, &alphaArr);

  napi_value obj = nullptr;
  napi_create_object(env, &obj);
  setProp(env, obj, "width", makeInt32(env, res.width));
  setProp(env, obj, "height", makeInt32(env, res.height));
  setProp(env, obj, "advance", makeInt32(env, res.advance));
  setProp(env, obj, "bearingX", makeInt32(env, res.bearingX));
  setProp(env, obj, "bearingY", makeInt32(env, res.bearingY));
  setProp(env, obj, "ascent", makeInt32(env, res.ascent));
  setProp(env, obj, "descent", makeInt32(env, res.descent));
  setProp(env, obj, "alpha", alphaArr);
  return obj;
}

void exportFn(napi_env env, napi_value exports, const char* name, napi_callback cb) {
  napi_value fn = nullptr;
  napi_create_function(env, name, NAPI_AUTO_LENGTH, cb, nullptr, &fn);
  napi_set_named_property(env, exports, name, fn);
}

napi_value initModule(napi_env env, napi_value exports) {
  exportFn(env, exports, "getVersion", fnGetVersion);
  exportFn(env, exports, "probeVulkan", fnProbeVulkan);
  exportFn(env, exports, "probeUpscalers", fnProbeUpscalers);
  exportFn(env, exports, "createWindow", fnCreateWindow);
  exportFn(env, exports, "destroyWindow", fnDestroyWindow);
  exportFn(env, exports, "getWindowMetrics", fnGetWindowMetrics);
  exportFn(env, exports, "setWindowTitle", fnSetWindowTitle);
  exportFn(env, exports, "setWindowSize", fnSetWindowSize);
  exportFn(env, exports, "focusWindow", fnFocusWindow);
  exportFn(env, exports, "minimizeWindow", fnMinimizeWindow);
  exportFn(env, exports, "toggleMaximizeWindow", fnToggleMaximizeWindow);
  exportFn(env, exports, "isWindowMaximized", fnIsWindowMaximized);
  exportFn(env, exports, "closeWindow", fnCloseWindow);
  exportFn(env, exports, "startWindowDrag", fnStartWindowDrag);
  exportFn(env, exports, "getClipboardText", fnGetClipboardText);
  exportFn(env, exports, "setClipboardText", fnSetClipboardText);
  exportFn(env, exports, "pollEvents", fnPollEvents);
  exportFn(env, exports, "setImeState", fnSetImeState);
  exportFn(env, exports, "setCursor", fnSetCursor);
  exportFn(env, exports, "presentFrame", fnPresentFrame);
  exportFn(env, exports, "createUpscalerContext", fnCreateUpscalerContext);
  exportFn(env, exports, "evaluateUpscaler", fnEvaluateUpscaler);
  exportFn(env, exports, "destroyUpscalerContext", fnDestroyUpscalerContext);
  exportFn(env, exports, "getFontStatus", fnGetFontStatus);
  exportFn(env, exports, "rasterizeGlyph", fnRasterizeGlyph);
  return exports;
}

}  // namespace

NAPI_MODULE(NODE_GYP_MODULE_NAME, initModule)
