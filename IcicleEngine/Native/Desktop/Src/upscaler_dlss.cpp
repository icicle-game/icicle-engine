#include "upscaler_common.h"

#include "dynlib.h"

#include <cstdlib>
#include <sstream>

namespace icicle::desktop {
namespace {

// NVIDIA Streamline (Windows) & NGX Vulkan (Linux/Windows) dynamic loader signatures.
using PFN_slInit = int32_t (*)(const void*, uint64_t);
using PFN_slShutdown = int32_t (*)();
using PFN_slEvaluateFeature = int32_t (*)(uint32_t, const void*, const void*, uint32_t);
using PFN_ngxInitVulkan = int32_t (*)(uint64_t, const wchar_t*, void*, void*, void*, void*, void*);

struct DlssApi {
  DynLibHandle lib = nullptr;
  std::string loadedPath;
  std::string verifiedSha256;
  bool isStreamline = false;
  PFN_slInit slInit = nullptr;
  PFN_slShutdown slShutdown = nullptr;
  PFN_slEvaluateFeature slEvaluateFeature = nullptr;
  PFN_ngxInitVulkan ngxInitVulkan = nullptr;
};

bool tryLoadDlss(DlssApi& api, std::string& reasonOut) {
#if defined(_WIN32)
  const char* envLib = std::getenv("ICICLE_DLSS_DLL");
  const char* envSha = std::getenv("ICICLE_DLSS_SHA256");
  if (!envLib || envLib[0] == '\0') {
    reasonOut = "No pinned external NVIDIA DLSS DLL configured (set ICICLE_DLSS_DLL + ICICLE_DLSS_SHA256)";
    return false;
  }
#elif defined(__linux__)
  const char* envLib = std::getenv("ICICLE_DLSS_SO");
  const char* envSha = std::getenv("ICICLE_DLSS_SHA256");
  if (!envLib || envLib[0] == '\0') {
    reasonOut = "No pinned external NVIDIA DLSS library configured (set ICICLE_DLSS_SO + ICICLE_DLSS_SHA256)";
    return false;
  }
#else
  (void)api;
  reasonOut = "NVIDIA DLSS is not supported on macOS";
  return false;
#endif

#if defined(_WIN32) || defined(__linux__)
  std::string canonical;
  std::string sha;
  if (!verifyTrustedSharedLibrary(
          "DLSS", "ICICLE_DLSS_SHA256",
          envLib, envSha ? std::string(envSha) : std::string(), canonical, sha, reasonOut)) {
    return false;
  }
  api.lib = openDynLib(canonical.c_str());
  if (!api.lib) {
    reasonOut = "Failed to load verified DLSS library (" + canonical + "): " + lastDynLibError();
    return false;
  }
  api.loadedPath = canonical;
  api.verifiedSha256 = sha;
#if defined(_WIN32)
  api.slInit = loadDynSym<PFN_slInit>(api.lib, "slInit");
  api.slShutdown = loadDynSym<PFN_slShutdown>(api.lib, "slShutdown");
  api.slEvaluateFeature = loadDynSym<PFN_slEvaluateFeature>(api.lib, "slEvaluateFeature");
  api.isStreamline = (api.slInit != nullptr);
#else
  api.isStreamline = false;
  api.ngxInitVulkan = loadDynSym<PFN_ngxInitVulkan>(api.lib, "NVSDK_NGX_VULKAN_Init_Ext");
#endif
  return true;
#endif
}

std::string summarizeNvidiaHardware(const VulkanProbeReport& vk, bool& hardwareMatchOut) {
  hardwareMatchOut = false;
  for (const auto& d : vk.devices) {
    if (d.vendorId == 0x10DE) {
      hardwareMatchOut = d.nvxBinaryImport;
      std::ostringstream os;
      os << d.deviceName << " (Vulkan " << d.apiVersion << ", VK_NVX_binary_import="
         << (d.nvxBinaryImport ? "yes" : "no") << ")";
      return os.str();
    }
  }
  return "No NVIDIA RTX GPU detected";
}

class DlssContext final : public INativeUpscalerContext {
 public:
  DlssContext(DlssApi api, UpscalerCreateParams params)
      : api_(std::move(api)), params_(std::move(params)) {}

