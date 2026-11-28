#include "upscaler_common.h"

#include "dynlib.h"
#include "vulkan_compute_upscaler.h"

#include <cstdlib>
#include <sstream>

namespace icicle::desktop {
namespace {

// AMD FidelityFX SDK 2.4.0 (FSR 4.1.2 / 3.1.6) 5-function C API.
using ffxReturnCode_t = uint32_t;
using ffxContext = void*;
constexpr ffxReturnCode_t FFX_API_RETURN_OK = 0;

using PFN_ffxCreateContext = ffxReturnCode_t (*)(ffxContext*, void*, const void*);
using PFN_ffxDestroyContext = ffxReturnCode_t (*)(ffxContext*, const void*);
using PFN_ffxConfigure = ffxReturnCode_t (*)(ffxContext*, const void*);
using PFN_ffxQuery = ffxReturnCode_t (*)(ffxContext*, void*);
using PFN_ffxDispatch = ffxReturnCode_t (*)(ffxContext*, const void*);

struct FfxApi {
  DynLibHandle lib = nullptr;
  std::string loadedPath;
  PFN_ffxCreateContext createContext = nullptr;
  PFN_ffxDestroyContext destroyContext = nullptr;
  PFN_ffxConfigure configure = nullptr;
  PFN_ffxQuery query = nullptr;
  PFN_ffxDispatch dispatch = nullptr;
};

bool tryLoadFfx(bool requireFsr4, FfxApi& api, std::string& reasonOut) {
#if defined(_WIN32)
  std::vector<std::string> candidates;
  if (const char* envPath = std::getenv("ICICLE_FSR_DLL"); envPath && envPath[0] != '\0') {
    candidates.emplace_back(envPath);
  }
  candidates.emplace_back("amd_fidelityfx_loader_vk.dll");
  candidates.emplace_back("amd_fidelityfx_loader_dx12.dll");
  for (const auto& path : candidates) {
    api.lib = openDynLib(path.c_str());
    if (api.lib) {
      api.loadedPath = path;
      break;
    }
  }
  if (!api.lib) {
    reasonOut = "AMD FidelityFX loader DLL (amd_fidelityfx_loader_vk.dll / _dx12.dll) not found";
    return false;
  }
#elif defined(__linux__)
  if (requireFsr4) {
    reasonOut =
        "AMD FSR 4 signed binaries are Windows-only; use FSR 3.1.6 (libicicle_fsr3_vk.so) or WGSL FSR on Linux";
    return false;
  }
  std::vector<std::string> candidates;
  if (const char* envPath = std::getenv("ICICLE_FSR3_SO"); envPath && envPath[0] != '\0') {
    candidates.emplace_back(envPath);
  }
  candidates.emplace_back("libffx_fsr3_vk.so");
  candidates.emplace_back("libicicle_fsr3_vk.so");
  for (const auto& path : candidates) {
    api.lib = openDynLib(path.c_str());
    if (api.lib) {
      api.loadedPath = path;
      break;
    }
  }
  if (!api.lib) {
    reasonOut = "libicicle_fsr3_vk.so not present; falling back to built-in WGSL FSR";
    return false;
  }
#else
  (void)requireFsr4;
  (void)api;
  reasonOut = "AMD FidelityFX native libraries are not published for macOS";
  return false;
#endif

  api.createContext = loadDynSym<PFN_ffxCreateContext>(api.lib, "ffxCreateContext");
  api.destroyContext = loadDynSym<PFN_ffxDestroyContext>(api.lib, "ffxDestroyContext");
  api.configure = loadDynSym<PFN_ffxConfigure>(api.lib, "ffxConfigure");
  api.query = loadDynSym<PFN_ffxQuery>(api.lib, "ffxQuery");
  api.dispatch = loadDynSym<PFN_ffxDispatch>(api.lib, "ffxDispatch");
  if (!api.createContext || !api.destroyContext || !api.dispatch || !api.query || !api.configure) {
    reasonOut = "FidelityFX library missing required ffx* C entry points";
    closeDynLib(api.lib);
    api.lib = nullptr;
    return false;
  }
  (void)requireFsr4;
  return true;
}

std::string summarizeFsrHardware(const VulkanProbeReport& vk, bool requireAmd, bool& hardwareMatchOut) {
  hardwareMatchOut = false;
  for (const auto& d : vk.devices) {
    if (d.deviceType == "cpu") continue;
    if (requireAmd && d.vendorId != 0x1002) continue;
    hardwareMatchOut = true;
    std::ostringstream os;
    os << d.deviceName << " (Vulkan " << d.apiVersion << ")";
    return os.str();
  }
  return requireAmd ? "No AMD RDNA GPU detected (driver auto-upgrade to FSR 4 requires AMD RDNA 3/4)"
                    : "No hardware Vulkan GPU detected";
}

class FsrContext final : public INativeUpscalerContext {
 public:
  FsrContext(FfxApi api, UpscalerCreateParams params)
      : api_(std::move(api)), params_(std::move(params)) {}

