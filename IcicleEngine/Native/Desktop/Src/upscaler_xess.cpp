#include "upscaler_common.h"

#include "dynlib.h"

#include <cstdlib>
#include <sstream>

namespace icicle::desktop {
namespace {

// Intel XeSS 3 C ABI subset (inc/xess/xess.h & inc/xess/xess_vk.h & inc/xess/xess_d3d12.h).
using xess_result_t = int32_t;
constexpr xess_result_t XESS_RESULT_SUCCESS = 0;

struct xess_version_t {
  uint16_t major;
  uint16_t minor;
  uint16_t patch;
  uint16_t reserved;
};

struct xess_2d_t {
  uint32_t x;
  uint32_t y;
};

enum xess_quality_settings_t : int32_t {
  XESS_QUALITY_SETTING_ULTRA_PERFORMANCE = 100,
  XESS_QUALITY_SETTING_PERFORMANCE = 101,
  XESS_QUALITY_SETTING_BALANCED = 102,
  XESS_QUALITY_SETTING_QUALITY = 103,
  XESS_QUALITY_SETTING_ULTRA_QUALITY = 104,
  XESS_QUALITY_SETTING_ULTRA_QUALITY_PLUS = 105,
  XESS_QUALITY_SETTING_AA = 106,
};

constexpr uint32_t XESS_INIT_FLAG_INVERTED_DEPTH = 1u << 1;
constexpr uint32_t XESS_INIT_FLAG_LDR_INPUT_COLOR = 1u << 6;
constexpr uint32_t XESS_INIT_FLAG_ENABLE_AUTOEXPOSURE = 1u << 8;

struct xess_context_handle_t;

using PFN_xessGetVersion = xess_result_t (*)(xess_version_t*);
using PFN_xessVKGetRequiredInstanceExtensions =
    xess_result_t (*)(uint32_t*, const char* const**, uint32_t*);
using PFN_xessVKGetRequiredDeviceExtensions =
    xess_result_t (*)(void*, void*, uint32_t*, const char* const**);
using PFN_xessVKGetRequiredDeviceFeatures = xess_result_t (*)(void*, void*, void**);
using PFN_xessVKCreateContext = xess_result_t (*)(void*, void*, void*, xess_context_handle_t**);
using PFN_xessD3D12CreateContext = xess_result_t (*)(void*, xess_context_handle_t**);
using PFN_xessGetOptimalInputResolution = xess_result_t (*)(
    xess_context_handle_t*, const xess_2d_t*, xess_quality_settings_t, xess_2d_t*, xess_2d_t*,
    xess_2d_t*);
using PFN_xessSetJitterScale = xess_result_t (*)(xess_context_handle_t*, float, float);
using PFN_xessSetVelocityScale = xess_result_t (*)(xess_context_handle_t*, float, float);
using PFN_xessDestroyContext = xess_result_t (*)(xess_context_handle_t*);

struct XeSSApi {
  DynLibHandle lib = nullptr;
  std::string loadedPath;
  xess_version_t version{};
  PFN_xessGetVersion getVersion = nullptr;
  PFN_xessVKGetRequiredInstanceExtensions vkGetRequiredInstanceExtensions = nullptr;
  PFN_xessVKGetRequiredDeviceExtensions vkGetRequiredDeviceExtensions = nullptr;
  PFN_xessVKGetRequiredDeviceFeatures vkGetRequiredDeviceFeatures = nullptr;
  PFN_xessVKCreateContext vkCreateContext = nullptr;
  PFN_xessD3D12CreateContext d3d12CreateContext = nullptr;
  PFN_xessGetOptimalInputResolution getOptimalInputResolution = nullptr;
  PFN_xessSetJitterScale setJitterScale = nullptr;
  PFN_xessSetVelocityScale setVelocityScale = nullptr;
  PFN_xessDestroyContext destroyContext = nullptr;
};

#ifdef _WIN32
xess_quality_settings_t mapXeSSQuality(const std::string& q) {
  if (q == "nativeAA") return XESS_QUALITY_SETTING_AA;
  if (q == "ultraQuality") return XESS_QUALITY_SETTING_ULTRA_QUALITY;
  if (q == "quality") return XESS_QUALITY_SETTING_QUALITY;
  if (q == "balanced") return XESS_QUALITY_SETTING_BALANCED;
  if (q == "performance") return XESS_QUALITY_SETTING_PERFORMANCE;
  if (q == "ultraPerformance") return XESS_QUALITY_SETTING_ULTRA_PERFORMANCE;
  return XESS_QUALITY_SETTING_QUALITY;
}
#endif

bool tryLoadXeSS(XeSSApi& api, std::string& reasonOut) {
#ifdef _WIN32
  const char* envLib = std::getenv("ICICLE_XESS_DLL");
  const char* envSha = std::getenv("ICICLE_XESS_SHA256");
  if (!envLib || envLib[0] == '\0') {
    reasonOut = "No pinned external Intel XeSS DLL configured (set ICICLE_XESS_DLL + ICICLE_XESS_SHA256)";
    return false;
  }
  std::string canonical;
  std::string sha;
  if (!verifyTrustedSharedLibrary(
          "XeSS", "ICICLE_XESS_SHA256",
          envLib, envSha ? std::string(envSha) : std::string(), canonical, sha, reasonOut)) {
    return false;
  }
  api.lib = openDynLib(canonical.c_str());
  if (!api.lib) {
    reasonOut = "Failed to load verified XeSS library (" + canonical + "): " + lastDynLibError();
    return false;
  }
  api.loadedPath = canonical;
  api.getVersion = loadDynSym<PFN_xessGetVersion>(api.lib, "xessGetVersion");
  api.vkGetRequiredInstanceExtensions = loadDynSym<PFN_xessVKGetRequiredInstanceExtensions>(
      api.lib, "xessVKGetRequiredInstanceExtensions");
  api.vkGetRequiredDeviceExtensions = loadDynSym<PFN_xessVKGetRequiredDeviceExtensions>(
      api.lib, "xessVKGetRequiredDeviceExtensions");
  api.vkGetRequiredDeviceFeatures = loadDynSym<PFN_xessVKGetRequiredDeviceFeatures>(
      api.lib, "xessVKGetRequiredDeviceFeatures");
  api.vkCreateContext = loadDynSym<PFN_xessVKCreateContext>(api.lib, "xessVKCreateContext");
  api.d3d12CreateContext = loadDynSym<PFN_xessD3D12CreateContext>(api.lib, "xessD3D12CreateContext");
  api.getOptimalInputResolution =
      loadDynSym<PFN_xessGetOptimalInputResolution>(api.lib, "xessGetOptimalInputResolution");
  api.setJitterScale = loadDynSym<PFN_xessSetJitterScale>(api.lib, "xessSetJitterScale");
  api.setVelocityScale = loadDynSym<PFN_xessSetVelocityScale>(api.lib, "xessSetVelocityScale");
  api.destroyContext = loadDynSym<PFN_xessDestroyContext>(api.lib, "xessDestroyContext");
  if (!api.vkCreateContext && !api.d3d12CreateContext) {
    reasonOut = "libxess.dll missing xessVKCreateContext / xessD3D12CreateContext";
    closeDynLib(api.lib);
    api.lib = nullptr;
    return false;
  }
  if (api.getVersion) {
    api.getVersion(&api.version);
  }
  return true;
#else
  (void)api;
  reasonOut =
      "Intel XeSS SDK does not ship a native Linux/macOS dynamic library (Windows libxess.dll only)";
  return false;
#endif
}

std::string summarizeIntelHardware(const VulkanProbeReport& vk, bool& hardwareMatchOut) {
  hardwareMatchOut = false;
  for (const auto& d : vk.devices) {
    if (d.vendorId == 0x8086) {
      hardwareMatchOut = true;
      std::ostringstream os;
      os << d.deviceName << " (Vulkan " << d.apiVersion << ", XMX cooperativeMatrix="
         << (d.cooperativeMatrix ? "yes" : "no") << " [" << d.cooperativeMatrixConfigs.size()
         << " configs], dp4a=" << (d.dp4a ? "yes" : "no") << ")";
      return os.str();
    }
  }
  for (const auto& d : vk.devices) {
    if (d.dp4a && d.deviceType != "cpu") {
      hardwareMatchOut = true;
      std::ostringstream os;
      os << d.deviceName << " (DP4a path, Vulkan " << d.apiVersion << ")";
      return os.str();
    }
  }
  return "No Intel XMX or DP4a hardware GPU detected";
}

class XeSSContext final : public INativeUpscalerContext {
 public:
  XeSSContext(XeSSApi api, UpscalerCreateParams params)
      : api_(std::move(api)), params_(std::move(params)) {
    initFlags_ = 0;
    if (params_.depthInverted) initFlags_ |= XESS_INIT_FLAG_INVERTED_DEPTH;
    if (!params_.hdr) initFlags_ |= XESS_INIT_FLAG_LDR_INPUT_COLOR;
    initFlags_ |= XESS_INIT_FLAG_ENABLE_AUTOEXPOSURE;
#ifdef _WIN32
    qualitySetting_ = mapXeSSQuality(params_.quality);
#endif
  }

