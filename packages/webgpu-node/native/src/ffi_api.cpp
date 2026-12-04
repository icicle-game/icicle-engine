#include <cctype>
#include "mini_json.h"
#include "wgpu_enums.h"

#include <webgpu/webgpu.h>
#include <webgpu/wgpu.h>

#include <algorithm>
#include <atomic>
#include <cerrno>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <mutex>
#include <sstream>
#include <string>
#include <vector>

#if defined(_WIN32)
#include <windows.h>
#define ICICLE_API __declspec(dllexport)
#else
#define ICICLE_API __attribute__((visibility("default")))
#endif

extern "C" {

struct WGPUNativeVulkanHandles {
  uint64_t instance;
  uint64_t physical_device;
  uint64_t device;
  uint64_t queue;
  uint32_t queue_family_index;
  uint32_t _pad;
  uint64_t get_instance_proc_addr;
  uint64_t get_device_proc_addr;
};

uint32_t wgpuDeviceGetNativeVulkanHandles(WGPUDevice device, WGPUNativeVulkanHandles* out);
uint64_t wgpuTextureGetNativeVulkanImage(WGPUTexture texture);
uint64_t wgpuTextureViewGetNativeVulkanImageView(WGPUTextureView view);
void wgpuCommandEncoderTransitionTextures(
    WGPUCommandEncoder encoder,
    size_t read_count,
    const WGPUTexture* read_textures,
    size_t write_count,
    const WGPUTexture* write_textures);

}  // extern "C"

namespace {

using namespace icicle::wgpu_ffi;

thread_local std::string g_json;
thread_local std::string g_err;

const char* retJson(std::string s) {
  g_json = std::move(s);
  return g_json.c_str();
}

void setErr(const std::string& s) {
  g_err = s;
}

WGPUStringView svOpt(const std::string& s) {
  return s.empty() ? WGPUStringView{nullptr, WGPU_STRLEN} : WGPUStringView{s.data(), s.size()};
}

template <typename T>
T asHandle(uint64_t h) {
  return reinterpret_cast<T>(static_cast<uintptr_t>(h));
}

template <typename T>
uint64_t toHandle(T h) {
  return static_cast<uint64_t>(reinterpret_cast<uintptr_t>(h));
}

struct UncapturedErrorItem {
  uint32_t type = 0;
  std::string message;
};

struct DeviceState {
  std::atomic<uint32_t> pendingFlags{0};
  std::mutex mu;
  std::vector<UncapturedErrorItem> errors;
  bool lost = false;
  uint32_t lostReason = 0;
  std::string lostMessage;
  bool destroyed = false;
  WGPUAdapter adapter = nullptr;

  ~DeviceState() {
    if (adapter) {
      wgpuAdapterRelease(adapter);
      adapter = nullptr;
    }
  }
};

struct AsyncOp {
  std::atomic<bool> done{false};
  bool ok = false;
  uint32_t status = 0;
  uint32_t errorType = 0;
  std::string message;
};

struct SurfaceState {
  WGPUSurface surface = nullptr;
  WGPUDevice device = nullptr;
  WGPUSurfaceConfiguration config{};
  std::vector<WGPUTextureFormat> viewFormats;
  WGPUTexture currentTex = nullptr;
  bool configured = false;
  bool needsReconfigure = false;
};

void onDeviceLost(
    WGPUDevice const* /*device*/,
    WGPUDeviceLostReason reason,
    WGPUStringView message,
    void* userdata1,
    void* /*userdata2*/) {
  auto* st = static_cast<DeviceState*>(userdata1);
  if (!st) return;
  std::lock_guard<std::mutex> lock(st->mu);
  if (!st->lost) {
    st->lost = true;
    st->lostReason = static_cast<uint32_t>(reason);
    st->lostMessage = fromSv(message);
    st->pendingFlags.fetch_or(2u, std::memory_order_release);
  }
}

void onUncapturedError(
    WGPUDevice const* /*device*/,
    WGPUErrorType type,
    WGPUStringView message,
    void* userdata1,
    void* /*userdata2*/) {
  auto* st = static_cast<DeviceState*>(userdata1);
  if (!st) return;
  std::lock_guard<std::mutex> lock(st->mu);
  st->errors.push_back({static_cast<uint32_t>(type), fromSv(message)});
  st->pendingFlags.fetch_or(1u, std::memory_order_release);
}

std::string serializeLimits(const WGPULimits& l) {
  std::ostringstream os;
  os << "{"
     << "\"maxTextureDimension1D\":" << l.maxTextureDimension1D << ","
     << "\"maxTextureDimension2D\":" << l.maxTextureDimension2D << ","
     << "\"maxTextureDimension3D\":" << l.maxTextureDimension3D << ","
     << "\"maxTextureArrayLayers\":" << l.maxTextureArrayLayers << ","
     << "\"maxBindGroups\":" << l.maxBindGroups << ","
     << "\"maxBindGroupsPlusVertexBuffers\":" << l.maxBindGroupsPlusVertexBuffers << ","
     << "\"maxBindingsPerBindGroup\":" << l.maxBindingsPerBindGroup << ","
     << "\"maxDynamicUniformBuffersPerPipelineLayout\":" << l.maxDynamicUniformBuffersPerPipelineLayout << ","
     << "\"maxDynamicStorageBuffersPerPipelineLayout\":" << l.maxDynamicStorageBuffersPerPipelineLayout << ","
     << "\"maxSampledTexturesPerShaderStage\":" << l.maxSampledTexturesPerShaderStage << ","
     << "\"maxSamplersPerShaderStage\":" << l.maxSamplersPerShaderStage << ","
     << "\"maxStorageBuffersPerShaderStage\":" << l.maxStorageBuffersPerShaderStage << ","
     << "\"maxStorageTexturesPerShaderStage\":" << l.maxStorageTexturesPerShaderStage << ","
     << "\"maxUniformBuffersPerShaderStage\":" << l.maxUniformBuffersPerShaderStage << ","
     << "\"maxUniformBufferBindingSize\":" << l.maxUniformBufferBindingSize << ","
     << "\"maxStorageBufferBindingSize\":" << l.maxStorageBufferBindingSize << ","
     << "\"minUniformBufferOffsetAlignment\":" << l.minUniformBufferOffsetAlignment << ","
     << "\"minStorageBufferOffsetAlignment\":" << l.minStorageBufferOffsetAlignment << ","
     << "\"maxVertexBuffers\":" << l.maxVertexBuffers << ","
     << "\"maxBufferSize\":" << l.maxBufferSize << ","
     << "\"maxVertexAttributes\":" << l.maxVertexAttributes << ","
     << "\"maxVertexBufferArrayStride\":" << l.maxVertexBufferArrayStride << ","
     << "\"maxInterStageShaderVariables\":" << l.maxInterStageShaderVariables << ","
     << "\"maxColorAttachments\":" << l.maxColorAttachments << ","
     << "\"maxColorAttachmentBytesPerSample\":" << l.maxColorAttachmentBytesPerSample << ","
     << "\"maxComputeWorkgroupStorageSize\":" << l.maxComputeWorkgroupStorageSize << ","
     << "\"maxComputeInvocationsPerWorkgroup\":" << l.maxComputeInvocationsPerWorkgroup << ","
     << "\"maxComputeWorkgroupSizeX\":" << l.maxComputeWorkgroupSizeX << ","
     << "\"maxComputeWorkgroupSizeY\":" << l.maxComputeWorkgroupSizeY << ","
     << "\"maxComputeWorkgroupSizeZ\":" << l.maxComputeWorkgroupSizeZ << ","
     << "\"maxComputeWorkgroupsPerDimension\":" << l.maxComputeWorkgroupsPerDimension << ","
     << "\"maxStorageBuffersInVertexStage\":" << l.maxStorageBuffersPerShaderStage << ","
     << "\"maxStorageBuffersInFragmentStage\":" << l.maxStorageBuffersPerShaderStage << ","
     << "\"maxStorageTexturesInVertexStage\":" << l.maxStorageTexturesPerShaderStage << ","
     << "\"maxStorageTexturesInFragmentStage\":" << l.maxStorageTexturesPerShaderStage
     << "}";
  return os.str();
}

std::string normalizeIdentifierString(const std::string& in) {
  std::string out;
  bool lastWasDash = false;
  bool hadAlnum = false;
  for (unsigned char c : in) {
    if (std::isalnum(c)) {
      out.push_back(static_cast<char>(std::tolower(c)));
      lastWasDash = false;
      hadAlnum = true;
    } else if (!lastWasDash && hadAlnum) {
      out.push_back('-');
      lastWasDash = true;
    }
  }
  while (!out.empty() && out.back() == '-') out.pop_back();
  return out;
}

std::string serializeAdapterInfo(const WGPUAdapterInfo& info) {
  std::string rawDev = fromSv(info.device);
  std::string rawDesc = fromSv(info.description);
  std::string fullDesc = rawDev + (rawDesc.empty() ? "" : (": " + rawDesc));
  std::ostringstream os;
  os << "{"
     << "\"vendor\":" << jsonEscape(normalizeIdentifierString(fromSv(info.vendor))) << ","
     << "\"architecture\":" << jsonEscape(normalizeIdentifierString(fromSv(info.architecture))) << ","
     << "\"device\":" << jsonEscape(normalizeIdentifierString(rawDev)) << ","
     << "\"description\":" << jsonEscape(fullDesc) << ","
     << "\"subgroupMinSize\":" << info.subgroupMinSize << ","
     << "\"subgroupMaxSize\":" << info.subgroupMaxSize << ","
     << "\"isFallbackAdapter\":" << (info.adapterType == WGPUAdapterType_CPU ? "true" : "false")
     << "}";
  return os.str();
}

std::string serializeFeatures(const WGPUSupportedFeatures& feats) {
  std::ostringstream os;
  os << "[";
  bool first = true;
  for (size_t i = 0; i < feats.featureCount; ++i) {
    const char* name = featureNameToStr(static_cast<uint32_t>(feats.features[i]));
    if (!name) continue;
    if (!first) os << ",";
    first = false;
    os << jsonEscape(name);
  }
  os << "]";
  return os.str();
}

bool parseHexHandle(const std::string& hex, uint64_t* out) {
  if (hex.empty()) {
    *out = 0;
    return false;
  }
  char* end = nullptr;
  errno = 0;
  unsigned long long val = std::strtoull(hex.c_str(), &end, 16);
  if (errno != 0 || end != hex.c_str() + hex.size() || val == 0) {
    *out = 0;
    return false;
  }
  *out = static_cast<uint64_t>(val);
  return true;
}

template <typename T>
bool containsItem(const T* items, size_t count, T value) {
  return items != nullptr && std::find(items, items + count, value) != items + count;
}

}  // namespace