  ~FsrContext() override {
    if (ctx_ && api_.destroyContext) {
      api_.destroyContext(&ctx_, nullptr);
      ctx_ = nullptr;
    }
    if (api_.lib) {
      closeDynLib(api_.lib);
      api_.lib = nullptr;
    }
  }

  UpscalerEvaluateResult evaluate(const UpscalerEvaluateParams& params) override {
    (void)params;
    (void)params_;
    (void)FFX_API_RETURN_OK;
    return UpscalerEvaluateResult{
        true,
        false,
        "FidelityFX loader ready; awaiting native Vulkan/D3D12 command buffer binding",
    };
  }

 private:
  FfxApi api_;
  UpscalerCreateParams params_;
  ffxContext ctx_ = nullptr;
};

class VulkanComputeFsrContext final : public INativeUpscalerContext {
 public:
  explicit VulkanComputeFsrContext(std::unique_ptr<VulkanComputeUpscaler> upscaler)
      : upscaler_(std::move(upscaler)) {}

  UpscalerEvaluateResult evaluate(const UpscalerEvaluateParams& params) override {
    if (!params.colorData || !params.outputData) {
      return UpscalerEvaluateResult{
          true,
          false,
          "Vulkan Compute FSR 3 context ready on " + upscaler_->deviceName() +
              "; pass RGBA32F colorData and outputData buffers to dispatch",
      };
    }
    std::string err;
    if (!upscaler_->evaluate(params, err)) {
      return UpscalerEvaluateResult{false, false, err};
    }
    return UpscalerEvaluateResult{
        true,
        true,
        "Vulkan Compute dispatched on " + upscaler_->deviceName(),
    };
  }

 private:
  std::unique_ptr<VulkanComputeUpscaler> upscaler_;
};

class FsrBackend final : public INativeUpscalerBackend {
 public:
  explicit FsrBackend(bool fsr4) : fsr4_(fsr4) {}

  std::string kind() const override { return fsr4_ ? "fsr4" : "fsr3"; }

  UpscalerProbeEntry probe(const VulkanProbeReport& vk) const override {
    UpscalerProbeEntry e{};
    e.kind = kind();
    e.displayName = fsr4_ ? "AMD FSR 4 (FidelityFX SDK)" : "AMD FSR 3.1 (Vulkan Compute)";
#if defined(_WIN32)
    e.libraryName = "amd_fidelityfx_loader_vk.dll / amd_fidelityfx_loader_dx12.dll";
#else
    e.libraryName = fsr4_ ? "amd_fidelityfx_loader_dx12.dll (Windows-only)" : "builtin-vulkan-compute";
#endif
    e.jitterSign = 1;
    e.mipBiasOffset = -1.0;  // FSR recommends -log2(scale) - 1.0.
    e.mvScaleMode = "pixels";
    e.temporal = true;
    e.supportsDynamicResolution = true;
    e.supportsReactiveMask = true;
    e.supportsExposureTexture = true;
    e.supportsAutoExposure = true;
    e.supportsSharpness = true;
    e.preservesAlpha = false;
    e.requiresCameraParams = true;
    e.hardwareDetails = summarizeFsrHardware(vk, fsr4_, e.hardwareMatch);

    FfxApi api{};
    std::string reason;
    if (tryLoadFfx(fsr4_, api, reason)) {
      e.libraryPath = api.loadedPath;
      e.available = e.hardwareMatch;
      e.reason = e.available
          ? "Ready (" + api.loadedPath + ")"
          : "FidelityFX loader present but hardware requirements not met";
      closeDynLib(api.lib);
    } else if (!fsr4_ && e.hardwareMatch) {
      e.libraryName = "builtin-vulkan-compute";
      e.libraryPath = "vulkan-compute-spirv";
      e.supportsReactiveMask = false;
      e.supportsExposureTexture = false;
      e.supportsAutoExposure = false;
      e.supportsSharpness = true;
      e.available = true;
      e.reason = "Ready (native Vulkan Compute temporal upscaler on " + e.hardwareDetails + ")";
    } else {
      e.available = false;
      e.reason = reason;
    }
    return e;
  }

  std::unique_ptr<INativeUpscalerContext> createContext(
      const UpscalerCreateParams& params, std::string& errorOut) const override {
    FfxApi api{};
    std::string ffxErr;
    if (tryLoadFfx(fsr4_, api, ffxErr)) {
      return std::make_unique<FsrContext>(std::move(api), params);
    }
    if (!fsr4_) {
      auto vkUpscaler = VulkanComputeUpscaler::create(
          params.renderWidth, params.renderHeight, params.displayWidth, params.displayHeight,
          errorOut);
      if (!vkUpscaler) return nullptr;
      return std::make_unique<VulkanComputeFsrContext>(std::move(vkUpscaler));
    }
    errorOut = ffxErr;
    return nullptr;
  }

 private:
  bool fsr4_;
};

}  // namespace

std::unique_ptr<INativeUpscalerBackend> createFsr4Backend() {
  return std::make_unique<FsrBackend>(true);
}

std::unique_ptr<INativeUpscalerBackend> createFsr3Backend() {
  return std::make_unique<FsrBackend>(false);
}

}  // namespace icicle::desktop
