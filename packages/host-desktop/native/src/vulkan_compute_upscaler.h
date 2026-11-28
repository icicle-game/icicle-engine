#pragma once

#include "upscaler_common.h"

#include <cstdint>
#include <memory>
#include <string>

namespace icicle::desktop {

/**
 * Self-contained native Vulkan 1.1+ Compute temporal upscaler executing an embedded
 * SPIR-V 1.3 compute shader directly on the host's hardware Vulkan GPU.
 */
class VulkanComputeUpscaler {
 public:
  ~VulkanComputeUpscaler();

  VulkanComputeUpscaler(const VulkanComputeUpscaler&) = delete;
  VulkanComputeUpscaler& operator=(const VulkanComputeUpscaler&) = delete;

  static std::unique_ptr<VulkanComputeUpscaler> create(
      uint32_t renderWidth, uint32_t renderHeight, uint32_t displayWidth, uint32_t displayHeight,
      std::string& errorOut);

  bool evaluate(const UpscalerEvaluateParams& params, std::string& errorOut);
  const std::string& deviceName() const { return deviceName_; }
  uint64_t dispatchCount() const { return dispatchCount_; }

 private:
  struct Impl;
  VulkanComputeUpscaler();
  std::unique_ptr<Impl> impl_;
  std::string deviceName_;
  uint64_t dispatchCount_ = 0;
};

}  // namespace icicle::desktop
