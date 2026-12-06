#include "upscaler_common.h"

#include "dynlib.h"
#include "sha256.h"
#include "vulkan_compute_upscaler.h"

#include <cstdlib>
#include <filesystem>
#include <sstream>

#if !defined(_WIN32)
#include <sys/stat.h>
#endif

namespace icicle::desktop {
namespace {

// Official AMD FidelityFX SDK 2.4.0 (FSR 4.1.2 / 3.1.6) 5-function C API.
// External shared libraries are ONLY loaded after canonical-path, permission, and SHA-256 verification.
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
  std::string verifiedSha256;
  PFN_ffxCreateContext createContext = nullptr;
  PFN_ffxDestroyContext destroyContext = nullptr;
  PFN_ffxConfigure configure = nullptr;
  PFN_ffxQuery query = nullptr;
  PFN_ffxDispatch dispatch = nullptr;
};

bool verifyTrustedSharedLibrary(
    const std::string& rawPath,
    const std::string& expectedSha256,
    std::string& canonicalOut,
    std::string& computedShaOut,
    std::string& reasonOut) {
  if (rawPath.empty()) {
    reasonOut = "Empty FSR3 library path";
    return false;
  }
  if (expectedSha256.size() != 64) {
    reasonOut =
        "Refused untrusted external FSR3 library (" + rawPath +
        "): explicit 64-hex SHA-256 pin (ICICLE_FSR3_SHA256) is required";
    return false;
  }

  std::error_code ec;
  std::filesystem::path p(rawPath);
  if (!p.is_absolute()) {
    reasonOut = "Refused untrusted external FSR3 library (" + rawPath +
                "): absolute canonical path required";
    return false;
  }
  std::filesystem::path canonical = std::filesystem::canonical(p, ec);
  if (ec || !std::filesystem::is_regular_file(canonical, ec)) {
    reasonOut = "External FSR3 library not found or not a regular file: " + rawPath;
    return false;
  }

#if !defined(_WIN32)
  struct stat st {};
  if (stat(canonical.c_str(), &st) != 0) {
    reasonOut = "Unable to stat external FSR3 library: " + canonical.string();
    return false;
  }
  if ((st.st_mode & 0022) != 0) {
    reasonOut = "Refused untrusted external FSR3 library (" + canonical.string() +
                "): file must not be group/world-writable";
    return false;
  }
#endif

  std::string actualHex;
  if (!sha256FileHex(canonical.string(), actualHex, reasonOut)) {
    return false;
  }
  if (!constantTimeHexEquals(actualHex, expectedSha256)) {
    reasonOut = "Refused untrusted external FSR3 library (" + canonical.string() +
                "): SHA-256 mismatch (got " + actualHex + ")";
    return false;
  }

  canonicalOut = canonical.string();
  computedShaOut = actualHex;
  return true;
}

bool tryLoadVerifiedFfx(bool requireFsr4, FfxApi& api, std::string& reasonOut) {
#if defined(_WIN32)
  const char* envLib = std::getenv("ICICLE_FSR_DLL");
  const char* envSha = std::getenv("ICICLE_FSR3_SHA256");
  if (!envLib || envLib[0] == '\0') {
    reasonOut =
        "No pinned external AMD FidelityFX DLL configured (set ICICLE_FSR_DLL + ICICLE_FSR3_SHA256)";
    return false;
  }
#elif defined(__linux__)
  if (requireFsr4) {
    reasonOut =
        "AMD FSR 4 signed binaries are Windows-only; use built-in Vulkan Compute FSR 3 or WGSL FSR on Linux";
    return false;
  }
  const char* envLib = std::getenv("ICICLE_FSR3_SO");
  const char* envSha = std::getenv("ICICLE_FSR3_SHA256");
  if (!envLib || envLib[0] == '\0') {
    reasonOut =
        "No pinned external FidelityFX library configured; using built-in Vulkan Compute FSR 3";
    return false;
  }
#else
  (void)requireFsr4;
  (void)api;
  reasonOut = "AMD FidelityFX native libraries are not published for macOS";
  return false;
#endif

  std::string canonical;
  std::string sha;
  if (!verifyTrustedSharedLibrary(
          envLib, envSha ? std::string(envSha) : std::string(), canonical, sha, reasonOut)) {
    return false;
  }

  api.lib = openDynLib(canonical.c_str());
  if (!api.lib) {
    reasonOut = "Failed to load verified FidelityFX library (" + canonical + "): " + lastDynLibError();
    return false;
  }
  api.loadedPath = canonical;
  api.verifiedSha256 = sha;

  api.createContext = loadDynSym<PFN_ffxCreateContext>(api.lib, "ffxCreateContext");
  api.destroyContext = loadDynSym<PFN_ffxDestroyContext>(api.lib, "ffxDestroyContext");
  api.configure = loadDynSym<PFN_ffxConfigure>(api.lib, "ffxConfigure");
  api.query = loadDynSym<PFN_ffxQuery>(api.lib, "ffxQuery");
  api.dispatch = loadDynSym<PFN_ffxDispatch>(api.lib, "ffxDispatch");
  if (!api.createContext || !api.destroyContext || !api.dispatch || !api.query || !api.configure) {
    reasonOut = "Verified FidelityFX library missing required ffx* C entry points";
    closeDynLib(api.lib);
    api.lib = nullptr;
    return false;
  }
  (void)requireFsr4;
  return true;
}

std::string summarizeFsrHardware(
    const VulkanProbeReport& vk, bool requireAmd, bool& hardwareMatchOut) {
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
        "SHA-256 verified FidelityFX loader ready (" + api_.verifiedSha256.substr(0, 12) +
            "...); awaiting native Vulkan/D3D12 command buffer binding",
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
    if (params.vulkan.colorView == 0 || params.vulkan.outputView == 0) {
      return UpscalerEvaluateResult{
          true,
          false,
          "Vulkan Compute FSR 3 context ready on " + upscaler_->deviceName() +
              "; pass shared Vulkan image views to dispatch",
      };
    }
    std::string err;
    if (!upscaler_->evaluate(params, err)) {
      return UpscalerEvaluateResult{false, false, err};
    }
    return UpscalerEvaluateResult{
        true,
        true,
        "Vulkan Compute zero-copy dispatched on " + upscaler_->deviceName(),
    };
  }