extern "C" {

ICICLE_API const char* icicle_wgpu_last_error() {
  return g_err.c_str();
}

ICICLE_API uint64_t icicle_wgpu_create_instance() {
  WGPUInstanceExtras extras = {};
  extras.chain.sType = static_cast<WGPUSType>(WGPUSType_InstanceExtras);
  extras.backends = WGPUInstanceBackend_Vulkan;
  extras.flags = WGPUInstanceFlag_ValidationIndirectCall | WGPUInstanceFlag_DiscardHalLabels;
  WGPUInstanceDescriptor desc = WGPU_INSTANCE_DESCRIPTOR_INIT;
  desc.nextInChain = &extras.chain;
  WGPUInstance inst = wgpuCreateInstance(&desc);
  return toHandle(inst);
}

ICICLE_API void icicle_wgpu_instance_release(uint64_t inst) {
  if (inst) wgpuInstanceRelease(asHandle<WGPUInstance>(inst));
}

ICICLE_API const char* icicle_wgpu_request_adapter(
    uint64_t instHandle, int32_t forceFallback, int32_t powerPref) {
  auto inst = asHandle<WGPUInstance>(instHandle);
  if (!inst) {
    setErr("Invalid WGPUInstance");
    return nullptr;
  }
  WGPUInstanceEnumerateAdapterOptions enumOpts = {};
  enumOpts.backends = WGPUInstanceBackend_Vulkan;
  size_t count = wgpuInstanceEnumerateAdapters(inst, &enumOpts, nullptr);
  if (count == 0) {
    setErr(
        "no Vulkan adapter: install a Vulkan driver, such as Mesa's lavapipe "
        "(mesa-vulkan-drivers) for the software adapter");
    return nullptr;
  }
  std::vector<WGPUAdapter> raw(count);
  wgpuInstanceEnumerateAdapters(inst, &enumOpts, raw.data());

  auto rankAdapter = [forceFallback, powerPref](WGPUAdapterType t) -> int {
    if (forceFallback) {
      return t == WGPUAdapterType_CPU ? 100 : -1;
    }
    if (powerPref == 1) {
      if (t == WGPUAdapterType_IntegratedGPU) return 30;
      if (t == WGPUAdapterType_DiscreteGPU) return 20;
      if (t == WGPUAdapterType_Unknown) return 10;
      return 1;
    }
    if (t == WGPUAdapterType_DiscreteGPU) return 30;
    if (t == WGPUAdapterType_IntegratedGPU) return 20;
    if (t == WGPUAdapterType_Unknown) return 10;
    return 1;
  };

  WGPUAdapter chosen = nullptr;
  int bestRank = -1;
  for (WGPUAdapter a : raw) {
    WGPUAdapterInfo info = WGPU_ADAPTER_INFO_INIT;
    wgpuAdapterGetInfo(a, &info);
    int r = rankAdapter(info.adapterType);
    wgpuAdapterInfoFreeMembers(info);
    if (r > bestRank) {
      if (chosen) wgpuAdapterRelease(chosen);
      chosen = a;
      bestRank = r;
    } else {
      wgpuAdapterRelease(a);
    }
  }
  if (!chosen) {
    return retJson("null");
  }

  WGPUAdapterInfo info = WGPU_ADAPTER_INFO_INIT;
  wgpuAdapterGetInfo(chosen, &info);
  WGPUSupportedFeatures feats = WGPU_SUPPORTED_FEATURES_INIT;
  wgpuAdapterGetFeatures(chosen, &feats);
  WGPULimits limits = WGPU_LIMITS_INIT;
  wgpuAdapterGetLimits(chosen, &limits);

  std::ostringstream os;
  os << "{"
     << "\"handle\":" << jsonEscape(fmtHex(toHandle(chosen))) << ","
     << "\"info\":" << serializeAdapterInfo(info) << ","
     << "\"features\":" << serializeFeatures(feats) << ","
     << "\"limits\":" << serializeLimits(limits)
     << "}";
  wgpuAdapterInfoFreeMembers(info);
  wgpuSupportedFeaturesFreeMembers(feats);
  return retJson(os.str());
}

ICICLE_API void icicle_wgpu_adapter_release(uint64_t adapter) {
  if (adapter) wgpuAdapterRelease(asHandle<WGPUAdapter>(adapter));
}

ICICLE_API const char* icicle_wgpu_adapter_request_device(
    uint64_t adapterHandle, const char* descJson) {
  auto adapter = asHandle<WGPUAdapter>(adapterHandle);
  if (!adapter) {
    setErr("Invalid WGPUAdapter");
    return nullptr;
  }
  Json j;
  if (descJson && descJson[0] != '\0') {
    if (!parseJson(descJson, j)) {
      setErr("Invalid requestDevice descriptor JSON");
      return nullptr;
    }
  }

  std::string label = j.getStr("label");
  std::vector<WGPUFeatureName> reqFeatures;
  if (auto* rf = j.get("requiredFeatures"); rf && rf->isArray()) {
    for (const auto& item : rf->arr) {
      if (!item.isString()) continue;
      uint32_t f = parseFeatureName(item.str);
      if (f == 0 || !wgpuAdapterHasFeature(adapter, static_cast<WGPUFeatureName>(f))) {
        setErr("TYPE_ERROR:Unsupported feature: " + item.str);
        return nullptr;
      }
      reqFeatures.push_back(static_cast<WGPUFeatureName>(f));
    }
  }

  WGPULimits adapterLimits = WGPU_LIMITS_INIT;
  wgpuAdapterGetLimits(adapter, &adapterLimits);
  WGPULimits limits = WGPU_LIMITS_INIT;
  bool anyLimit = false;
  if (auto* rl = j.get("requiredLimits"); rl && rl->isObject()) {
    for (const auto& [k, v] : rl->obj) {
      if (v.isNull()) continue;
      if (!v.isNumber()) {
        setErr("OPERATION_ERROR:Invalid limit value for \"" + k + "\"");
        return nullptr;
      }
      uint64_t u64 = static_cast<uint64_t>(v.num);
      uint32_t u32 = static_cast<uint32_t>(v.num);
      auto checkU32 = [&](uint32_t& dst, uint32_t maxSupported) -> bool {
        if (v.num < 0 || u64 > std::numeric_limits<uint32_t>::max() - 1 || u32 > maxSupported) {
          setErr("OPERATION_ERROR:Limit \"" + k + "\" out of range.");
          return false;
        }
        dst = u32;
        anyLimit = true;
        return true;
      };
      auto checkMinU32 = [&](uint32_t& dst, uint32_t minSupported) -> bool {
        if (v.num < 0 || u64 > std::numeric_limits<uint32_t>::max() - 1 || u32 < minSupported) {
          setErr("OPERATION_ERROR:Limit \"" + k + "\" out of range.");
          return false;
        }
        dst = u32;
        anyLimit = true;
        return true;
      };
      auto checkU64 = [&](uint64_t& dst, uint64_t maxSupported) -> bool {
        if (v.num < 0 || u64 > maxSupported) {
          setErr("OPERATION_ERROR:Limit \"" + k + "\" out of range.");
          return false;
        }
        dst = u64;
        anyLimit = true;
        return true;
      };
      auto checkStageU32 = [&](uint32_t& dst, uint32_t maxSupported) -> bool {
        if (v.num < 0 || u64 > std::numeric_limits<uint32_t>::max() - 1 || u32 > maxSupported) {
          setErr("OPERATION_ERROR:Limit \"" + k + "\" out of range.");
          return false;
        }
        dst = (dst == WGPU_LIMIT_U32_UNDEFINED) ? u32 : std::max(dst, u32);
        anyLimit = true;
        return true;
      };

      bool ok = true;
      if (k == "maxTextureDimension1D") ok = checkU32(limits.maxTextureDimension1D, adapterLimits.maxTextureDimension1D);
      else if (k == "maxTextureDimension2D") ok = checkU32(limits.maxTextureDimension2D, adapterLimits.maxTextureDimension2D);
      else if (k == "maxTextureDimension3D") ok = checkU32(limits.maxTextureDimension3D, adapterLimits.maxTextureDimension3D);
      else if (k == "maxTextureArrayLayers") ok = checkU32(limits.maxTextureArrayLayers, adapterLimits.maxTextureArrayLayers);
      else if (k == "maxBindGroups") ok = checkU32(limits.maxBindGroups, adapterLimits.maxBindGroups);
      else if (k == "maxBindGroupsPlusVertexBuffers") ok = checkU32(limits.maxBindGroupsPlusVertexBuffers, adapterLimits.maxBindGroupsPlusVertexBuffers);
      else if (k == "maxBindingsPerBindGroup") ok = checkU32(limits.maxBindingsPerBindGroup, adapterLimits.maxBindingsPerBindGroup);
      else if (k == "maxDynamicUniformBuffersPerPipelineLayout") ok = checkU32(limits.maxDynamicUniformBuffersPerPipelineLayout, adapterLimits.maxDynamicUniformBuffersPerPipelineLayout);
      else if (k == "maxDynamicStorageBuffersPerPipelineLayout") ok = checkU32(limits.maxDynamicStorageBuffersPerPipelineLayout, adapterLimits.maxDynamicStorageBuffersPerPipelineLayout);
      else if (k == "maxSampledTexturesPerShaderStage") ok = checkU32(limits.maxSampledTexturesPerShaderStage, adapterLimits.maxSampledTexturesPerShaderStage);
      else if (k == "maxSamplersPerShaderStage") ok = checkU32(limits.maxSamplersPerShaderStage, adapterLimits.maxSamplersPerShaderStage);
      else if (k == "maxStorageBuffersPerShaderStage") ok = checkStageU32(limits.maxStorageBuffersPerShaderStage, adapterLimits.maxStorageBuffersPerShaderStage);
      else if (k == "maxStorageTexturesPerShaderStage") ok = checkStageU32(limits.maxStorageTexturesPerShaderStage, adapterLimits.maxStorageTexturesPerShaderStage);
      else if (k == "maxUniformBuffersPerShaderStage") ok = checkU32(limits.maxUniformBuffersPerShaderStage, adapterLimits.maxUniformBuffersPerShaderStage);
      else if (k == "maxUniformBufferBindingSize") ok = checkU64(limits.maxUniformBufferBindingSize, adapterLimits.maxUniformBufferBindingSize);
      else if (k == "maxStorageBufferBindingSize") ok = checkU64(limits.maxStorageBufferBindingSize, adapterLimits.maxStorageBufferBindingSize);
      else if (k == "minUniformBufferOffsetAlignment") ok = checkMinU32(limits.minUniformBufferOffsetAlignment, adapterLimits.minUniformBufferOffsetAlignment);
      else if (k == "minStorageBufferOffsetAlignment") ok = checkMinU32(limits.minStorageBufferOffsetAlignment, adapterLimits.minStorageBufferOffsetAlignment);
      else if (k == "maxVertexBuffers") ok = checkU32(limits.maxVertexBuffers, adapterLimits.maxVertexBuffers);
      else if (k == "maxBufferSize") ok = checkU64(limits.maxBufferSize, adapterLimits.maxBufferSize);
      else if (k == "maxVertexAttributes") ok = checkU32(limits.maxVertexAttributes, adapterLimits.maxVertexAttributes);
      else if (k == "maxVertexBufferArrayStride") ok = checkU32(limits.maxVertexBufferArrayStride, adapterLimits.maxVertexBufferArrayStride);
      else if (k == "maxInterStageShaderVariables") ok = checkU32(limits.maxInterStageShaderVariables, adapterLimits.maxInterStageShaderVariables);
      else if (k == "maxColorAttachments") ok = checkU32(limits.maxColorAttachments, adapterLimits.maxColorAttachments);
      else if (k == "maxColorAttachmentBytesPerSample") ok = checkU32(limits.maxColorAttachmentBytesPerSample, adapterLimits.maxColorAttachmentBytesPerSample);
      else if (k == "maxComputeWorkgroupStorageSize") ok = checkU32(limits.maxComputeWorkgroupStorageSize, adapterLimits.maxComputeWorkgroupStorageSize);
      else if (k == "maxComputeInvocationsPerWorkgroup") ok = checkU32(limits.maxComputeInvocationsPerWorkgroup, adapterLimits.maxComputeInvocationsPerWorkgroup);
      else if (k == "maxComputeWorkgroupSizeX") ok = checkU32(limits.maxComputeWorkgroupSizeX, adapterLimits.maxComputeWorkgroupSizeX);
      else if (k == "maxComputeWorkgroupSizeY") ok = checkU32(limits.maxComputeWorkgroupSizeY, adapterLimits.maxComputeWorkgroupSizeY);
      else if (k == "maxComputeWorkgroupSizeZ") ok = checkU32(limits.maxComputeWorkgroupSizeZ, adapterLimits.maxComputeWorkgroupSizeZ);
      else if (k == "maxComputeWorkgroupsPerDimension") ok = checkU32(limits.maxComputeWorkgroupsPerDimension, adapterLimits.maxComputeWorkgroupsPerDimension);
      else if (k == "maxStorageBuffersInVertexStage" || k == "maxStorageBuffersInFragmentStage")
        ok = checkStageU32(limits.maxStorageBuffersPerShaderStage, adapterLimits.maxStorageBuffersPerShaderStage);
      else if (k == "maxStorageTexturesInVertexStage" || k == "maxStorageTexturesInFragmentStage")
        ok = checkStageU32(limits.maxStorageTexturesPerShaderStage, adapterLimits.maxStorageTexturesPerShaderStage);
      else {
        setErr("OPERATION_ERROR:Unknown limit \"" + k + "\"");
        return nullptr;
      }
      if (!ok) return nullptr;
    }
  }

  auto* state = new DeviceState();
  // Retain the adapter for the lifetime of DeviceState so surface reconfiguration after GC is safe.
  wgpuAdapterAddRef(adapter);
  state->adapter = adapter;

  WGPUDeviceDescriptor desc = WGPU_DEVICE_DESCRIPTOR_INIT;
  desc.label = sv(label);
  desc.requiredFeatureCount = reqFeatures.size();
  desc.requiredFeatures = reqFeatures.empty() ? nullptr : reqFeatures.data();
  desc.requiredLimits = anyLimit ? &limits : nullptr;
  desc.deviceLostCallbackInfo.mode = WGPUCallbackMode_AllowSpontaneous;
  desc.deviceLostCallbackInfo.callback = onDeviceLost;
  desc.deviceLostCallbackInfo.userdata1 = state;
  desc.uncapturedErrorCallbackInfo.callback = onUncapturedError;
  desc.uncapturedErrorCallbackInfo.userdata1 = state;

  struct ReqResult {
    WGPURequestDeviceStatus status = WGPURequestDeviceStatus_Error;
    WGPUDevice device = nullptr;
    std::string message;
  } res{};

  WGPURequestDeviceCallbackInfo cbInfo = WGPU_REQUEST_DEVICE_CALLBACK_INFO_INIT;
  cbInfo.mode = WGPUCallbackMode_AllowSpontaneous;
  cbInfo.callback = [](WGPURequestDeviceStatus status, WGPUDevice dev, WGPUStringView msg, void* u1, void*) {
    auto* r = static_cast<ReqResult*>(u1);
    r->status = status;
    r->device = dev;
    r->message = fromSv(msg);
  };
  cbInfo.userdata1 = &res;
  wgpuAdapterRequestDevice(adapter, &desc, cbInfo);

  if (res.status != WGPURequestDeviceStatus_Success || !res.device) {
    delete state;
    setErr("OPERATION_ERROR:" + (res.message.empty() ? "requestDevice failed" : res.message));
    return nullptr;
  }

  WGPUQueue queue = wgpuDeviceGetQueue(res.device);
  float tsPeriod = wgpuQueueGetTimestampPeriod(queue);
  WGPUSupportedFeatures devFeats = WGPU_SUPPORTED_FEATURES_INIT;
  wgpuDeviceGetFeatures(res.device, &devFeats);
  WGPULimits devLimits = WGPU_LIMITS_INIT;
  wgpuDeviceGetLimits(res.device, &devLimits);
  WGPUAdapterInfo info = WGPU_ADAPTER_INFO_INIT;
  wgpuAdapterGetInfo(adapter, &info);

  std::ostringstream os;
  os << "{"
     << "\"handle\":" << jsonEscape(fmtHex(toHandle(res.device))) << ","
     << "\"state\":" << jsonEscape(fmtHex(toHandle(state))) << ","
     << "\"queue\":" << jsonEscape(fmtHex(toHandle(queue))) << ","
     << "\"timestampPeriod\":" << tsPeriod << ","
     << "\"features\":" << serializeFeatures(devFeats) << ","
     << "\"limits\":" << serializeLimits(devLimits) << ","
     << "\"info\":" << serializeAdapterInfo(info)
     << "}";
  wgpuSupportedFeaturesFreeMembers(devFeats);
  wgpuAdapterInfoFreeMembers(info);
  return retJson(os.str());
}

ICICLE_API int32_t icicle_wgpu_device_poll(uint64_t deviceHandle, int32_t wait) {
  if (!deviceHandle) return 0;
  return wgpuDevicePoll(asHandle<WGPUDevice>(deviceHandle), wait != 0, nullptr) ? 1 : 0;
}

ICICLE_API int32_t icicle_wgpu_device_has_pending_events(uint64_t stateHandle) {
  auto* st = asHandle<DeviceState*>(stateHandle);
  if (!st) return 0;
  return static_cast<int32_t>(st->pendingFlags.load(std::memory_order_acquire));
}

ICICLE_API const char* icicle_wgpu_device_drain_errors(uint64_t stateHandle) {
  auto* st = asHandle<DeviceState*>(stateHandle);
  if (!st) return retJson("[]");
  std::vector<UncapturedErrorItem> batch;
  {
    std::lock_guard<std::mutex> lock(st->mu);
    batch.swap(st->errors);
    st->pendingFlags.fetch_and(~1u, std::memory_order_acq_rel);
  }
  if (batch.empty()) return retJson("[]");
  std::ostringstream os;
  os << "[";
  for (size_t i = 0; i < batch.size(); ++i) {
    if (i > 0) os << ",";
    const char* kind = "validation";
    if (batch[i].type == WGPUErrorType_OutOfMemory) kind = "out-of-memory";
    else if (batch[i].type == WGPUErrorType_Internal) kind = "internal";
    os << "{\"type\":" << jsonEscape(kind) << ",\"message\":" << jsonEscape(batch[i].message) << "}";
  }
  os << "]";
  return retJson(os.str());
}

ICICLE_API const char* icicle_wgpu_device_poll_lost(uint64_t stateHandle) {
  auto* st = asHandle<DeviceState*>(stateHandle);
  if (!st) return retJson("{\"lost\":false}");
  std::lock_guard<std::mutex> lock(st->mu);
  st->pendingFlags.fetch_and(~2u, std::memory_order_acq_rel);
  if (!st->lost) return retJson("{\"lost\":false}");
  const char* reason = st->lostReason == WGPUDeviceLostReason_Destroyed ? "destroyed" : "unknown";
  std::ostringstream os;
  os << "{\"lost\":true,\"reason\":" << jsonEscape(reason)
     << ",\"message\":" << jsonEscape(st->lostMessage) << "}";
  return retJson(os.str());
}

ICICLE_API void icicle_wgpu_device_destroy(uint64_t deviceHandle, uint64_t stateHandle) {
  if (stateHandle) {
    auto* st = asHandle<DeviceState*>(stateHandle);
    std::lock_guard<std::mutex> lock(st->mu);
    st->destroyed = true;
    if (!st->lost) {
      st->lost = true;
      st->lostReason = WGPUDeviceLostReason_Destroyed;
      st->lostMessage = "device was destroyed";
    }
  }
  if (deviceHandle) {
    wgpuDeviceDestroy(asHandle<WGPUDevice>(deviceHandle));
  }
}

ICICLE_API void icicle_wgpu_device_release(uint64_t deviceHandle, uint64_t stateHandle) {
  if (deviceHandle) wgpuDeviceRelease(asHandle<WGPUDevice>(deviceHandle));
  if (stateHandle) delete asHandle<DeviceState*>(stateHandle);
}

ICICLE_API const char* icicle_wgpu_device_get_vulkan_handles(
    uint64_t deviceHandle, uint64_t stateHandle) {
  if (!deviceHandle) return retJson("null");
  if (stateHandle) {
    auto* st = asHandle<DeviceState*>(stateHandle);
    std::lock_guard<std::mutex> lock(st->mu);
    if (st->destroyed) return retJson("null");
  }
  WGPUNativeVulkanHandles raw{};
  if (!wgpuDeviceGetNativeVulkanHandles(asHandle<WGPUDevice>(deviceHandle), &raw)) {
    return retJson("null");
  }
  std::ostringstream os;
  os << "{"
     << "\"instance\":" << jsonEscape(fmtHex(raw.instance)) << ","
     << "\"physicalDevice\":" << jsonEscape(fmtHex(raw.physical_device)) << ","
     << "\"device\":" << jsonEscape(fmtHex(raw.device)) << ","
     << "\"queue\":" << jsonEscape(fmtHex(raw.queue)) << ","
     << "\"queueFamilyIndex\":" << raw.queue_family_index << ","
     << "\"getInstanceProcAddr\":" << jsonEscape(fmtHex(raw.get_instance_proc_addr)) << ","
     << "\"getDeviceProcAddr\":" << jsonEscape(fmtHex(raw.get_device_proc_addr))
     << "}";
  return retJson(os.str());
}

ICICLE_API void icicle_wgpu_device_push_error_scope(uint64_t deviceHandle, const char* filterStr) {
  if (!deviceHandle) return;
  wgpuDevicePushErrorScope(
      asHandle<WGPUDevice>(deviceHandle), parseErrorFilter(filterStr ? filterStr : "validation"));
}

ICICLE_API uint64_t icicle_wgpu_device_pop_error_scope(uint64_t deviceHandle) {
  auto* op = new AsyncOp();
  if (!deviceHandle) {
    op->ok = true;
    op->errorType = WGPUErrorType_NoError;
    op->done.store(true, std::memory_order_release);
    return toHandle(op);
  }
  WGPUPopErrorScopeCallbackInfo cb = WGPU_POP_ERROR_SCOPE_CALLBACK_INFO_INIT;
  cb.mode = WGPUCallbackMode_AllowSpontaneous;
  cb.callback = [](WGPUPopErrorScopeStatus status, WGPUErrorType type, WGPUStringView msg, void* u1, void*) {
    auto* o = static_cast<AsyncOp*>(u1);
    o->status = static_cast<uint32_t>(status);
    o->errorType = static_cast<uint32_t>(type);
    o->message = fromSv(msg);
    o->ok = status == WGPUPopErrorScopeStatus_Success;
    o->done.store(true, std::memory_order_release);
  };
  cb.userdata1 = op;
  wgpuDevicePopErrorScope(asHandle<WGPUDevice>(deviceHandle), cb);
  return toHandle(op);
}

ICICLE_API int32_t icicle_wgpu_async_status(uint64_t opHandle) {
  auto* op = asHandle<AsyncOp*>(opHandle);
  if (!op) return 2;
  if (!op->done.load(std::memory_order_acquire)) return 0;
  if (op->ok && op->errorType <= WGPUErrorType_NoError && op->message.empty()) {
    delete op;
    return 1;
  }
  return 2;
}

ICICLE_API const char* icicle_wgpu_async_poll(uint64_t opHandle) {
  auto* op = asHandle<AsyncOp*>(opHandle);
  if (!op) return retJson("{\"done\":true,\"ok\":false,\"status\":0,\"errorType\":0,\"message\":\"Invalid op\"}");
  if (!op->done.load(std::memory_order_acquire)) {
    return retJson("{\"done\":false}");
  }
  std::ostringstream os;
  os << "{\"done\":true,\"ok\":" << (op->ok ? "true" : "false")
     << ",\"status\":" << op->status
     << ",\"errorType\":" << op->errorType
     << ",\"message\":" << jsonEscape(op->message) << "}";
  delete op;
  return retJson(os.str());
}

// --- Buffers ---
ICICLE_API uint64_t icicle_wgpu_device_create_buffer(
    uint64_t deviceHandle, uint64_t size, uint64_t usage, int32_t mappedAtCreation, const char* label) {
  WGPUBufferDescriptor desc = WGPU_BUFFER_DESCRIPTOR_INIT;
  std::string lbl = label ? label : "";
  desc.label = sv(lbl);
  desc.size = size;
  desc.usage = static_cast<WGPUBufferUsage>(usage);
  desc.mappedAtCreation = mappedAtCreation != 0;
  return toHandle(wgpuDeviceCreateBuffer(asHandle<WGPUDevice>(deviceHandle), &desc));
}

ICICLE_API uint64_t icicle_wgpu_buffer_map_async(
    uint64_t bufferHandle, uint64_t mode, uint64_t offset, uint64_t size) {
  auto* op = new AsyncOp();
  WGPUBufferMapCallbackInfo cb = WGPU_BUFFER_MAP_CALLBACK_INFO_INIT;
  cb.mode = WGPUCallbackMode_AllowSpontaneous;
  cb.callback = [](WGPUMapAsyncStatus status, WGPUStringView msg, void* u1, void*) {
    auto* o = static_cast<AsyncOp*>(u1);
    o->status = static_cast<uint32_t>(status);
    o->message = fromSv(msg);
    o->ok = status == WGPUMapAsyncStatus_Success;
    o->done.store(true, std::memory_order_release);
  };
  cb.userdata1 = op;
  wgpuBufferMapAsync(
      asHandle<WGPUBuffer>(bufferHandle),
      static_cast<WGPUMapMode>(mode),
      static_cast<size_t>(offset),
      static_cast<size_t>(size),
      cb);
  return toHandle(op);
}

ICICLE_API void* icicle_wgpu_buffer_get_mapped_range(
    uint64_t bufferHandle, uint64_t offset, uint64_t size, int32_t isReadOnly) {
  auto buf = asHandle<WGPUBuffer>(bufferHandle);
  if (isReadOnly) {
    return const_cast<void*>(
        wgpuBufferGetConstMappedRange(buf, static_cast<size_t>(offset), static_cast<size_t>(size)));
  }
  return wgpuBufferGetMappedRange(buf, static_cast<size_t>(offset), static_cast<size_t>(size));
}

ICICLE_API void icicle_wgpu_buffer_unmap(uint64_t buf) {
  if (buf) wgpuBufferUnmap(asHandle<WGPUBuffer>(buf));
}

ICICLE_API void icicle_wgpu_buffer_destroy(uint64_t buf) {
  if (buf) wgpuBufferDestroy(asHandle<WGPUBuffer>(buf));
}

ICICLE_API void icicle_wgpu_buffer_release(uint64_t buf) {
  if (buf) wgpuBufferRelease(asHandle<WGPUBuffer>(buf));
}

// --- Textures & Views ---
ICICLE_API uint64_t icicle_wgpu_device_create_texture(uint64_t deviceHandle, const char* descJson) {
  Json j;
  if (!parseJson(descJson, j)) {
    setErr("Invalid createTexture JSON");
    return 0;
  }
  std::string lbl = j.getStr("label");
  std::vector<WGPUTextureFormat> viewFormats;
  if (auto* vf = j.get("viewFormats"); vf && vf->isArray()) {
    for (const auto& it : vf->arr) {
      if (it.isString()) viewFormats.push_back(parseTextureFormat(it.str));
    }
  }
  WGPUTextureDescriptor desc = WGPU_TEXTURE_DESCRIPTOR_INIT;
  desc.label = sv(lbl);
  desc.usage = static_cast<WGPUTextureUsage>(j.getU64("usage", 0) & ~WGPUTextureUsage_TransientAttachment);
  desc.dimension = parseTextureDimension(j.getStr("dimension", "2d"));
  desc.size.width = j.getU32("width", 1);
  desc.size.height = j.getU32("height", 1);
  desc.size.depthOrArrayLayers = j.getU32("depthOrArrayLayers", 1);
  desc.format = parseTextureFormat(j.getStr("format", "rgba8unorm"));
  desc.mipLevelCount = j.getU32("mipLevelCount", 1);
  desc.sampleCount = j.getU32("sampleCount", 1);
  desc.viewFormatCount = viewFormats.size();
  desc.viewFormats = viewFormats.empty() ? nullptr : viewFormats.data();
  return toHandle(wgpuDeviceCreateTexture(asHandle<WGPUDevice>(deviceHandle), &desc));
}

ICICLE_API uint64_t icicle_wgpu_texture_create_view_default(uint64_t texHandle) {
  if (!texHandle) return 0;
  return toHandle(wgpuTextureCreateView(asHandle<WGPUTexture>(texHandle), nullptr));
}

ICICLE_API uint64_t icicle_wgpu_texture_create_view_bin(
    uint64_t texHandle,
    const char* fmtStr,
    const char* dimStr,
    uint32_t baseMip,
    uint32_t mipCount,
    uint32_t baseLayer,
    uint32_t layerCount,
    uint32_t aspectCode,
    uint64_t usage,
    const char* label) {
  if (!texHandle) return 0;
  WGPUTextureViewDescriptor desc = WGPU_TEXTURE_VIEW_DESCRIPTOR_INIT;
  std::string lbl = label ? label : "";
  if (!lbl.empty()) desc.label = sv(lbl);
  if (fmtStr && fmtStr[0] != '\0') desc.format = parseTextureFormat(fmtStr);
  if (dimStr && dimStr[0] != '\0') desc.dimension = parseTextureViewDimension(dimStr);
  desc.baseMipLevel = baseMip;
  if (mipCount != 0xffffffffu) desc.mipLevelCount = mipCount;
  desc.baseArrayLayer = baseLayer;
  if (layerCount != 0xffffffffu) desc.arrayLayerCount = layerCount;
  if (aspectCode == 1u) desc.aspect = WGPUTextureAspect_StencilOnly;
  else if (aspectCode == 2u) desc.aspect = WGPUTextureAspect_DepthOnly;
  else desc.aspect = WGPUTextureAspect_All;
  if (usage != 0) {
    desc.usage = static_cast<WGPUTextureUsage>(usage & ~WGPUTextureUsage_TransientAttachment);
  }
  return toHandle(wgpuTextureCreateView(asHandle<WGPUTexture>(texHandle), &desc));
}

ICICLE_API uint64_t icicle_wgpu_texture_get_vulkan_image(uint64_t tex) {
  return tex ? wgpuTextureGetNativeVulkanImage(asHandle<WGPUTexture>(tex)) : 0;
}

ICICLE_API uint64_t icicle_wgpu_texture_view_get_vulkan_image_view(uint64_t view) {
  return view ? wgpuTextureViewGetNativeVulkanImageView(asHandle<WGPUTextureView>(view)) : 0;
}

ICICLE_API void icicle_wgpu_texture_destroy(uint64_t tex) {
  if (tex) wgpuTextureDestroy(asHandle<WGPUTexture>(tex));
}

ICICLE_API void icicle_wgpu_texture_release(uint64_t tex) {
  if (tex) wgpuTextureRelease(asHandle<WGPUTexture>(tex));
}

ICICLE_API void icicle_wgpu_texture_view_release(uint64_t view) {
  if (view) wgpuTextureViewRelease(asHandle<WGPUTextureView>(view));
}

// --- Samplers ---
ICICLE_API uint64_t icicle_wgpu_device_create_sampler(uint64_t deviceHandle, const char* descJson) {
  Json j;
  if (descJson && descJson[0] != '\0') parseJson(descJson, j);
  std::string lbl = j.getStr("label");
  WGPUSamplerDescriptor desc = WGPU_SAMPLER_DESCRIPTOR_INIT;
  desc.label = sv(lbl);
  desc.addressModeU = parseAddressMode(j.getStr("addressModeU", "clamp-to-edge"));
  desc.addressModeV = parseAddressMode(j.getStr("addressModeV", "clamp-to-edge"));
  desc.addressModeW = parseAddressMode(j.getStr("addressModeW", "clamp-to-edge"));
  desc.magFilter = parseFilterMode(j.getStr("magFilter", "nearest"));
  desc.minFilter = parseFilterMode(j.getStr("minFilter", "nearest"));
  desc.mipmapFilter = parseMipmapFilterMode(j.getStr("mipmapFilter", "nearest"));
  desc.lodMinClamp = static_cast<float>(j.getNum("lodMinClamp", 0.0));
  desc.lodMaxClamp = static_cast<float>(j.getNum("lodMaxClamp", 32.0));
  if (auto* cmp = j.get("compare"); cmp && cmp->isString()) desc.compare = parseCompareFunction(cmp->str);
  desc.maxAnisotropy = static_cast<uint16_t>(j.getU32("maxAnisotropy", 1));
  return toHandle(wgpuDeviceCreateSampler(asHandle<WGPUDevice>(deviceHandle), &desc));
}

ICICLE_API void icicle_wgpu_sampler_release(uint64_t s) {
  if (s) wgpuSamplerRelease(asHandle<WGPUSampler>(s));
}

// --- BindGroupLayout, PipelineLayout, BindGroup ---
ICICLE_API uint64_t icicle_wgpu_device_create_bind_group_layout(
    uint64_t deviceHandle, const char* descJson) {
  Json j;
  if (!parseJson(descJson, j)) return 0;
  std::string lbl = j.getStr("label");
  std::vector<WGPUBindGroupLayoutEntry> entries;
  if (auto* arr = j.get("entries"); arr && arr->isArray()) {
    entries.reserve(arr->arr.size());
    for (const auto& ej : arr->arr) {
      WGPUBindGroupLayoutEntry e = WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
      e.binding = ej.getU32("binding", 0);
      e.visibility = static_cast<WGPUShaderStage>(ej.getU64("visibility", 0));
      if (auto* b = ej.get("buffer"); b && b->isObject()) {
        e.buffer.type = parseBufferBindingType(b->getStr("type", "uniform"));
        e.buffer.hasDynamicOffset = b->getBool("hasDynamicOffset", false);
        e.buffer.minBindingSize = b->getU64("minBindingSize", 0);
      }
      if (auto* sm = ej.get("sampler"); sm && sm->isObject()) {
        e.sampler.type = parseSamplerBindingType(sm->getStr("type", "filtering"));
      }
      if (auto* tx = ej.get("texture"); tx && tx->isObject()) {
        e.texture.sampleType = parseTextureSampleType(tx->getStr("sampleType", "float"));
        e.texture.viewDimension = parseTextureViewDimension(tx->getStr("viewDimension", "2d"));
        e.texture.multisampled = tx->getBool("multisampled", false);
      }
      if (auto* st = ej.get("storageTexture"); st && st->isObject()) {
        e.storageTexture.access = parseStorageTextureAccess(st->getStr("access", "write-only"));
        e.storageTexture.format = parseTextureFormat(st->getStr("format", "rgba8unorm"));
        e.storageTexture.viewDimension = parseTextureViewDimension(st->getStr("viewDimension", "2d"));
      }
      entries.push_back(e);
    }
  }
  WGPUBindGroupLayoutDescriptor desc = WGPU_BIND_GROUP_LAYOUT_DESCRIPTOR_INIT;
  desc.label = sv(lbl);
  desc.entryCount = entries.size();
  desc.entries = entries.empty() ? nullptr : entries.data();
  return toHandle(wgpuDeviceCreateBindGroupLayout(asHandle<WGPUDevice>(deviceHandle), &desc));
}

ICICLE_API void icicle_wgpu_bgl_release(uint64_t bgl) {
  if (bgl) wgpuBindGroupLayoutRelease(asHandle<WGPUBindGroupLayout>(bgl));
}

ICICLE_API uint64_t icicle_wgpu_device_create_pipeline_layout(
    uint64_t deviceHandle, uint32_t count, const uint64_t* bglHandles, const char* label) {
  std::string lbl = label ? label : "";
  std::vector<WGPUBindGroupLayout> bgls(count);
  for (uint32_t i = 0; i < count; ++i) bgls[i] = asHandle<WGPUBindGroupLayout>(bglHandles[i]);
  WGPUPipelineLayoutDescriptor desc = WGPU_PIPELINE_LAYOUT_DESCRIPTOR_INIT;
  desc.label = sv(lbl);
  desc.bindGroupLayoutCount = count;
  desc.bindGroupLayouts = bgls.empty() ? nullptr : bgls.data();
  return toHandle(wgpuDeviceCreatePipelineLayout(asHandle<WGPUDevice>(deviceHandle), &desc));
}

ICICLE_API void icicle_wgpu_pipeline_layout_release(uint64_t pl) {
  if (pl) wgpuPipelineLayoutRelease(asHandle<WGPUPipelineLayout>(pl));
}

ICICLE_API uint64_t icicle_wgpu_device_create_bind_group_bin(
    uint64_t deviceHandle,
    uint64_t layoutHandle,
    uint32_t entryCount,
    const uint64_t* packed,
    const char* label) {
  if (!deviceHandle || (entryCount > 0 && !packed)) return 0;
  WGPUBindGroupDescriptor desc = WGPU_BIND_GROUP_DESCRIPTOR_INIT;
  std::string lbl = label ? label : "";
  if (!lbl.empty()) desc.label = sv(lbl);
  desc.layout = asHandle<WGPUBindGroupLayout>(layoutHandle);

  WGPUBindGroupEntry stackEntries[32];
  std::vector<WGPUBindGroupEntry> heapEntries;
  WGPUBindGroupEntry* entries = stackEntries;
  if (entryCount > 32) {
    heapEntries.resize(entryCount);
    entries = heapEntries.data();
  }
  for (uint32_t i = 0; i < entryCount; ++i) {
    WGPUBindGroupEntry e = WGPU_BIND_GROUP_ENTRY_INIT;
    uint64_t meta = packed[i * 4 + 0];
    uint32_t binding = static_cast<uint32_t>(meta & 0xffffffffull);
    uint32_t kind = static_cast<uint32_t>(meta >> 32);
    uint64_t handle = packed[i * 4 + 1];
    e.binding = binding;
    if (kind == 1u) {
      e.buffer = asHandle<WGPUBuffer>(handle);
      e.offset = packed[i * 4 + 2];
      e.size = packed[i * 4 + 3];
    } else if (kind == 2u) {
      e.sampler = asHandle<WGPUSampler>(handle);
    } else if (kind == 3u) {
      e.textureView = asHandle<WGPUTextureView>(handle);
    }
    entries[i] = e;
  }
  desc.entryCount = entryCount;
  desc.entries = entryCount > 0 ? entries : nullptr;
  return toHandle(wgpuDeviceCreateBindGroup(asHandle<WGPUDevice>(deviceHandle), &desc));
}

ICICLE_API void icicle_wgpu_bg_release(uint64_t bg) {
  if (bg) wgpuBindGroupRelease(asHandle<WGPUBindGroup>(bg));
}

// --- Shaders & Pipelines ---
ICICLE_API uint64_t icicle_wgpu_device_create_shader_module(
    uint64_t deviceHandle, const char* code, const char* label) {
  std::string lbl = label ? label : "";
  std::string src = code ? code : "";
  WGPUShaderSourceWGSL wgsl = WGPU_SHADER_SOURCE_WGSL_INIT;
  wgsl.code = sv(src);
  WGPUShaderModuleDescriptor desc = WGPU_SHADER_MODULE_DESCRIPTOR_INIT;
  desc.nextInChain = &wgsl.chain;
  desc.label = sv(lbl);
  // Skip Naga software bounds checks and loop bounding on local native shaders; Naga still runs
  // full WGSL parse, type and layout validation, and Vulkan devices enforce buffer robustness.
  return toHandle(wgpuDeviceCreateShaderModuleTrusted(
      asHandle<WGPUDevice>(deviceHandle), &desc, WGPUShaderRuntimeChecks_None));
}

ICICLE_API void icicle_wgpu_shader_module_release(uint64_t sm) {
  if (sm) wgpuShaderModuleRelease(asHandle<WGPUShaderModule>(sm));
}

ICICLE_API uint64_t icicle_wgpu_device_create_compute_pipeline(
    uint64_t deviceHandle, const char* descJson) {
  Json j;
  if (!parseJson(descJson, j)) return 0;
  std::string lbl = j.getStr("label");
  auto* comp = j.get("compute");
  if (!comp) return 0;
  std::string ep = comp->getStr("entryPoint");
  std::vector<std::string> constKeys;
  std::vector<WGPUConstantEntry> consts;
  if (auto* cj = comp->get("constants"); cj && cj->isObject()) {
    constKeys.reserve(cj->obj.size());
    consts.reserve(cj->obj.size());
    for (const auto& [k, v] : cj->obj) {
      constKeys.push_back(k);
      WGPUConstantEntry ce = WGPU_CONSTANT_ENTRY_INIT;
      ce.key = sv(constKeys.back());
      ce.value = v.isBool() ? (v.b ? 1.0 : 0.0) : v.num;
      consts.push_back(ce);
    }
  }
  WGPUComputePipelineDescriptor desc = WGPU_COMPUTE_PIPELINE_DESCRIPTOR_INIT;
  desc.label = sv(lbl);
  desc.layout = asHandle<WGPUPipelineLayout>(j.getU64("layout", 0));
  desc.compute.module = asHandle<WGPUShaderModule>(comp->getU64("module", 0));
  desc.compute.entryPoint = svOpt(ep);
  desc.compute.constantCount = consts.size();
  desc.compute.constants = consts.empty() ? nullptr : consts.data();
  return toHandle(wgpuDeviceCreateComputePipeline(asHandle<WGPUDevice>(deviceHandle), &desc));
}

ICICLE_API uint64_t icicle_wgpu_compute_pipeline_get_bgl(uint64_t pipe, uint32_t index) {
  return pipe ? toHandle(wgpuComputePipelineGetBindGroupLayout(asHandle<WGPUComputePipeline>(pipe), index)) : 0;
}

ICICLE_API void icicle_wgpu_compute_pipeline_release(uint64_t pipe) {
  if (pipe) wgpuComputePipelineRelease(asHandle<WGPUComputePipeline>(pipe));
}

ICICLE_API uint64_t icicle_wgpu_device_create_render_pipeline(
    uint64_t deviceHandle, const char* descJson) {
  Json j;
  if (!parseJson(descJson, j)) return 0;
  std::string lbl = j.getStr("label");

  WGPURenderPipelineDescriptor desc = WGPU_RENDER_PIPELINE_DESCRIPTOR_INIT;
  desc.label = sv(lbl);
  desc.layout = asHandle<WGPUPipelineLayout>(j.getU64("layout", 0));

  // Vertex state
  std::string vertEp;
  std::vector<std::string> vertConstKeys;
  std::vector<WGPUConstantEntry> vertConsts;
  std::vector<WGPUVertexBufferLayout> vbufs;
  std::vector<std::vector<WGPUVertexAttribute>> vattrs;
  if (auto* v = j.get("vertex"); v && v->isObject()) {
    vertEp = v->getStr("entryPoint");
    desc.vertex.module = asHandle<WGPUShaderModule>(v->getU64("module", 0));
    desc.vertex.entryPoint = svOpt(vertEp);
    if (auto* cj = v->get("constants"); cj && cj->isObject()) {
      vertConstKeys.reserve(cj->obj.size());
      for (const auto& [k, cv] : cj->obj) {
        vertConstKeys.push_back(k);
        WGPUConstantEntry ce = WGPU_CONSTANT_ENTRY_INIT;
        ce.key = sv(vertConstKeys.back());
        ce.value = cv.isBool() ? (cv.b ? 1.0 : 0.0) : cv.num;
        vertConsts.push_back(ce);
      }
      desc.vertex.constantCount = vertConsts.size();
      desc.vertex.constants = vertConsts.data();
    }
    if (auto* bj = v->get("buffers"); bj && bj->isArray()) {
      vbufs.reserve(bj->arr.size());
      vattrs.reserve(bj->arr.size());
      for (const auto& b : bj->arr) {
        WGPUVertexBufferLayout layout = WGPU_VERTEX_BUFFER_LAYOUT_INIT;
        vattrs.emplace_back();
        if (b.isObject()) {
          layout.stepMode = parseVertexStepMode(b.getStr("stepMode", "vertex"));
          layout.arrayStride = b.getU64("arrayStride", 0);
          if (auto* aj = b.get("attributes"); aj && aj->isArray()) {
            for (const auto& a : aj->arr) {
              WGPUVertexAttribute attr = WGPU_VERTEX_ATTRIBUTE_INIT;
              attr.format = parseVertexFormat(a.getStr("format", "float32"));
              attr.offset = a.getU64("offset", 0);
              attr.shaderLocation = a.getU32("shaderLocation", 0);
              vattrs.back().push_back(attr);
            }
          }
          layout.attributeCount = vattrs.back().size();
          layout.attributes = vattrs.back().empty() ? nullptr : vattrs.back().data();
        } else {
          layout.stepMode = WGPUVertexStepMode_Undefined;
        }
        vbufs.push_back(layout);
      }
      desc.vertex.bufferCount = vbufs.size();
      desc.vertex.buffers = vbufs.data();
    }
  }

  // Primitive state
  if (auto* pr = j.get("primitive"); pr && pr->isObject()) {
    desc.primitive.topology = parsePrimitiveTopology(pr->getStr("topology", "triangle-list"));
    if (auto* sif = pr->get("stripIndexFormat"); sif && sif->isString()) {
      desc.primitive.stripIndexFormat = parseIndexFormat(sif->str);
    }
    desc.primitive.frontFace = parseFrontFace(pr->getStr("frontFace", "ccw"));
    desc.primitive.cullMode = parseCullMode(pr->getStr("cullMode", "none"));
    desc.primitive.unclippedDepth = pr->getBool("unclippedDepth", false);
  }

  // DepthStencil state
  WGPUDepthStencilState ds = WGPU_DEPTH_STENCIL_STATE_INIT;
  if (auto* dj = j.get("depthStencil"); dj && dj->isObject()) {
    ds.format = parseTextureFormat(dj->getStr("format", "depth24plus"));
    if (auto* dw = dj->get("depthWriteEnabled"); dw && dw->isBool()) {
      ds.depthWriteEnabled = dw->b ? WGPUOptionalBool_True : WGPUOptionalBool_False;
    }
    if (auto* dc = dj->get("depthCompare"); dc && dc->isString()) {
      ds.depthCompare = parseCompareFunction(dc->str);
    }
    auto parseStencilFace = [](const Json* fj, WGPUStencilFaceState& out) {
      if (!fj || !fj->isObject()) return;
      out.compare = parseCompareFunction(fj->getStr("compare", "always"));
      out.failOp = parseStencilOp(fj->getStr("failOp", "keep"));
      out.depthFailOp = parseStencilOp(fj->getStr("depthFailOp", "keep"));
      out.passOp = parseStencilOp(fj->getStr("passOp", "keep"));
    };
    parseStencilFace(dj->get("stencilFront"), ds.stencilFront);
    parseStencilFace(dj->get("stencilBack"), ds.stencilBack);
    ds.stencilReadMask = dj->getU32("stencilReadMask", 0xffffffffu);
    ds.stencilWriteMask = dj->getU32("stencilWriteMask", 0xffffffffu);
    ds.depthBias = dj->getI32("depthBias", 0);
    ds.depthBiasSlopeScale = static_cast<float>(dj->getNum("depthBiasSlopeScale", 0.0));
    ds.depthBiasClamp = static_cast<float>(dj->getNum("depthBiasClamp", 0.0));
    desc.depthStencil = &ds;
  }

  // Multisample state
  if (auto* ms = j.get("multisample"); ms && ms->isObject()) {
    desc.multisample.count = ms->getU32("count", 1);
    desc.multisample.mask = ms->getU32("mask", 0xffffffffu);
    desc.multisample.alphaToCoverageEnabled = ms->getBool("alphaToCoverageEnabled", false);
  }

  // Fragment state
  WGPUFragmentState frag = WGPU_FRAGMENT_STATE_INIT;
  std::string fragEp;
  std::vector<std::string> fragConstKeys;
  std::vector<WGPUConstantEntry> fragConsts;
  std::vector<WGPUColorTargetState> targets;
  std::vector<WGPUBlendState> blends;
  if (auto* fj = j.get("fragment"); fj && fj->isObject()) {
    fragEp = fj->getStr("entryPoint");
    frag.module = asHandle<WGPUShaderModule>(fj->getU64("module", 0));
    frag.entryPoint = svOpt(fragEp);
    if (auto* cj = fj->get("constants"); cj && cj->isObject()) {
      fragConstKeys.reserve(cj->obj.size());
      for (const auto& [k, cv] : cj->obj) {
        fragConstKeys.push_back(k);
        WGPUConstantEntry ce = WGPU_CONSTANT_ENTRY_INIT;
        ce.key = sv(fragConstKeys.back());
        ce.value = cv.isBool() ? (cv.b ? 1.0 : 0.0) : cv.num;
        fragConsts.push_back(ce);
      }
      frag.constantCount = fragConsts.size();
      frag.constants = fragConsts.data();
    }
    if (auto* tj = fj->get("targets"); tj && tj->isArray()) {
      targets.reserve(tj->arr.size());
      blends.reserve(tj->arr.size());
      for (const auto& t : tj->arr) {
        WGPUColorTargetState ct = WGPU_COLOR_TARGET_STATE_INIT;
        if (t.isObject()) {
          ct.format = parseTextureFormat(t.getStr("format", "rgba8unorm"));
          ct.writeMask = static_cast<WGPUColorWriteMask>(t.getU64("writeMask", WGPUColorWriteMask_All));
          if (auto* bl = t.get("blend"); bl && bl->isObject()) {
            WGPUBlendState bs = WGPU_BLEND_STATE_INIT;
            if (auto* c = bl->get("color"); c && c->isObject()) {
              bs.color.operation = parseBlendOp(c->getStr("operation", "add"));
              bs.color.srcFactor = parseBlendFactor(c->getStr("srcFactor", "one"));
              bs.color.dstFactor = parseBlendFactor(c->getStr("dstFactor", "zero"));
            }
            if (auto* a = bl->get("alpha"); a && a->isObject()) {
              bs.alpha.operation = parseBlendOp(a->getStr("operation", "add"));
              bs.alpha.srcFactor = parseBlendFactor(a->getStr("srcFactor", "one"));
              bs.alpha.dstFactor = parseBlendFactor(a->getStr("dstFactor", "zero"));
            }
            blends.push_back(bs);
            ct.blend = &blends.back();
          }
        }
        targets.push_back(ct);
      }
      frag.targetCount = targets.size();
      frag.targets = targets.data();
    }
    desc.fragment = &frag;
  }

  return toHandle(wgpuDeviceCreateRenderPipeline(asHandle<WGPUDevice>(deviceHandle), &desc));
}

ICICLE_API uint64_t icicle_wgpu_render_pipeline_get_bgl(uint64_t pipe, uint32_t index) {
  return pipe ? toHandle(wgpuRenderPipelineGetBindGroupLayout(asHandle<WGPURenderPipeline>(pipe), index)) : 0;
}

ICICLE_API void icicle_wgpu_render_pipeline_release(uint64_t pipe) {
  if (pipe) wgpuRenderPipelineRelease(asHandle<WGPURenderPipeline>(pipe));
}

// --- QuerySet ---
ICICLE_API uint64_t icicle_wgpu_device_create_query_set(
    uint64_t deviceHandle, const char* typeStr, uint32_t count, const char* label) {
  std::string lbl = label ? label : "";
  WGPUQuerySetDescriptor desc = WGPU_QUERY_SET_DESCRIPTOR_INIT;
  desc.label = sv(lbl);
  desc.type = parseQueryType(typeStr ? typeStr : "occlusion");
  desc.count = count;
  return toHandle(wgpuDeviceCreateQuerySet(asHandle<WGPUDevice>(deviceHandle), &desc));
}

ICICLE_API void icicle_wgpu_query_set_destroy(uint64_t qs) {
  if (qs) wgpuQuerySetDestroy(asHandle<WGPUQuerySet>(qs));
}

ICICLE_API void icicle_wgpu_query_set_release(uint64_t qs) {
  if (qs) wgpuQuerySetRelease(asHandle<WGPUQuerySet>(qs));
}

// --- Queue ---
ICICLE_API void icicle_wgpu_queue_write_buffer(
    uint64_t queueHandle, uint64_t bufHandle, uint64_t offset, const void* data, uint64_t size) {
  wgpuQueueWriteBuffer(
      asHandle<WGPUQueue>(queueHandle),
      asHandle<WGPUBuffer>(bufHandle),
      offset,
      data,
      static_cast<size_t>(size));
}

ICICLE_API void icicle_wgpu_queue_write_texture(
    uint64_t queueHandle,
    uint64_t texHandle,
    uint32_t mipLevel,
    uint32_t ox,
    uint32_t oy,
    uint32_t oz,
    const char* aspectStr,
    const void* data,
    uint64_t dataSize,
    uint64_t offset,
    uint32_t bytesPerRow,
    uint32_t rowsPerImage,
    uint32_t w,
    uint32_t h,
    uint32_t d) {
  WGPUTexelCopyTextureInfo dst = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
  dst.texture = asHandle<WGPUTexture>(texHandle);
  dst.mipLevel = mipLevel;
  dst.origin = {ox, oy, oz};
  dst.aspect = parseTextureAspect(aspectStr ? aspectStr : "all");

  WGPUTexelCopyBufferLayout layout = WGPU_TEXEL_COPY_BUFFER_LAYOUT_INIT;
  layout.offset = offset;
  layout.bytesPerRow = bytesPerRow == 0 ? WGPU_COPY_STRIDE_UNDEFINED : bytesPerRow;
  layout.rowsPerImage = rowsPerImage == 0 ? WGPU_COPY_STRIDE_UNDEFINED : rowsPerImage;

  WGPUExtent3D size = {w, h, d};
  wgpuQueueWriteTexture(
      asHandle<WGPUQueue>(queueHandle), &dst, data, static_cast<size_t>(dataSize), &layout, &size);
}

ICICLE_API void icicle_wgpu_queue_submit(
    uint64_t queueHandle, uint32_t count, const uint64_t* cmdBufHandles) {
  std::vector<WGPUCommandBuffer> bufs(count);
  for (uint32_t i = 0; i < count; ++i) bufs[i] = asHandle<WGPUCommandBuffer>(cmdBufHandles[i]);
  wgpuQueueSubmit(asHandle<WGPUQueue>(queueHandle), count, bufs.empty() ? nullptr : bufs.data());
}

ICICLE_API uint64_t icicle_wgpu_queue_on_submitted_work_done(uint64_t queueHandle) {
  auto* op = new AsyncOp();
  WGPUQueueWorkDoneCallbackInfo cb = WGPU_QUEUE_WORK_DONE_CALLBACK_INFO_INIT;
  cb.mode = WGPUCallbackMode_AllowSpontaneous;
  cb.callback = [](WGPUQueueWorkDoneStatus status, WGPUStringView msg, void* u1, void*) {
    auto* o = static_cast<AsyncOp*>(u1);
    o->status = static_cast<uint32_t>(status);
    o->message = fromSv(msg);
    o->ok = status == WGPUQueueWorkDoneStatus_Success;
    o->done.store(true, std::memory_order_release);
  };
  cb.userdata1 = op;
  wgpuQueueOnSubmittedWorkDone(asHandle<WGPUQueue>(queueHandle), cb);
  return toHandle(op);
}

ICICLE_API void icicle_wgpu_queue_release(uint64_t q) {
  if (q) wgpuQueueRelease(asHandle<WGPUQueue>(q));
}

// --- CommandEncoder ---
ICICLE_API uint64_t icicle_wgpu_device_create_command_encoder(
    uint64_t deviceHandle, const char* label) {
  std::string lbl = label ? label : "";
  WGPUCommandEncoderDescriptor desc = WGPU_COMMAND_ENCODER_DESCRIPTOR_INIT;
  desc.label = sv(lbl);
  return toHandle(wgpuDeviceCreateCommandEncoder(asHandle<WGPUDevice>(deviceHandle), &desc));
}

static WGPULoadOp decodeLoadOpCode(uint32_t code) {
  if (code == 1u) return WGPULoadOp_Clear;
  if (code == 2u) return WGPULoadOp_Load;
  return WGPULoadOp_Undefined;
}

static WGPUStoreOp decodeStoreOpCode(uint32_t code) {
  if (code == 1u) return WGPUStoreOp_Store;
  if (code == 2u) return WGPUStoreOp_Discard;
  return WGPUStoreOp_Undefined;
}

ICICLE_API uint64_t icicle_wgpu_encoder_begin_render_pass_bin(
    uint64_t encHandle, const uint8_t* buf, const char* label) {
  if (!encHandle || !buf) return 0;
  auto readU32 = [buf](size_t off) -> uint32_t {
    uint32_t v;
    std::memcpy(&v, buf + off, sizeof(v));
    return v;
  };
  auto readU64 = [buf](size_t off) -> uint64_t {
    uint64_t v;
    std::memcpy(&v, buf + off, sizeof(v));
    return v;
  };
  auto readF32 = [buf](size_t off) -> float {
    float v;
    std::memcpy(&v, buf + off, sizeof(v));
    return v;
  };
  auto readF64 = [buf](size_t off) -> double {
    double v;
    std::memcpy(&v, buf + off, sizeof(v));
    return v;
  };

  WGPURenderPassDescriptor desc = WGPU_RENDER_PASS_DESCRIPTOR_INIT;
  std::string lbl = label ? label : "";
  if (!lbl.empty()) desc.label = sv(lbl);

  uint32_t colorCount = readU32(0);
  uint32_t flags = readU32(4);
  desc.occlusionQuerySet = asHandle<WGPUQuerySet>(readU64(8));

  WGPUPassTimestampWrites ts = WGPU_PASS_TIMESTAMP_WRITES_INIT;
  if (flags & 2u) {
    ts.querySet = asHandle<WGPUQuerySet>(readU64(16));
    uint32_t b = readU32(24);
    uint32_t e = readU32(28);
    if (b != 0xffffffffu) ts.beginningOfPassWriteIndex = b;
    if (e != 0xffffffffu) ts.endOfPassWriteIndex = e;
    desc.timestampWrites = &ts;
  }

  WGPURenderPassDepthStencilAttachment depthAtt = WGPU_RENDER_PASS_DEPTH_STENCIL_ATTACHMENT_INIT;
  if (flags & 1u) {
    depthAtt.view = asHandle<WGPUTextureView>(readU64(32));
    float dcv = readF32(40);
    if (!std::isnan(dcv)) depthAtt.depthClearValue = dcv;
    depthAtt.stencilClearValue = readU32(44);
    uint32_t ops = readU32(48);
    depthAtt.depthLoadOp = decodeLoadOpCode(ops & 0xffu);
    depthAtt.depthStoreOp = decodeStoreOpCode((ops >> 8) & 0xffu);
    depthAtt.stencilLoadOp = decodeLoadOpCode((ops >> 16) & 0xffu);
    depthAtt.stencilStoreOp = decodeStoreOpCode((ops >> 24) & 0xffu);
    uint32_t ro = readU32(52);
    depthAtt.depthReadOnly = (ro & 1u) != 0;
    depthAtt.stencilReadOnly = (ro & 2u) != 0;
    desc.depthStencilAttachment = &depthAtt;
  }

  WGPURenderPassColorAttachment stackColors[8];
  std::vector<WGPURenderPassColorAttachment> heapColors;
  WGPURenderPassColorAttachment* colors = stackColors;
  if (colorCount > 8) {
    heapColors.resize(colorCount);
    colors = heapColors.data();
  }
  for (uint32_t i = 0; i < colorCount; ++i) {
    size_t base = 64u + static_cast<size_t>(i) * 64u;
    WGPURenderPassColorAttachment att = WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT;
    uint64_t viewH = readU64(base + 0);
    if (viewH != 0) {
      att.view = asHandle<WGPUTextureView>(viewH);
      att.resolveTarget = asHandle<WGPUTextureView>(readU64(base + 8));
      uint32_t depthSlice = readU32(base + 16);
      if (depthSlice != 0xffffffffu) att.depthSlice = depthSlice;
      uint32_t packedOps = readU32(base + 20);
      att.loadOp = decodeLoadOpCode(packedOps & 0xffu);
      att.storeOp = decodeStoreOpCode((packedOps >> 8) & 0xffu);
      if (packedOps & (1u << 16)) {
        att.clearValue = {
            readF64(base + 24),
            readF64(base + 32),
            readF64(base + 40),
            readF64(base + 48),
        };
      }
    }
    colors[i] = att;
  }
  desc.colorAttachmentCount = colorCount;
  desc.colorAttachments = colorCount > 0 ? colors : nullptr;

  return toHandle(wgpuCommandEncoderBeginRenderPass(asHandle<WGPUCommandEncoder>(encHandle), &desc));
}

ICICLE_API uint64_t icicle_wgpu_encoder_begin_compute_pass(
    uint64_t encHandle,
    const char* label,
    uint64_t tsQuerySet,
    uint32_t tsBeginIdx,
    uint32_t tsEndIdx) {
  std::string lbl = label ? label : "";
  WGPUComputePassDescriptor desc = WGPU_COMPUTE_PASS_DESCRIPTOR_INIT;
  desc.label = sv(lbl);
  WGPUPassTimestampWrites ts = WGPU_PASS_TIMESTAMP_WRITES_INIT;
  if (tsQuerySet) {
    ts.querySet = asHandle<WGPUQuerySet>(tsQuerySet);
    ts.beginningOfPassWriteIndex = tsBeginIdx;
    ts.endOfPassWriteIndex = tsEndIdx;
    desc.timestampWrites = &ts;
  }
  return toHandle(wgpuCommandEncoderBeginComputePass(asHandle<WGPUCommandEncoder>(encHandle), &desc));
}

ICICLE_API void icicle_wgpu_encoder_copy_buffer_to_buffer(
    uint64_t enc, uint64_t src, uint64_t srcOff, uint64_t dst, uint64_t dstOff, uint64_t size) {
  wgpuCommandEncoderCopyBufferToBuffer(
      asHandle<WGPUCommandEncoder>(enc),
      asHandle<WGPUBuffer>(src),
      srcOff,
      asHandle<WGPUBuffer>(dst),
      dstOff,
      size);
}

ICICLE_API void icicle_wgpu_encoder_copy_buffer_to_texture(
    uint64_t enc,
    uint64_t buf, uint64_t offset, uint32_t bpr, uint32_t rpi,
    uint64_t tex, uint32_t mip, uint32_t ox, uint32_t oy, uint32_t oz, const char* aspect,
    uint32_t w, uint32_t h, uint32_t d) {
  WGPUTexelCopyBufferInfo src = WGPU_TEXEL_COPY_BUFFER_INFO_INIT;
  src.buffer = asHandle<WGPUBuffer>(buf);
  src.layout.offset = offset;
  src.layout.bytesPerRow = bpr == 0 ? WGPU_COPY_STRIDE_UNDEFINED : bpr;
  src.layout.rowsPerImage = rpi == 0 ? WGPU_COPY_STRIDE_UNDEFINED : rpi;
  WGPUTexelCopyTextureInfo dst = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
  dst.texture = asHandle<WGPUTexture>(tex);
  dst.mipLevel = mip;
  dst.origin = {ox, oy, oz};
  dst.aspect = parseTextureAspect(aspect ? aspect : "all");
  WGPUExtent3D size = {w, h, d};
  wgpuCommandEncoderCopyBufferToTexture(asHandle<WGPUCommandEncoder>(enc), &src, &dst, &size);
}

ICICLE_API void icicle_wgpu_encoder_copy_texture_to_buffer(
    uint64_t enc,
    uint64_t tex, uint32_t mip, uint32_t ox, uint32_t oy, uint32_t oz, const char* aspect,
    uint64_t buf, uint64_t offset, uint32_t bpr, uint32_t rpi,
    uint32_t w, uint32_t h, uint32_t d) {
  WGPUTexelCopyTextureInfo src = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
  src.texture = asHandle<WGPUTexture>(tex);
  src.mipLevel = mip;
  src.origin = {ox, oy, oz};
  src.aspect = parseTextureAspect(aspect ? aspect : "all");
  WGPUTexelCopyBufferInfo dst = WGPU_TEXEL_COPY_BUFFER_INFO_INIT;
  dst.buffer = asHandle<WGPUBuffer>(buf);
  dst.layout.offset = offset;
  dst.layout.bytesPerRow = bpr == 0 ? WGPU_COPY_STRIDE_UNDEFINED : bpr;
  dst.layout.rowsPerImage = rpi == 0 ? WGPU_COPY_STRIDE_UNDEFINED : rpi;
  WGPUExtent3D size = {w, h, d};
  wgpuCommandEncoderCopyTextureToBuffer(asHandle<WGPUCommandEncoder>(enc), &src, &dst, &size);
}

ICICLE_API void icicle_wgpu_encoder_copy_texture_to_texture(
    uint64_t enc,
    uint64_t sTex, uint32_t sMip, uint32_t sx, uint32_t sy, uint32_t sz, const char* sAspect,
    uint64_t dTex, uint32_t dMip, uint32_t dx, uint32_t dy, uint32_t dz, const char* dAspect,
    uint32_t w, uint32_t h, uint32_t d) {
  WGPUTexelCopyTextureInfo src = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
  src.texture = asHandle<WGPUTexture>(sTex);
  src.mipLevel = sMip;
  src.origin = {sx, sy, sz};
  src.aspect = parseTextureAspect(sAspect ? sAspect : "all");
  WGPUTexelCopyTextureInfo dst = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
  dst.texture = asHandle<WGPUTexture>(dTex);
  dst.mipLevel = dMip;
  dst.origin = {dx, dy, dz};
  dst.aspect = parseTextureAspect(dAspect ? dAspect : "all");
  WGPUExtent3D size = {w, h, d};
  wgpuCommandEncoderCopyTextureToTexture(asHandle<WGPUCommandEncoder>(enc), &src, &dst, &size);
}

ICICLE_API void icicle_wgpu_encoder_clear_buffer(
    uint64_t enc, uint64_t buf, uint64_t offset, uint64_t size) {
  wgpuCommandEncoderClearBuffer(asHandle<WGPUCommandEncoder>(enc), asHandle<WGPUBuffer>(buf), offset, size);
}

ICICLE_API void icicle_wgpu_encoder_resolve_query_set(
    uint64_t enc, uint64_t qs, uint32_t first, uint32_t count, uint64_t dst, uint64_t dstOff) {
  wgpuCommandEncoderResolveQuerySet(
      asHandle<WGPUCommandEncoder>(enc),
      asHandle<WGPUQuerySet>(qs),
      first,
      count,
      asHandle<WGPUBuffer>(dst),
      dstOff);
}

ICICLE_API void icicle_wgpu_encoder_transition_textures(
    uint64_t enc,
    uint32_t readCount, const uint64_t* readHandles,
    uint32_t writeCount, const uint64_t* writeHandles) {
  std::vector<WGPUTexture> reads(readCount);
  for (uint32_t i = 0; i < readCount; ++i) reads[i] = asHandle<WGPUTexture>(readHandles[i]);
  std::vector<WGPUTexture> writes(writeCount);
  for (uint32_t i = 0; i < writeCount; ++i) writes[i] = asHandle<WGPUTexture>(writeHandles[i]);
  wgpuCommandEncoderTransitionTextures(
      asHandle<WGPUCommandEncoder>(enc),
      reads.size(), reads.empty() ? nullptr : reads.data(),
      writes.size(), writes.empty() ? nullptr : writes.data());
}

ICICLE_API void icicle_wgpu_encoder_push_debug_group(uint64_t enc, const char* label) {
  std::string l = label ? label : "";
  wgpuCommandEncoderPushDebugGroup(asHandle<WGPUCommandEncoder>(enc), sv(l));
}

ICICLE_API void icicle_wgpu_encoder_pop_debug_group(uint64_t enc) {
  wgpuCommandEncoderPopDebugGroup(asHandle<WGPUCommandEncoder>(enc));
}

ICICLE_API void icicle_wgpu_encoder_insert_debug_marker(uint64_t enc, const char* label) {
  std::string l = label ? label : "";
  wgpuCommandEncoderInsertDebugMarker(asHandle<WGPUCommandEncoder>(enc), sv(l));
}

ICICLE_API uint64_t icicle_wgpu_encoder_finish(uint64_t enc, const char* label) {
  std::string l = label ? label : "";
  WGPUCommandBufferDescriptor desc = WGPU_COMMAND_BUFFER_DESCRIPTOR_INIT;
  desc.label = sv(l);
  return toHandle(wgpuCommandEncoderFinish(asHandle<WGPUCommandEncoder>(enc), &desc));
}

ICICLE_API void icicle_wgpu_encoder_release(uint64_t enc) {
  if (enc) wgpuCommandEncoderRelease(asHandle<WGPUCommandEncoder>(enc));
}

ICICLE_API void icicle_wgpu_command_buffer_release(uint64_t cb) {
  if (cb) wgpuCommandBufferRelease(asHandle<WGPUCommandBuffer>(cb));
}

// --- ComputePassEncoder ---
ICICLE_API void icicle_wgpu_compute_pass_set_pipeline(uint64_t pass, uint64_t pipe) {
  wgpuComputePassEncoderSetPipeline(asHandle<WGPUComputePassEncoder>(pass), asHandle<WGPUComputePipeline>(pipe));
}

ICICLE_API void icicle_wgpu_compute_pass_set_bind_group(
    uint64_t pass, uint32_t idx, uint64_t bg, uint32_t dynCount, const uint32_t* dynOffsets) {
  wgpuComputePassEncoderSetBindGroup(
      asHandle<WGPUComputePassEncoder>(pass), idx, asHandle<WGPUBindGroup>(bg), dynCount, dynOffsets);
}

ICICLE_API void icicle_wgpu_compute_pass_dispatch(uint64_t pass, uint32_t x, uint32_t y, uint32_t z) {
  wgpuComputePassEncoderDispatchWorkgroups(asHandle<WGPUComputePassEncoder>(pass), x, y, z);
}

ICICLE_API void icicle_wgpu_compute_pass_dispatch_indirect(uint64_t pass, uint64_t buf, uint64_t off) {
  wgpuComputePassEncoderDispatchWorkgroupsIndirect(
      asHandle<WGPUComputePassEncoder>(pass), asHandle<WGPUBuffer>(buf), off);
}

ICICLE_API void icicle_wgpu_compute_pass_end(uint64_t pass) {
  wgpuComputePassEncoderEnd(asHandle<WGPUComputePassEncoder>(pass));
}

ICICLE_API void icicle_wgpu_compute_pass_release(uint64_t pass) {
  if (pass) wgpuComputePassEncoderRelease(asHandle<WGPUComputePassEncoder>(pass));
}

// --- RenderPassEncoder ---
ICICLE_API void icicle_wgpu_render_pass_set_pipeline(uint64_t pass, uint64_t pipe) {
  wgpuRenderPassEncoderSetPipeline(asHandle<WGPURenderPassEncoder>(pass), asHandle<WGPURenderPipeline>(pipe));
}

ICICLE_API void icicle_wgpu_render_pass_set_bind_group(
    uint64_t pass, uint32_t idx, uint64_t bg, uint32_t dynCount, const uint32_t* dynOffsets) {
  wgpuRenderPassEncoderSetBindGroup(
      asHandle<WGPURenderPassEncoder>(pass), idx, asHandle<WGPUBindGroup>(bg), dynCount, dynOffsets);
}

ICICLE_API void icicle_wgpu_render_pass_set_vertex_buffer(
    uint64_t pass, uint32_t slot, uint64_t buf, uint64_t off, uint64_t size) {
  wgpuRenderPassEncoderSetVertexBuffer(
      asHandle<WGPURenderPassEncoder>(pass), slot, asHandle<WGPUBuffer>(buf), off, size);
}

ICICLE_API void icicle_wgpu_render_pass_set_index_buffer(
    uint64_t pass, uint64_t buf, const char* fmt, uint64_t off, uint64_t size) {
  wgpuRenderPassEncoderSetIndexBuffer(
      asHandle<WGPURenderPassEncoder>(pass),
      asHandle<WGPUBuffer>(buf),
      parseIndexFormat(fmt ? fmt : "uint16"),
      off,
      size);
}

ICICLE_API void icicle_wgpu_render_pass_set_viewport(
    uint64_t pass, float x, float y, float w, float h, float minD, float maxD) {
  wgpuRenderPassEncoderSetViewport(asHandle<WGPURenderPassEncoder>(pass), x, y, w, h, minD, maxD);
}

ICICLE_API void icicle_wgpu_render_pass_set_scissor_rect(
    uint64_t pass, uint32_t x, uint32_t y, uint32_t w, uint32_t h) {
  wgpuRenderPassEncoderSetScissorRect(asHandle<WGPURenderPassEncoder>(pass), x, y, w, h);
}

ICICLE_API void icicle_wgpu_render_pass_set_blend_constant(
    uint64_t pass, double r, double g, double b, double a) {
  WGPUColor c = {r, g, b, a};
  wgpuRenderPassEncoderSetBlendConstant(asHandle<WGPURenderPassEncoder>(pass), &c);
}

ICICLE_API void icicle_wgpu_render_pass_set_stencil_reference(uint64_t pass, uint32_t ref) {
  wgpuRenderPassEncoderSetStencilReference(asHandle<WGPURenderPassEncoder>(pass), ref);
}

ICICLE_API void icicle_wgpu_render_pass_draw(
    uint64_t pass, uint32_t vc, uint32_t ic, uint32_t fv, uint32_t fi) {
  wgpuRenderPassEncoderDraw(asHandle<WGPURenderPassEncoder>(pass), vc, ic, fv, fi);
}

ICICLE_API void icicle_wgpu_render_pass_draw_indexed(
    uint64_t pass, uint32_t ic, uint32_t instc, uint32_t fi, int32_t bv, uint32_t finst) {
  wgpuRenderPassEncoderDrawIndexed(asHandle<WGPURenderPassEncoder>(pass), ic, instc, fi, bv, finst);
}

ICICLE_API void icicle_wgpu_render_pass_draw_indirect(uint64_t pass, uint64_t buf, uint64_t off) {
  wgpuRenderPassEncoderDrawIndirect(asHandle<WGPURenderPassEncoder>(pass), asHandle<WGPUBuffer>(buf), off);
}

ICICLE_API void icicle_wgpu_render_pass_draw_indexed_indirect(uint64_t pass, uint64_t buf, uint64_t off) {
  wgpuRenderPassEncoderDrawIndexedIndirect(asHandle<WGPURenderPassEncoder>(pass), asHandle<WGPUBuffer>(buf), off);
}

ICICLE_API void icicle_wgpu_render_pass_multi_draw_indirect(
    uint64_t pass, uint64_t buf, uint64_t off, uint32_t maxCount, uint64_t countBuf, uint64_t countOff) {
  if (countBuf) {
    wgpuRenderPassEncoderMultiDrawIndirectCount(
        asHandle<WGPURenderPassEncoder>(pass),
        asHandle<WGPUBuffer>(buf),
        off,
        asHandle<WGPUBuffer>(countBuf),
        countOff,
        maxCount);
  } else {
    wgpuRenderPassEncoderMultiDrawIndirect(
        asHandle<WGPURenderPassEncoder>(pass), asHandle<WGPUBuffer>(buf), off, maxCount);
  }
}

ICICLE_API void icicle_wgpu_render_pass_multi_draw_indexed_indirect(
    uint64_t pass, uint64_t buf, uint64_t off, uint32_t maxCount, uint64_t countBuf, uint64_t countOff) {
  if (countBuf) {
    wgpuRenderPassEncoderMultiDrawIndexedIndirectCount(
        asHandle<WGPURenderPassEncoder>(pass),
        asHandle<WGPUBuffer>(buf),
        off,
        asHandle<WGPUBuffer>(countBuf),
        countOff,
        maxCount);
  } else {
    wgpuRenderPassEncoderMultiDrawIndexedIndirect(
        asHandle<WGPURenderPassEncoder>(pass), asHandle<WGPUBuffer>(buf), off, maxCount);
  }
}

ICICLE_API void icicle_wgpu_render_pass_execute_bundles(
    uint64_t pass, uint32_t count, const uint64_t* bundleHandles) {
  std::vector<WGPURenderBundle> bundles(count);
  for (uint32_t i = 0; i < count; ++i) bundles[i] = asHandle<WGPURenderBundle>(bundleHandles[i]);
  wgpuRenderPassEncoderExecuteBundles(
      asHandle<WGPURenderPassEncoder>(pass), count, bundles.empty() ? nullptr : bundles.data());
}

ICICLE_API void icicle_wgpu_render_pass_begin_occlusion_query(uint64_t pass, uint32_t idx) {
  wgpuRenderPassEncoderBeginOcclusionQuery(asHandle<WGPURenderPassEncoder>(pass), idx);
}

ICICLE_API void icicle_wgpu_render_pass_end_occlusion_query(uint64_t pass) {
  wgpuRenderPassEncoderEndOcclusionQuery(asHandle<WGPURenderPassEncoder>(pass));
}

ICICLE_API void icicle_wgpu_render_pass_end(uint64_t pass) {
  wgpuRenderPassEncoderEnd(asHandle<WGPURenderPassEncoder>(pass));
}

ICICLE_API void icicle_wgpu_render_pass_release(uint64_t pass) {
  if (pass) wgpuRenderPassEncoderRelease(asHandle<WGPURenderPassEncoder>(pass));
}

// --- RenderBundleEncoder & RenderBundle ---
ICICLE_API uint64_t icicle_wgpu_device_create_render_bundle_encoder(
    uint64_t deviceHandle, const char* descJson) {
  Json j;
  if (!parseJson(descJson, j)) return 0;
  std::string lbl = j.getStr("label");
  std::vector<WGPUTextureFormat> colorFormats;
  if (auto* cf = j.get("colorFormats"); cf && cf->isArray()) {
    for (const auto& it : cf->arr) {
      colorFormats.push_back(it.isString() ? parseTextureFormat(it.str) : WGPUTextureFormat_Undefined);
    }
  }
  WGPURenderBundleEncoderDescriptor desc = WGPU_RENDER_BUNDLE_ENCODER_DESCRIPTOR_INIT;
  desc.label = sv(lbl);
  desc.colorFormatCount = colorFormats.size();
  desc.colorFormats = colorFormats.empty() ? nullptr : colorFormats.data();
  if (auto* ds = j.get("depthStencilFormat"); ds && ds->isString()) {
    desc.depthStencilFormat = parseTextureFormat(ds->str);
  }
  desc.sampleCount = j.getU32("sampleCount", 1);
  desc.depthReadOnly = j.getBool("depthReadOnly", false);
  desc.stencilReadOnly = j.getBool("stencilReadOnly", false);
  return toHandle(wgpuDeviceCreateRenderBundleEncoder(asHandle<WGPUDevice>(deviceHandle), &desc));
}

ICICLE_API void icicle_wgpu_rbe_set_pipeline(uint64_t rbe, uint64_t pipe) {
  wgpuRenderBundleEncoderSetPipeline(asHandle<WGPURenderBundleEncoder>(rbe), asHandle<WGPURenderPipeline>(pipe));
}
ICICLE_API void icicle_wgpu_rbe_set_bind_group(
    uint64_t rbe, uint32_t idx, uint64_t bg, uint32_t dynCount, const uint32_t* dynOffsets) {
  wgpuRenderBundleEncoderSetBindGroup(
      asHandle<WGPURenderBundleEncoder>(rbe), idx, asHandle<WGPUBindGroup>(bg), dynCount, dynOffsets);
}
ICICLE_API void icicle_wgpu_rbe_set_vertex_buffer(
    uint64_t rbe, uint32_t slot, uint64_t buf, uint64_t off, uint64_t size) {
  wgpuRenderBundleEncoderSetVertexBuffer(
      asHandle<WGPURenderBundleEncoder>(rbe), slot, asHandle<WGPUBuffer>(buf), off, size);
}
ICICLE_API void icicle_wgpu_rbe_set_index_buffer(
    uint64_t rbe, uint64_t buf, const char* fmt, uint64_t off, uint64_t size) {
  wgpuRenderBundleEncoderSetIndexBuffer(
      asHandle<WGPURenderBundleEncoder>(rbe), asHandle<WGPUBuffer>(buf), parseIndexFormat(fmt ? fmt : "uint16"), off, size);
}
ICICLE_API void icicle_wgpu_rbe_draw(
    uint64_t rbe, uint32_t vc, uint32_t ic, uint32_t fv, uint32_t fi) {
  wgpuRenderBundleEncoderDraw(asHandle<WGPURenderBundleEncoder>(rbe), vc, ic, fv, fi);
}
ICICLE_API void icicle_wgpu_rbe_draw_indexed(
    uint64_t rbe, uint32_t ic, uint32_t instc, uint32_t fi, int32_t bv, uint32_t finst) {
  wgpuRenderBundleEncoderDrawIndexed(asHandle<WGPURenderBundleEncoder>(rbe), ic, instc, fi, bv, finst);
}
ICICLE_API uint64_t icicle_wgpu_rbe_finish(uint64_t rbe, const char* label) {
  std::string l = label ? label : "";
  WGPURenderBundleDescriptor desc = WGPU_RENDER_BUNDLE_DESCRIPTOR_INIT;
  desc.label = sv(l);
  return toHandle(wgpuRenderBundleEncoderFinish(asHandle<WGPURenderBundleEncoder>(rbe), &desc));
}
ICICLE_API void icicle_wgpu_rbe_release(uint64_t rbe) {
  if (rbe) wgpuRenderBundleEncoderRelease(asHandle<WGPURenderBundleEncoder>(rbe));
}
ICICLE_API void icicle_wgpu_rb_release(uint64_t rb) {
  if (rb) wgpuRenderBundleRelease(asHandle<WGPURenderBundle>(rb));
}

// --- Surface (GPUCanvasContext) ---
ICICLE_API uint64_t icicle_wgpu_create_surface(
    uint64_t instHandle, const char* kindStr, const char* displayHex, const char* windowHex) {
  auto inst = asHandle<WGPUInstance>(instHandle);
  std::string kind = kindStr ? kindStr : "";
  WGPUSurfaceDescriptor desc = WGPU_SURFACE_DESCRIPTOR_INIT;
#if defined(_WIN32)
  uint64_t hwnd = 0;
  if (kind != "win32" || !parseHexHandle(windowHex ? windowHex : "", &hwnd)) {
    setErr("createCanvasContext: expected a win32 window with a non-zero hex handle");
    return 0;
  }
  WGPUSurfaceSourceWindowsHWND src = WGPU_SURFACE_SOURCE_WINDOWS_HWND_INIT;
  src.hinstance = GetModuleHandleW(nullptr);
  src.hwnd = reinterpret_cast<void*>(static_cast<uintptr_t>(hwnd));
  desc.nextInChain = &src.chain;
#else
  uint64_t display = 0;
  uint64_t xwindow = 0;
  if (kind != "x11" ||
      !parseHexHandle(displayHex ? displayHex : "", &display) ||
      !parseHexHandle(windowHex ? windowHex : "", &xwindow)) {
    setErr("createCanvasContext: expected an x11 window with non-zero hex handles");
    return 0;
  }
  WGPUSurfaceSourceXlibWindow src = WGPU_SURFACE_SOURCE_XLIB_WINDOW_INIT;
  src.display = reinterpret_cast<void*>(static_cast<uintptr_t>(display));
  src.window = xwindow;
  desc.nextInChain = &src.chain;
#endif
  WGPUSurface surface = wgpuInstanceCreateSurface(inst, &desc);
  if (!surface) {
    setErr("createCanvasContext: failed to create Vulkan surface");
    return 0;
  }
  auto* st = new SurfaceState();
  st->surface = surface;
  return toHandle(st);
}

ICICLE_API int32_t icicle_wgpu_surface_configure(
    uint64_t surfStateHandle,
    uint64_t deviceHandle,
    uint64_t deviceStateHandle,
    const char* formatStr,
    uint64_t usageVal,
    uint32_t width,
    uint32_t height,
    const char* presentModeStr,
    const char* viewFormatsJson) {
  auto* st = asHandle<SurfaceState*>(surfStateHandle);
  if (!st || !st->surface) {
    setErr("configure: surface has been destroyed");
    return 0;
  }
  if (width == 0 || height == 0) {
    setErr("configure: width and height must be non-zero");
    return 0;
  }
  auto* devState = asHandle<DeviceState*>(deviceStateHandle);
  if (!devState || !devState->adapter) {
    setErr("configure: invalid device");
    return 0;
  }

  WGPUSurfaceCapabilities caps = WGPU_SURFACE_CAPABILITIES_INIT;
  if (wgpuSurfaceGetCapabilities(st->surface, devState->adapter, &caps) != WGPUStatus_Success) {
    setErr("configure: failed to query surface capabilities");
    return 0;
  }

  WGPUPresentMode reqMode = parsePresentMode(presentModeStr ? presentModeStr : "fifo");
  WGPUPresentMode mode = WGPUPresentMode_Fifo;
  if (containsItem(caps.presentModes, caps.presentModeCount, reqMode)) mode = reqMode;
  else if (containsItem(caps.presentModes, caps.presentModeCount, WGPUPresentMode_Fifo)) mode = WGPUPresentMode_Fifo;
  else if (caps.presentModeCount > 0) mode = caps.presentModes[0];

  WGPUCompositeAlphaMode alphaMode = WGPUCompositeAlphaMode_Auto;
  if (containsItem(caps.alphaModes, caps.alphaModeCount, WGPUCompositeAlphaMode_Opaque)) {
    alphaMode = WGPUCompositeAlphaMode_Opaque;
  } else if (caps.alphaModeCount > 0) {
    alphaMode = caps.alphaModes[0];
  }

  WGPUTextureUsage usage = static_cast<WGPUTextureUsage>(usageVal);
  if (caps.usages != WGPUTextureUsage_None) usage &= caps.usages;
  wgpuSurfaceCapabilitiesFreeMembers(caps);

  st->viewFormats.clear();
  if (viewFormatsJson && viewFormatsJson[0] != '\0') {
    Json vf;
    if (parseJson(viewFormatsJson, vf) && vf.isArray()) {
      for (const auto& it : vf.arr) {
        if (it.isString()) st->viewFormats.push_back(parseTextureFormat(it.str));
      }
    }
  }

  if (st->currentTex) {
    wgpuTextureRelease(st->currentTex);
    st->currentTex = nullptr;
  }
  auto newDevice = asHandle<WGPUDevice>(deviceHandle);
  if (newDevice != st->device) {
    if (newDevice) wgpuDeviceAddRef(newDevice);
    if (st->device) wgpuDeviceRelease(st->device);
    st->device = newDevice;
  }
  st->config = WGPU_SURFACE_CONFIGURATION_INIT;
  st->config.device = st->device;
  st->config.format = parseTextureFormat(formatStr ? formatStr : "bgra8unorm");
  st->config.usage = usage;
  st->config.width = width;
  st->config.height = height;
  st->config.presentMode = mode;
  st->config.alphaMode = alphaMode;
  st->config.viewFormatCount = st->viewFormats.size();
  st->config.viewFormats = st->viewFormats.empty() ? nullptr : st->viewFormats.data();
  st->configured = true;
  st->needsReconfigure = false;
  wgpuSurfaceConfigure(st->surface, &st->config);
  return 1;
}

ICICLE_API const char* icicle_wgpu_surface_get_current_texture(uint64_t surfStateHandle) {
  auto* st = asHandle<SurfaceState*>(surfStateHandle);
  if (!st || !st->surface) {
    setErr("getCurrentTexture: surface has been destroyed");
    return nullptr;
  }
  if (!st->configured) {
    setErr("getCurrentTexture: context is not configured");
    return nullptr;
  }
  if (!st->currentTex) {
    if (st->needsReconfigure) {
      wgpuSurfaceConfigure(st->surface, &st->config);
      st->needsReconfigure = false;
    }
    WGPUSurfaceTexture tex = WGPU_SURFACE_TEXTURE_INIT;
    for (int attempt = 0; attempt < 2; ++attempt) {
      wgpuSurfaceGetCurrentTexture(st->surface, &tex);
      if (tex.status == WGPUSurfaceGetCurrentTextureStatus_SuccessOptimal) break;
      if (tex.status == WGPUSurfaceGetCurrentTextureStatus_SuccessSuboptimal) {
        st->needsReconfigure = true;
        break;
      }
      if (tex.texture) {
        wgpuTextureRelease(tex.texture);
        tex.texture = nullptr;
      }
      if (attempt == 0) {
        wgpuSurfaceConfigure(st->surface, &st->config);
      }
    }
    if (!tex.texture) {
      setErr("getCurrentTexture: failed to acquire surface texture");
      return nullptr;
    }
    st->currentTex = tex.texture;
  }
  std::ostringstream os;
  os << "{"
     << "\"handle\":" << jsonEscape(fmtHex(toHandle(st->currentTex))) << ","
     << "\"width\":" << wgpuTextureGetWidth(st->currentTex) << ","
     << "\"height\":" << wgpuTextureGetHeight(st->currentTex) << ","
     << "\"format\":" << jsonEscape(textureFormatToStr(wgpuTextureGetFormat(st->currentTex))) << ","
     << "\"usage\":" << static_cast<uint64_t>(wgpuTextureGetUsage(st->currentTex))
     << "}";
  return retJson(os.str());
}

ICICLE_API int32_t icicle_wgpu_surface_present(uint64_t surfStateHandle) {
  auto* st = asHandle<SurfaceState*>(surfStateHandle);
  if (!st || !st->surface) return 0;
  WGPUStatus status = wgpuSurfacePresent(st->surface);
  if (st->currentTex) {
    wgpuTextureRelease(st->currentTex);
    st->currentTex = nullptr;
  }
  return status == WGPUStatus_Success ? 1 : 0;
}

ICICLE_API void icicle_wgpu_surface_unconfigure(uint64_t surfStateHandle) {
  auto* st = asHandle<SurfaceState*>(surfStateHandle);
  if (!st) return;
  if (st->currentTex) {
    wgpuTextureRelease(st->currentTex);
    st->currentTex = nullptr;
  }
  if (st->configured && st->surface) {
    wgpuSurfaceUnconfigure(st->surface);
  }
  st->configured = false;
  st->needsReconfigure = false;
  if (st->device) {
    wgpuDeviceRelease(st->device);
    st->device = nullptr;
  }
  st->config.device = nullptr;
}

ICICLE_API void icicle_wgpu_surface_destroy(uint64_t surfStateHandle) {
  auto* st = asHandle<SurfaceState*>(surfStateHandle);
  if (!st) return;
  icicle_wgpu_surface_unconfigure(surfStateHandle);
  if (st->surface) {
    wgpuSurfaceRelease(st->surface);
    st->surface = nullptr;
  }
  delete st;
}

}  // extern "C"
