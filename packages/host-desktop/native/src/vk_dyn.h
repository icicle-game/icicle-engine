#pragma once

#include <cstdint>

namespace icicle::desktop {

using VkFlags = uint32_t;
using VkBool32 = uint32_t;
using VkResult = int32_t;
using VkStructureType = uint32_t;

struct VkInstance_T;
struct VkPhysicalDevice_T;
using VkInstance = VkInstance_T*;
using VkPhysicalDevice = VkPhysicalDevice_T*;
using PFN_vkVoidFunction = void (*)();

constexpr VkResult ICICLE_VK_SUCCESS = 0;

constexpr uint32_t icicleVkMakeApiVersion(uint32_t variant, uint32_t major, uint32_t minor, uint32_t patch) {
  return (variant << 29) | (major << 22) | (minor << 12) | patch;
}

constexpr uint32_t icicleVkApiVersionMajor(uint32_t v) { return (v >> 22) & 0x7Fu; }
constexpr uint32_t icicleVkApiVersionMinor(uint32_t v) { return (v >> 12) & 0x3FFu; }
constexpr uint32_t icicleVkApiVersionPatch(uint32_t v) { return v & 0xFFFu; }

constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_APPLICATION_INFO = 0;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO = 1;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2 = 1000059000;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2 = 1000059001;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_FLOAT16_INT8_FEATURES = 1000082000;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES = 1000196000;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_INTEGER_DOT_PRODUCT_FEATURES =
    1000280000;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MUTABLE_DESCRIPTOR_TYPE_FEATURES_EXT =
    1000351000;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_COOPERATIVE_MATRIX_FEATURES_KHR =
    1000506000;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_COOPERATIVE_MATRIX_PROPERTIES_KHR =
    1000506001;

struct VkApplicationInfo {
  VkStructureType sType;
  const void* pNext;
  const char* pApplicationName;
  uint32_t applicationVersion;
  const char* pEngineName;
  uint32_t engineVersion;
  uint32_t apiVersion;
};

struct VkInstanceCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  const VkApplicationInfo* pApplicationInfo;
  uint32_t enabledLayerCount;
  const char* const* ppEnabledLayerNames;
  uint32_t enabledExtensionCount;
  const char* const* ppEnabledExtensionNames;
};

struct VkExtensionProperties {
  char extensionName[256];
  uint32_t specVersion;
};

struct VkPhysicalDevicePropertiesHeader {
  uint32_t apiVersion;
  uint32_t driverVersion;
  uint32_t vendorID;
  uint32_t deviceID;
  uint32_t deviceType;
  char deviceName[256];
  uint8_t pipelineCacheUUID[16];
  // Oversized tail covers VkPhysicalDeviceLimits + VkPhysicalDeviceSparseProperties on all ABIs.
  uint8_t reservedTail[1024];
};

struct VkPhysicalDeviceProperties2 {
  VkStructureType sType;
  void* pNext;
  VkPhysicalDevicePropertiesHeader properties;
};

struct VkConformanceVersion {
  uint8_t major;
  uint8_t minor;
  uint8_t subminor;
  uint8_t patch;
};

struct VkPhysicalDeviceDriverProperties {
  VkStructureType sType;
  void* pNext;
  uint32_t driverID;
  char driverName[256];
  char driverInfo[256];
  VkConformanceVersion conformanceVersion;
};

struct VkPhysicalDeviceFeatures2 {
  VkStructureType sType;
  void* pNext;
  uint32_t features[64];
};

struct VkPhysicalDeviceShaderIntegerDotProductFeatures {
  VkStructureType sType;
  void* pNext;
  VkBool32 shaderIntegerDotProduct;
};

struct VkPhysicalDeviceShaderFloat16Int8Features {
  VkStructureType sType;
  void* pNext;
  VkBool32 shaderFloat16;
  VkBool32 shaderInt8;
};

struct VkPhysicalDeviceMutableDescriptorTypeFeaturesEXT {
  VkStructureType sType;
  void* pNext;
  VkBool32 mutableDescriptorType;
};

struct VkPhysicalDeviceCooperativeMatrixFeaturesKHR {
  VkStructureType sType;
  void* pNext;
  VkBool32 cooperativeMatrix;
  VkBool32 cooperativeMatrixRobustBufferAccess;
};

struct VkPhysicalDeviceCooperativeMatrixPropertiesKHR {
  VkStructureType sType;
  void* pNext;
  uint32_t MSize;
  uint32_t NSize;
  uint32_t KSize;
  uint32_t AType;
  uint32_t BType;
  uint32_t CType;
  uint32_t ResultType;
  VkBool32 saturatingAccumulation;
  uint32_t scope;
};

using PFN_vkGetInstanceProcAddr = PFN_vkVoidFunction (*)(VkInstance, const char*);
using PFN_vkCreateInstance = VkResult (*)(const VkInstanceCreateInfo*, const void*, VkInstance*);
using PFN_vkDestroyInstance = void (*)(VkInstance, const void*);
using PFN_vkEnumeratePhysicalDevices = VkResult (*)(VkInstance, uint32_t*, VkPhysicalDevice*);
using PFN_vkGetPhysicalDeviceProperties = void (*)(VkPhysicalDevice, VkPhysicalDevicePropertiesHeader*);
using PFN_vkGetPhysicalDeviceProperties2 = void (*)(VkPhysicalDevice, VkPhysicalDeviceProperties2*);
using PFN_vkGetPhysicalDeviceFeatures2 = void (*)(VkPhysicalDevice, VkPhysicalDeviceFeatures2*);
using PFN_vkEnumerateDeviceExtensionProperties =
    VkResult (*)(VkPhysicalDevice, const char*, uint32_t*, VkExtensionProperties*);
using PFN_vkGetPhysicalDeviceCooperativeMatrixPropertiesKHR =
    VkResult (*)(VkPhysicalDevice, uint32_t*, VkPhysicalDeviceCooperativeMatrixPropertiesKHR*);

}  // namespace icicle::desktop
