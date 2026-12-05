#pragma once

#include "vulkan_probe.h"

#include <cstdint>
#include <memory>
#include <string>
#include <vector>

namespace icicle::desktop {

struct UpscalerProbeEntry {
  std::string kind;
  std::string displayName;
  bool available = false;
  std::string reason;
  std::string libraryName;
  std::string libraryPath;
  bool hardwareMatch = false;
  int jitterSign = 1;
  double mipBiasOffset = -1.0;
  std::string mvScaleMode = "pixels";  // "pixels" | "normalized"
  bool temporal = true;
  bool supportsDynamicResolution = true;
  bool supportsReactiveMask = true;
  bool supportsExposureTexture = true;
  bool supportsAutoExposure = true;
  bool supportsSharpness = false;
  bool preservesAlpha = false;
  bool requiresCameraParams = false;
  std::string hardwareDetails;
};

struct UpscalerProbeReport {
  std::string platform;
  std::string preferredNative;
  std::vector<UpscalerProbeEntry> backends;
};

struct NativeVulkanDeviceHandles {
  uint64_t instance = 0;
  uint64_t physicalDevice = 0;
  uint64_t device = 0;
  uint64_t queue = 0;
  uint32_t queueFamilyIndex = 0;
  uint64_t getInstanceProcAddr = 0;
  uint64_t getDeviceProcAddr = 0;

  bool valid() const {
    return instance != 0 && physicalDevice != 0 && device != 0 && queue != 0 &&
           getInstanceProcAddr != 0 && getDeviceProcAddr != 0;
  }
};

struct NativeVulkanImageHandles {
  uint64_t colorImage = 0;
  uint64_t colorView = 0;
  uint64_t depthImage = 0;
  uint64_t depthView = 0;
  uint64_t motionImage = 0;
  uint64_t motionView = 0;
  uint64_t reactiveImage = 0;
  uint64_t reactiveView = 0;
  uint64_t outputImage = 0;
  uint64_t outputView = 0;
};

struct UpscalerCreateParams {
  std::string kind;
  uint32_t renderWidth = 0;
  uint32_t renderHeight = 0;
  uint32_t displayWidth = 0;
  uint32_t displayHeight = 0;
  std::string quality = "quality";
  bool hdr = true;
  bool depthInverted = true;
  NativeVulkanDeviceHandles vulkan;
};

struct UpscalerEvaluateParams {
  uint32_t renderWidth = 0;
  uint32_t renderHeight = 0;
  uint32_t displayWidth = 0;
  uint32_t displayHeight = 0;
  float jitterX = 0.0f;
  float jitterY = 0.0f;
  float motionScaleX = 1.0f;
  float motionScaleY = 1.0f;
  float deltaTimeMs = 16.6667f;
  float preExposure = 1.0f;
  float exposureScale = 1.0f;
  bool resetHistory = false;
  float cameraNear = 0.1f;
  float cameraFar = 1000.0f;
  float cameraFovY = 0.785398f;
  float sharpness = 0.0f;
  NativeVulkanImageHandles vulkan;
};

struct UpscalerEvaluateResult {
  bool ok = false;
  bool executed = false;
  std::string reason;
};

class INativeUpscalerContext {
 public:
  virtual ~INativeUpscalerContext() = default;
  virtual UpscalerEvaluateResult evaluate(const UpscalerEvaluateParams& params) = 0;
};

class INativeUpscalerBackend {
 public:
  virtual ~INativeUpscalerBackend() = default;
  virtual std::string kind() const = 0;
  virtual UpscalerProbeEntry probe(const VulkanProbeReport& vk) const = 0;
  virtual std::unique_ptr<INativeUpscalerContext> createContext(
      const UpscalerCreateParams& params, std::string& errorOut) const = 0;
};

std::unique_ptr<INativeUpscalerBackend> createXeSSBackend();
std::unique_ptr<INativeUpscalerBackend> createDlssBackend();
std::unique_ptr<INativeUpscalerBackend> createFsr4Backend();
std::unique_ptr<INativeUpscalerBackend> createFsr3Backend();
std::unique_ptr<INativeUpscalerBackend> createDirectSrBackend();
std::unique_ptr<INativeUpscalerBackend> createMetalFxBackend();

UpscalerProbeReport probeAllUpscalers();
uint64_t createNativeUpscalerContext(const UpscalerCreateParams& params, std::string& errorOut);
UpscalerEvaluateResult evaluateNativeUpscalerContext(
    uint64_t contextId, const UpscalerEvaluateParams& params);
bool destroyNativeUpscalerContext(uint64_t contextId);

}  // namespace icicle::desktop