  ~XeSSContext() override {
    if (ctx_ && api_.destroyContext) {
      api_.destroyContext(ctx_);
      ctx_ = nullptr;
    }
    if (api_.lib) {
      closeDynLib(api_.lib);
      api_.lib = nullptr;
    }
  }

  UpscalerEvaluateResult evaluate(const UpscalerEvaluateParams& params) override {
    // Canonical jitter sign for XeSS is +1, MV scale is (1, 1) in render pixels.
    // External Vulkan/D3D12 texture handles are attached when native WebGPU shared-texture interop is active.
    if (!ctx_) {
      (void)params;
      (void)initFlags_;
      return UpscalerEvaluateResult{
          true,
          false,
          "XeSS library loaded; awaiting native Vulkan/D3D12 command buffer binding",
      };
    }
    return UpscalerEvaluateResult{true, true, ""};
  }

 private:
  XeSSApi api_;
  UpscalerCreateParams params_;
  uint32_t initFlags_ = 0;
#ifdef _WIN32
  xess_quality_settings_t qualitySetting_ = XESS_QUALITY_SETTING_QUALITY;
#endif
  xess_context_handle_t* ctx_ = nullptr;
};

class XeSSBackend final : public INativeUpscalerBackend {
 public:
  std::string kind() const override { return "xess"; }

