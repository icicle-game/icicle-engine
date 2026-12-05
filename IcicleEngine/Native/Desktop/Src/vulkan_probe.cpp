#include "vulkan_probe.h"

#include "dynlib.h"
#include "vk_dyn.h"

#include <cstring>
#include <unordered_set>

namespace icicle::desktop {
namespace {

std::string formatApiVersion(uint32_t v) {
  return std::to_string(icicleVkApiVersionMajor(v)) + "." +
         std::to_string(icicleVkApiVersionMinor(v)) + "." +
         std::to_string(icicleVkApiVersionPatch(v));
}

std::string deviceTypeName(uint32_t t) {
  switch (t) {
    case 1: return "integrated";
    case 2: return "discrete";
    case 3: return "virtual";
    case 4: return "cpu";
    default: return "other";
  }
}

std::string componentTypeName(uint32_t t) {
  switch (t) {
    case 0: return "float16";
    case 1: return "float32";
    case 2: return "float64";
    case 3: return "sint8";
    case 4: return "sint16";
    case 5: return "sint32";
    case 6: return "sint64";
    case 7: return "uint8";
    case 8: return "uint16";
    case 9: return "uint32";
    case 10: return "uint64";
    case 1000141000: return "bfloat16";
    default: return "type_" + std::to_string(t);
  }
}

std::string scopeName(uint32_t scope) {
  switch (scope) {
    case 1: return "device";
    case 2: return "workgroup";
    case 3: return "subgroup";
    case 5: return "queue_family";
    default: return "scope_" + std::to_string(scope);
  }
}

}  // namespace

VulkanProbeReport probeVulkanDevices() {
  VulkanProbeReport report{};

#if defined(_WIN32)
  const char* candidates[] = {"vulkan-1.dll"};
#elif defined(__APPLE__)
  const char* candidates[] = {
      "libvulkan.1.dylib", "libMoltenVK.dylib", "/usr/local/lib/libvulkan.1.dylib"};
#else
  const char* candidates[] = {"libvulkan.so.1", "libvulkan.so"};
#endif

  DynLibHandle lib = nullptr;
  for (const char* path : candidates) {
#if defined(_WIN32)
    lib = openDynLibSystem(path);
#else
    lib = openDynLib(path);
#endif
    if (lib) {
      report.loaderPath = path;
      break;
    }
  }
  if (!lib) {
    report.error = "Vulkan loader not found: " + lastDynLibError();
    return report;
  }

  auto getInstanceProcAddr = loadDynSym<PFN_vkGetInstanceProcAddr>(lib, "vkGetInstanceProcAddr");
  if (!getInstanceProcAddr) {
    report.error = "vkGetInstanceProcAddr symbol missing";
    closeDynLib(lib);
    return report;
  }

  auto createInstance =
      reinterpret_cast<PFN_vkCreateInstance>(getInstanceProcAddr(nullptr, "vkCreateInstance"));
  if (!createInstance) {
    report.error = "vkCreateInstance unavailable";
    closeDynLib(lib);
    return report;
  }

  VkInstance instance = nullptr;
  const uint32_t versions[] = {
      icicleVkMakeApiVersion(0, 1, 4, 0),
      icicleVkMakeApiVersion(0, 1, 3, 0),
      icicleVkMakeApiVersion(0, 1, 2, 0),
      icicleVkMakeApiVersion(0, 1, 1, 0),
      icicleVkMakeApiVersion(0, 1, 0, 0),
  };
  VkResult createRes = -1;
  for (uint32_t apiVer : versions) {
    VkApplicationInfo appInfo{};
    appInfo.sType = ICICLE_VK_STRUCTURE_TYPE_APPLICATION_INFO;
    appInfo.pApplicationName = "icicle-host-desktop";
    appInfo.applicationVersion = 1;
    appInfo.pEngineName = "icicle-engine";
    appInfo.engineVersion = 1;
    appInfo.apiVersion = apiVer;

    VkInstanceCreateInfo ci{};
    ci.sType = ICICLE_VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
    ci.pApplicationInfo = &appInfo;
    createRes = createInstance(&ci, nullptr, &instance);
    if (createRes == ICICLE_VK_SUCCESS && instance) break;
  }

  if (createRes != ICICLE_VK_SUCCESS || !instance) {
    report.error = "vkCreateInstance failed with VkResult " + std::to_string(createRes);
    closeDynLib(lib);
    return report;
  }

  auto destroyInstance =
      reinterpret_cast<PFN_vkDestroyInstance>(getInstanceProcAddr(instance, "vkDestroyInstance"));
  auto enumDevices = reinterpret_cast<PFN_vkEnumeratePhysicalDevices>(
      getInstanceProcAddr(instance, "vkEnumeratePhysicalDevices"));
  auto getProps = reinterpret_cast<PFN_vkGetPhysicalDeviceProperties>(
      getInstanceProcAddr(instance, "vkGetPhysicalDeviceProperties"));
  auto getProps2 = reinterpret_cast<PFN_vkGetPhysicalDeviceProperties2>(
      getInstanceProcAddr(instance, "vkGetPhysicalDeviceProperties2"));
  auto getFeatures2 = reinterpret_cast<PFN_vkGetPhysicalDeviceFeatures2>(
      getInstanceProcAddr(instance, "vkGetPhysicalDeviceFeatures2"));
  auto enumExts = reinterpret_cast<PFN_vkEnumerateDeviceExtensionProperties>(
      getInstanceProcAddr(instance, "vkEnumerateDeviceExtensionProperties"));
  auto getCoopMatProps = reinterpret_cast<PFN_vkGetPhysicalDeviceCooperativeMatrixPropertiesKHR>(
      getInstanceProcAddr(instance, "vkGetPhysicalDeviceCooperativeMatrixPropertiesKHR"));

  if (!enumDevices || !getProps) {
    report.error = "Required Vulkan physical device functions unavailable";
    if (destroyInstance) destroyInstance(instance, nullptr);
    closeDynLib(lib);
    return report;
  }

  uint32_t deviceCount = 0;
  if (enumDevices(instance, &deviceCount, nullptr) != ICICLE_VK_SUCCESS) {
    report.error = "vkEnumeratePhysicalDevices count failed";
    if (destroyInstance) destroyInstance(instance, nullptr);
    closeDynLib(lib);
    return report;
  }

  std::vector<VkPhysicalDevice> physDevices(deviceCount);
  if (deviceCount > 0) {
    VkResult enumRes = enumDevices(instance, &deviceCount, physDevices.data());
    if (enumRes != ICICLE_VK_SUCCESS && enumRes != 5 /* VK_INCOMPLETE */) {
      report.error = "vkEnumeratePhysicalDevices failed with VkResult " + std::to_string(enumRes);
      if (destroyInstance) destroyInstance(instance, nullptr);
      closeDynLib(lib);
      return report;
    }
    physDevices.resize(deviceCount);
  }

  report.available = true;
  for (uint32_t i = 0; i < deviceCount; ++i) {
    VkPhysicalDevice pd = physDevices[i];
    if (!pd) continue;
    VulkanDeviceProbe info{};
    info.index = i;

    VkPhysicalDeviceDriverProperties driverProps{};
    driverProps.sType = ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES;

    VkPhysicalDeviceProperties2 props2{};
    props2.sType = ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2;
    props2.pNext = &driverProps;

    if (getProps2) {
      getProps2(pd, &props2);
      info.vendorId = props2.properties.vendorID;
      info.deviceId = props2.properties.deviceID;
      info.deviceName = props2.properties.deviceName;
      info.deviceType = deviceTypeName(props2.properties.deviceType);
      info.apiVersionRaw = props2.properties.apiVersion;
      info.apiVersion = formatApiVersion(props2.properties.apiVersion);
      info.driverName = driverProps.driverName;
      info.driverInfo = driverProps.driverInfo;
    } else {
      VkPhysicalDevicePropertiesHeader hdr{};
      getProps(pd, &hdr);
      info.vendorId = hdr.vendorID;
      info.deviceId = hdr.deviceID;
      info.deviceName = hdr.deviceName;
      info.deviceType = deviceTypeName(hdr.deviceType);
      info.apiVersionRaw = hdr.apiVersion;
      info.apiVersion = formatApiVersion(hdr.apiVersion);
    }

    std::unordered_set<std::string> exts;
    if (enumExts) {
      uint32_t extCount = 0;
      if (enumExts(pd, nullptr, &extCount, nullptr) == ICICLE_VK_SUCCESS && extCount > 0) {
        std::vector<VkExtensionProperties> extList(extCount);
        if (enumExts(pd, nullptr, &extCount, extList.data()) == ICICLE_VK_SUCCESS) {
          info.extensionCount = extCount;
          for (const auto& e : extList) {
            exts.insert(e.extensionName);
          }
        }
      }
    }

    bool hasCoopMatExt = exts.count("VK_KHR_cooperative_matrix") > 0;
    bool hasDp4aExt = exts.count("VK_KHR_shader_integer_dot_product") > 0;
    bool hasF16I8Ext = exts.count("VK_KHR_shader_float16_int8") > 0;
    bool hasMutableExt = exts.count("VK_EXT_mutable_descriptor_type") > 0;
    info.externalMemoryFd = exts.count("VK_KHR_external_memory_fd") > 0;
    info.externalMemoryDmaBuf = exts.count("VK_EXT_external_memory_dma_buf") > 0;
    info.externalSemaphoreFd = exts.count("VK_KHR_external_semaphore_fd") > 0;
    info.nvxBinaryImport = exts.count("VK_NVX_binary_import") > 0;

    if (getFeatures2) {
      VkPhysicalDeviceFeatures2 f2{};
      f2.sType = ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2;

      VkPhysicalDeviceCooperativeMatrixFeaturesKHR coopF{};
      coopF.sType = ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_COOPERATIVE_MATRIX_FEATURES_KHR;

      VkPhysicalDeviceShaderIntegerDotProductFeatures dp4aF{};
      dp4aF.sType = ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_INTEGER_DOT_PRODUCT_FEATURES;

      VkPhysicalDeviceShaderFloat16Int8Features f16i8F{};
      f16i8F.sType = ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_FLOAT16_INT8_FEATURES;

      VkPhysicalDeviceMutableDescriptorTypeFeaturesEXT mutF{};
      mutF.sType = ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MUTABLE_DESCRIPTOR_TYPE_FEATURES_EXT;

      void** tail = &f2.pNext;
      if (hasCoopMatExt) {
        *tail = &coopF;
        tail = &coopF.pNext;
      }
      if (hasDp4aExt || icicleVkApiVersionMinor(info.apiVersionRaw) >= 3) {
        *tail = &dp4aF;
        tail = &dp4aF.pNext;
      }
      if (hasF16I8Ext || icicleVkApiVersionMinor(info.apiVersionRaw) >= 2) {
        *tail = &f16i8F;
        tail = &f16i8F.pNext;
      }
      if (hasMutableExt) {
        *tail = &mutF;
        tail = &mutF.pNext;
      }

      getFeatures2(pd, &f2);
      info.cooperativeMatrix = hasCoopMatExt && (coopF.cooperativeMatrix != 0);
      info.dp4a = dp4aF.shaderIntegerDotProduct != 0;
      info.shaderFloat16Int8 = (f16i8F.shaderInt8 != 0) || (f16i8F.shaderFloat16 != 0);
      info.mutableDescriptorType = hasMutableExt && (mutF.mutableDescriptorType != 0);
    } else {
      info.cooperativeMatrix = hasCoopMatExt;
      info.dp4a = hasDp4aExt;
      info.shaderFloat16Int8 = hasF16I8Ext;
      info.mutableDescriptorType = hasMutableExt;
    }

    if (info.cooperativeMatrix && getCoopMatProps) {
      uint32_t cfgCount = 0;
      if (getCoopMatProps(pd, &cfgCount, nullptr) == ICICLE_VK_SUCCESS && cfgCount > 0) {
        std::vector<VkPhysicalDeviceCooperativeMatrixPropertiesKHR> cfgs(cfgCount);
        for (auto& c : cfgs) {
          c.sType = ICICLE_VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_COOPERATIVE_MATRIX_PROPERTIES_KHR;
        }
        if (getCoopMatProps(pd, &cfgCount, cfgs.data()) == ICICLE_VK_SUCCESS) {
          for (const auto& c : cfgs) {
            info.cooperativeMatrixConfigs.push_back(CooperativeMatrixConfig{
                c.MSize,
                c.NSize,
                c.KSize,
                componentTypeName(c.AType),
                componentTypeName(c.BType),
                componentTypeName(c.CType),
                componentTypeName(c.ResultType),
                scopeName(c.scope),
            });
          }
        }
      }
    }

    report.devices.push_back(std::move(info));
  }

  if (destroyInstance) destroyInstance(instance, nullptr);
  closeDynLib(lib);
  return report;
}

}  // namespace icicle::desktop
