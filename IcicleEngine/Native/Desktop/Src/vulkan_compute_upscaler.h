#pragma once

#include "upscaler_common.h"

#include <cstdint>
#include <memory>
#include <string>

namespace icicle::desktop {

// Zero-copy Vulkan Compute temporal upscaler operating directly on wgpu-native's shared VkDevice,
// VkQueue, and VkImageView handles without CPU readback, staging buffers, or per-frame stalls.
class VulkanComputeUpscaler {
 public:
  static std::unique_ptr<VulkanComputeUpscaler> create(
      const NativeVulkanDeviceHandles& handles,
      uint32_t renderWidth,
      uint32_t renderHeight,
      uint32_t displayWidth,
      uint32_t displayHeight,
      std::string& errorOut);

  ~VulkanComputeUpscaler();

  VulkanComputeUpscaler(const VulkanComputeUpscaler&) = delete;
  VulkanComputeUpscaler& operator=(const VulkanComputeUpscaler&) = delete;

  bool evaluate(const UpscalerEvaluateParams& params, std::string& errorOut);
  const std::string& deviceName() const;

 private:
  struct Impl;
  explicit VulkanComputeUpscaler(std::unique_ptr<Impl> impl);
  std::unique_ptr<Impl> impl_;
};

}  // namespace icicle::desktop