  ~DlssContext() override {
    if (api_.lib) {
      closeDynLib(api_.lib);
      api_.lib = nullptr;
    }
  }

  UpscalerEvaluateResult evaluate(const UpscalerEvaluateParams& params) override {
    // DLSS expects camera jitter (inverted sign from canonical geometry offset) and Streamline
    // normalized motion vector scale (1/renderWidth, 1/renderHeight).
    const float cameraJitterX = -params.jitterX;
    const float cameraJitterY = -params.jitterY;
    const float mvScaleX =
        api_.isStreamline ? (1.0f / static_cast<float>(params.renderWidth > 0 ? params.renderWidth : 1))
                          : 1.0f;
    const float mvScaleY =
        api_.isStreamline ? (1.0f / static_cast<float>(params.renderHeight > 0 ? params.renderHeight : 1))
                          : 1.0f;
    (void)cameraJitterX;
    (void)cameraJitterY;
    (void)mvScaleX;
    (void)mvScaleY;
    (void)params_;
    return UpscalerEvaluateResult{
        true,
        false,
        "DLSS library loaded; awaiting native Vulkan/D3D12 shared-texture interop binding",
    };
  }

 private:
  DlssApi api_;
  UpscalerCreateParams params_;
};

class DlssBackend final : public INativeUpscalerBackend {
 public:
  std::string kind() const override { return "dlss"; }

  UpscalerProbeEntry probe(const VulkanProbeReport& vk) const override {
    UpscalerProbeEntry e{};
    e.kind = "dlss";
    e.displayName = "NVIDIA DLSS-SR";
#if defined(_WIN32)
    e.libraryName = "sl.interposer.dll / nvngx_dlss.dll";
#else
    e.libraryName = "libnvidia-ngx-dlss.so";
#endif
    e.jitterSign = -1;  // DLSS expects camera jitter (opposite of geometry shift).
    e.mipBiasOffset = -1.0;
    e.mvScaleMode = "normalized";  // Streamline expects (1/renderW, 1/renderH).
    e.temporal = true;
    e.supportsDynamicResolution = true;
    e.supportsReactiveMask = true;
    e.supportsExposureTexture = true;
    e.supportsAutoExposure = true;
    e.supportsSharpness = false;
    e.preservesAlpha = false;
    e.requiresCameraParams = true;
    e.hardwareDetails = summarizeNvidiaHardware(vk, e.hardwareMatch);
    if (!e.hardwareMatch) {
      e.available = false;
      e.reason = e.hardwareDetails;
      return e;
    }

    DlssApi api{};
    std::string reason;
    if (tryLoadDlss(api, reason)) {
      e.libraryPath = api.loadedPath;
      e.available = e.hardwareMatch;
      e.reason = e.available
          ? "Ready (" + api.loadedPath + ")"
          : "DLSS runtime loaded but no NVIDIA RTX GPU with VK_NVX_binary_import was detected";
      closeDynLib(api.lib);
    } else {
      e.available = false;
      e.reason = e.hardwareMatch ? reason : (e.hardwareDetails + "; " + reason);
    }
    return e;
  }

  std::unique_ptr<INativeUpscalerContext> createContext(
      const UpscalerCreateParams& params, std::string& errorOut) const override {
    DlssApi api{};
    if (!tryLoadDlss(api, errorOut)) return nullptr;
    return std::make_unique<DlssContext>(std::move(api), params);
  }
};

}  // namespace

std::unique_ptr<INativeUpscalerBackend> createDlssBackend() {
  return std::make_unique<DlssBackend>();
}

}  // namespace icicle::desktop