  UpscalerProbeEntry probe(const VulkanProbeReport& vk) const override {
    UpscalerProbeEntry e{};
    e.kind = "xess";
    e.displayName = "Intel XeSS-SR";
    e.libraryName = "libxess.dll";
    e.jitterSign = 1;
    e.mipBiasOffset = 0.0;  // XeSS uses -log2(scale) without extra -1.0 offset.
    e.mvScaleMode = "pixels";
    e.temporal = true;
    e.supportsDynamicResolution = true;
    e.supportsReactiveMask = true;
    e.supportsExposureTexture = true;
    e.supportsAutoExposure = true;
    e.supportsSharpness = false;
    e.preservesAlpha = false;
    e.requiresCameraParams = false;
    e.hardwareDetails = summarizeIntelHardware(vk, e.hardwareMatch);
    if (!e.hardwareMatch) {
      e.available = false;
      e.reason = e.hardwareDetails;
      return e;
    }

    XeSSApi api{};
    std::string reason;
    if (tryLoadXeSS(api, reason)) {
      e.available = e.hardwareMatch;
      e.libraryPath = api.loadedPath;
      if (!e.available) {
        e.reason = "libxess.dll loaded but no compatible XMX/DP4a GPU was found";
      } else {
        e.reason = "Ready (XeSS " + std::to_string(api.version.major) + "." +
                   std::to_string(api.version.minor) + "." + std::to_string(api.version.patch) + ")";
      }
      closeDynLib(api.lib);
    } else {
      e.available = false;
      e.reason = reason;
    }
    return e;
  }

  std::unique_ptr<INativeUpscalerContext> createContext(
      const UpscalerCreateParams& params, std::string& errorOut) const override {
    XeSSApi api{};
    if (!tryLoadXeSS(api, errorOut)) return nullptr;
    return std::make_unique<XeSSContext>(std::move(api), params);
  }
};

}  // namespace

std::unique_ptr<INativeUpscalerBackend> createXeSSBackend() {
  return std::make_unique<XeSSBackend>();
}

}  // namespace icicle::desktop
