#include "upscaler_common.h"

#include "dynlib.h"

#include <cstdlib>
#include <sstream>

namespace icicle::desktop {
namespace {

struct DirectSrApi {
  DynLibHandle lib = nullptr;
  std::string loadedPath;
};

bool tryLoadDirectSr(DirectSrApi& api, std::string& reasonOut) {
#if defined(_WIN32)
  const char* envLib = std::getenv("ICICLE_DIRECTSR_DLL");
  const char* envSha = std::getenv("ICICLE_DIRECTSR_SHA256");
  if (!envLib || envLib[0] == '\0') {
    reasonOut = "No pinned external DirectSR DLL configured (set ICICLE_DIRECTSR_DLL + ICICLE_DIRECTSR_SHA256)";
    return false;
  }
  std::string canonical;
  std::string sha;
  if (!verifyTrustedSharedLibrary(
          "DirectSR", "ICICLE_DIRECTSR_SHA256",
          envLib, envSha ? std::string(envSha) : std::string(), canonical, sha, reasonOut)) {
    return false;
  }
  api.lib = openDynLib(canonical.c_str());
  if (!api.lib) {
    reasonOut = "Failed to load verified DirectSR library (" + canonical + "): " + lastDynLibError();
    return false;
  }
  api.loadedPath = canonical;
  return true;
#else
  (void)api;
  reasonOut = "Microsoft DirectSR is Windows DX12-only; falling back to WGSL FSR";
  return false;
#endif
}

std::string summarizeDirectSrHardware(const VulkanProbeReport& vk, bool& hardwareMatchOut) {
  hardwareMatchOut = false;
#if defined(_WIN32)
  for (const auto& d : vk.devices) {
    if (d.deviceType == "cpu") continue;
    hardwareMatchOut = true;
    std::ostringstream os;
    os << d.deviceName << " (DX12 / Vulkan " << d.apiVersion << ")";
    return os.str();
  }
  return "No hardware GPU detected for DirectSR";
#else
  (void)vk;
  return "Non-Windows host (DirectSR requires Windows DX12)";
#endif
}

class DirectSrContext final : public INativeUpscalerContext {
 public:
  DirectSrContext(DirectSrApi api, UpscalerCreateParams params)
      : api_(std::move(api)), params_(std::move(params)) {}

  ~DirectSrContext() override {
    if (api_.lib) {
      closeDynLib(api_.lib);
      api_.lib = nullptr;
    }
  }

  UpscalerEvaluateResult evaluate(const UpscalerEvaluateParams& params) override {
    // DirectSR expects camera jitter (inverted sign from canonical geometry offset) and render-pixel MV scale (1, 1).
    const float cameraJitterX = -params.jitterX;
    const float cameraJitterY = -params.jitterY;
    const float mvScaleX = params.motionScaleX;
    const float mvScaleY = params.motionScaleY;
    (void)cameraJitterX;
    (void)cameraJitterY;
    (void)mvScaleX;
    (void)mvScaleY;
    (void)params_;
    return UpscalerEvaluateResult{
        true,
        false,
        "DirectSR library loaded; awaiting native D3D12 shared-texture interop binding",
    };
  }

 private:
  DirectSrApi api_;
  UpscalerCreateParams params_;
};

class DirectSrBackend final : public INativeUpscalerBackend {
 public:
  std::string kind() const override { return "directsr"; }

  UpscalerProbeEntry probe(const VulkanProbeReport& vk) const override {
    UpscalerProbeEntry e{};
    e.kind = "directsr";
    e.displayName = "Microsoft DirectSR (DX12)";
    e.libraryName = "DirectSR.dll";
    e.jitterSign = -1;       // DirectSR expects camera jitter (opposite of geometry shift).
    e.mipBiasOffset = -1.0;  // DirectSR recommends -log2(scale) - 1.0.
    e.mvScaleMode = "pixels";
    e.temporal = true;
    e.supportsDynamicResolution = true;
    e.supportsReactiveMask = true;
    e.supportsExposureTexture = true;
    e.supportsAutoExposure = true;
    e.supportsSharpness = false;
    e.preservesAlpha = false;
    e.requiresCameraParams = true;
    e.hardwareDetails = summarizeDirectSrHardware(vk, e.hardwareMatch);
    if (!e.hardwareMatch) {
      e.available = false;
      e.reason = e.hardwareDetails;
      return e;
    }

    DirectSrApi api{};
    std::string reason;
    if (tryLoadDirectSr(api, reason)) {
      e.libraryPath = api.loadedPath;
      e.available = e.hardwareMatch;
      e.reason = e.available
          ? "Ready (" + api.loadedPath + ")"
          : "DirectSR.dll loaded but no compatible DX12 GPU was detected";
      closeDynLib(api.lib);
    } else {
      e.available = false;
      e.reason = reason;
    }
    return e;
  }

  std::unique_ptr<INativeUpscalerContext> createContext(
      const UpscalerCreateParams& params, std::string& errorOut) const override {
    DirectSrApi api{};
    if (!tryLoadDirectSr(api, errorOut)) return nullptr;
    return std::make_unique<DirectSrContext>(std::move(api), params);
  }
};

}  // namespace

std::unique_ptr<INativeUpscalerBackend> createDirectSrBackend() {
  return std::make_unique<DirectSrBackend>();
}

}  // namespace icicle::desktop