 private:
  std::unique_ptr<VulkanComputeUpscaler> upscaler_;
};

// FsrContext::evaluate records no GPU work yet, so a pinned FidelityFX library never reports Ready.
constexpr const char* kFfxDispatchMissing = "external FidelityFX dispatch is not implemented";

class FsrBackend final : public INativeUpscalerBackend {
 public:
  explicit FsrBackend(bool fsr4) : fsr4_(fsr4) {}

  std::string kind() const override { return fsr4_ ? "fsr4" : "fsr3"; }

  UpscalerProbeEntry probe(const VulkanProbeReport& vk) const override {
    UpscalerProbeEntry e{};
    e.kind = kind();
    e.displayName = fsr4_ ? "AMD FSR 4 (FidelityFX SDK)" : "AMD FSR 3.1 (Vulkan Compute)";
#if defined(_WIN32)
    e.libraryName = "amd_fidelityfx_loader_vk.dll (SHA-256 verified)";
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
    if (tryLoadVerifiedFfx(fsr4_, api, reason)) {
      e.libraryPath = api.loadedPath;
      e.available = false;
      e.reason = "SHA-256 verified FidelityFX library found (" + api.loadedPath + ") but " +
                 kFfxDispatchMissing;
      closeDynLib(api.lib);
    } else if (!fsr4_ && e.hardwareMatch && reason.rfind("Refused untrusted", 0) != 0) {
      e.libraryName = "builtin-vulkan-compute";
      e.libraryPath = "vulkan-compute-spirv";
      e.supportsReactiveMask = true;
      e.supportsExposureTexture = false;
      e.supportsAutoExposure = false;
      e.supportsSharpness = true;
      e.available = true;
      e.reason = "Ready (built-in Vulkan Compute temporal upscaler on " + e.hardwareDetails + ")";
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
    if (tryLoadVerifiedFfx(fsr4_, api, ffxErr)) {
      closeDynLib(api.lib);
      errorOut = kFfxDispatchMissing;
      return nullptr;
    }
    if (ffxErr.rfind("Refused untrusted", 0) == 0) {
      errorOut = ffxErr;
      return nullptr;
    }
    if (!fsr4_) {
      auto vkUpscaler = VulkanComputeUpscaler::create(
          params.vulkan, params.renderWidth, params.renderHeight, params.displayWidth,
          params.displayHeight, errorOut);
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
