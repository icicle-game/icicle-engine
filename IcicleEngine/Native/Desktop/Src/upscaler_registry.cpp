#include "upscaler_common.h"

#include <mutex>
#include <unordered_map>

namespace icicle::desktop {
namespace {

#ifndef __APPLE__
class UnsupportedMetalFxBackend final : public INativeUpscalerBackend {
 public:
  std::string kind() const override { return "metalfx"; }

  UpscalerProbeEntry probe(const VulkanProbeReport& /*vk*/) const override {
    UpscalerProbeEntry e{};
    e.kind = "metalfx";
    e.displayName = "Apple MetalFX";
    e.available = false;
    e.reason = "MetalFX is only available on macOS with Metal 3+";
    e.libraryName = "MetalFX.framework";
    e.hardwareMatch = false;
    e.jitterSign = 1;
    e.mipBiasOffset = 0.0;
    e.mvScaleMode = "pixels";
    e.temporal = true;
    e.supportsDynamicResolution = true;
    e.supportsReactiveMask = true;
    e.supportsExposureTexture = true;
    e.supportsAutoExposure = true;
    e.supportsSharpness = false;
    e.preservesAlpha = false;
    e.requiresCameraParams = false;
    e.hardwareDetails = "Non-macOS host";
    return e;
  }

  std::unique_ptr<INativeUpscalerContext> createContext(
      const UpscalerCreateParams& /*params*/, std::string& errorOut) const override {
    errorOut = "MetalFX is only available on macOS";
    return nullptr;
  }
};
#endif

std::vector<std::unique_ptr<INativeUpscalerBackend>>& registryBackends() {
  static std::vector<std::unique_ptr<INativeUpscalerBackend>> backends = [] {
    std::vector<std::unique_ptr<INativeUpscalerBackend>> list;
    // Priority order matches cross-vendor auto selection: DLSS -> XeSS -> FSR 4 -> FSR 3 -> DirectSR -> MetalFX.
    list.push_back(createDlssBackend());
    list.push_back(createXeSSBackend());
    list.push_back(createFsr4Backend());
    list.push_back(createFsr3Backend());
    list.push_back(createDirectSrBackend());
    list.push_back(createMetalFxBackend());
    return list;
  }();
  return backends;
}

std::mutex g_contextsMutex;
uint64_t g_nextContextId = 1;
std::unordered_map<uint64_t, std::shared_ptr<INativeUpscalerContext>> g_contexts;

std::string currentPlatformName() {
#if defined(_WIN32)
  return "win32";
#elif defined(__APPLE__)
  return "darwin";
#else
  return "linux";
#endif
}

}  // namespace

#ifndef __APPLE__
std::unique_ptr<INativeUpscalerBackend> createMetalFxBackend() {
  return std::make_unique<UnsupportedMetalFxBackend>();
}
#endif

UpscalerProbeReport probeAllUpscalers() {
  VulkanProbeReport vk = probeVulkanDevices();
  UpscalerProbeReport report{};
  report.platform = currentPlatformName();
  for (const auto& backend : registryBackends()) {
    UpscalerProbeEntry entry = backend->probe(vk);
    if (entry.available && report.preferredNative.empty()) {
      report.preferredNative = entry.kind;
    }
    report.backends.push_back(std::move(entry));
  }
  return report;
}

uint64_t createNativeUpscalerContext(const UpscalerCreateParams& params, std::string& errorOut) {
  for (const auto& backend : registryBackends()) {
    if (backend->kind() == params.kind) {
      auto ctx = backend->createContext(params, errorOut);
      if (!ctx) return 0;
      std::lock_guard<std::mutex> lock(g_contextsMutex);
      uint64_t id = g_nextContextId++;
      g_contexts[id] = std::shared_ptr<INativeUpscalerContext>(std::move(ctx));
      return id;
    }
  }
  errorOut = "Unknown native upscaler backend: " + params.kind;
  return 0;
}

UpscalerEvaluateResult evaluateNativeUpscalerContext(
    uint64_t contextId, const UpscalerEvaluateParams& params) {
  std::shared_ptr<INativeUpscalerContext> ctx;
  {
    std::lock_guard<std::mutex> lock(g_contextsMutex);
    auto it = g_contexts.find(contextId);
    if (it != g_contexts.end()) ctx = it->second;
  }
  if (!ctx) {
    return UpscalerEvaluateResult{false, false, "Unknown native upscaler context id"};
  }
  return ctx->evaluate(params);
}

bool destroyNativeUpscalerContext(uint64_t contextId) {
  std::shared_ptr<INativeUpscalerContext> owned;
  {
    std::lock_guard<std::mutex> lock(g_contextsMutex);
    auto it = g_contexts.find(contextId);
    if (it == g_contexts.end()) return false;
    owned = std::move(it->second);
    g_contexts.erase(it);
  }
  return owned != nullptr;
}

}  // namespace icicle::desktop
