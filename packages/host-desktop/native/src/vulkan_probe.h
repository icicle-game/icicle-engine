#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace icicle::desktop {

struct CooperativeMatrixConfig {
  uint32_t m = 0;
  uint32_t n = 0;
  uint32_t k = 0;
  std::string aType;
  std::string bType;
  std::string cType;
  std::string resultType;
  std::string scope;
};

struct VulkanDeviceProbe {
  uint32_t index = 0;
  uint32_t vendorId = 0;
  uint32_t deviceId = 0;
  std::string deviceName;
  std::string deviceType;
  std::string apiVersion;
  uint32_t apiVersionRaw = 0;
  std::string driverName;
  std::string driverInfo;
  uint32_t extensionCount = 0;
  bool cooperativeMatrix = false;
  std::vector<CooperativeMatrixConfig> cooperativeMatrixConfigs;
  bool dp4a = false;
  bool externalMemoryFd = false;
  bool externalMemoryDmaBuf = false;
  bool externalSemaphoreFd = false;
  bool nvxBinaryImport = false;
  bool mutableDescriptorType = false;
  bool shaderFloat16Int8 = false;
};

struct VulkanProbeReport {
  bool available = false;
  std::string loaderPath;
  std::string error;
  std::vector<VulkanDeviceProbe> devices;
};

VulkanProbeReport probeVulkanDevices();

}  // namespace icicle::desktop
