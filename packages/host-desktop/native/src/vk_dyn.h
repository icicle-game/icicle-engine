#pragma once

#include <cstddef>
#include <cstdint>

namespace icicle::desktop {

using VkFlags = uint32_t;
using VkBool32 = uint32_t;
using VkResult = int32_t;
using VkStructureType = uint32_t;
using VkDeviceSize = uint64_t;

struct VkInstance_T;
struct VkPhysicalDevice_T;
struct VkDevice_T;
struct VkQueue_T;
struct VkCommandBuffer_T;
using VkInstance = VkInstance_T*;
using VkPhysicalDevice = VkPhysicalDevice_T*;
using VkDevice = VkDevice_T*;
using VkQueue = VkQueue_T*;
using VkCommandBuffer = VkCommandBuffer_T*;
using VkDeviceMemory = uint64_t;
using VkBuffer = uint64_t;
using VkImage = uint64_t;
using VkImageView = uint64_t;
using VkSampler = uint64_t;
using VkShaderModule = uint64_t;
using VkDescriptorSetLayout = uint64_t;
using VkPipelineLayout = uint64_t;
using VkPipelineCache = uint64_t;
using VkPipeline = uint64_t;
using VkDescriptorPool = uint64_t;
using VkDescriptorSet = uint64_t;
using VkCommandPool = uint64_t;
using VkFence = uint64_t;
using VkSemaphore = uint64_t;
using PFN_vkVoidFunction = void (*)();

constexpr VkResult ICICLE_VK_SUCCESS = 0;
constexpr VkDeviceSize ICICLE_VK_WHOLE_SIZE = ~static_cast<VkDeviceSize>(0);

constexpr uint32_t icicleVkMakeApiVersion(uint32_t variant, uint32_t major, uint32_t minor, uint32_t patch) {
  return (variant << 29) | (major << 22) | (minor << 12) | patch;
}

constexpr uint32_t icicleVkApiVersionMajor(uint32_t v) { return (v >> 22) & 0x7Fu; }
constexpr uint32_t icicleVkApiVersionMinor(uint32_t v) { return (v >> 12) & 0x3FFu; }
constexpr uint32_t icicleVkApiVersionPatch(uint32_t v) { return v & 0xFFFu; }

constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_APPLICATION_INFO = 0;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO = 1;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO = 2;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO = 3;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_SUBMIT_INFO = 4;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO = 5;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO = 12;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO = 16;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO = 18;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO = 29;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO = 30;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO = 32;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO = 33;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO = 34;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET = 35;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO = 39;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO = 40;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_FENCE_CREATE_INFO = 8;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO = 14;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO = 15;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO = 31;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO = 42;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER = 45;
constexpr VkStructureType ICICLE_VK_STRUCTURE_TYPE_MEMORY_BARRIER = 46;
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

constexpr VkFlags ICICLE_VK_QUEUE_COMPUTE_BIT = 0x00000002u;
constexpr VkFlags ICICLE_VK_BUFFER_USAGE_STORAGE_BUFFER_BIT = 0x00000020u;
constexpr uint32_t ICICLE_VK_SHARING_MODE_EXCLUSIVE = 0u;
constexpr VkFlags ICICLE_VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT = 0x00000002u;
constexpr VkFlags ICICLE_VK_MEMORY_PROPERTY_HOST_COHERENT_BIT = 0x00000004u;
constexpr uint32_t ICICLE_VK_DESCRIPTOR_TYPE_STORAGE_BUFFER = 7u;
constexpr VkFlags ICICLE_VK_SHADER_STAGE_COMPUTE_BIT = 0x00000020u;
constexpr uint32_t ICICLE_VK_PIPELINE_BIND_POINT_COMPUTE = 1u;
constexpr VkFlags ICICLE_VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT = 0x00000002u;
constexpr uint32_t ICICLE_VK_COMMAND_BUFFER_LEVEL_PRIMARY = 0u;
constexpr VkFlags ICICLE_VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT = 0x00000001u;
constexpr VkFlags ICICLE_VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT = 0x00000001u;
constexpr uint32_t ICICLE_VK_DESCRIPTOR_TYPE_SAMPLER = 0u;
constexpr uint32_t ICICLE_VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE = 2u;
constexpr uint32_t ICICLE_VK_DESCRIPTOR_TYPE_STORAGE_IMAGE = 3u;
constexpr uint32_t ICICLE_VK_FORMAT_R8G8B8A8_UNORM = 37u;
constexpr uint32_t ICICLE_VK_FORMAT_R16G16B16A16_SFLOAT = 97u;
constexpr uint32_t ICICLE_VK_IMAGE_TYPE_2D = 1u;
constexpr uint32_t ICICLE_VK_IMAGE_TILING_OPTIMAL = 0u;
constexpr VkFlags ICICLE_VK_IMAGE_USAGE_TRANSFER_DST_BIT = 0x00000002u;
constexpr VkFlags ICICLE_VK_IMAGE_USAGE_SAMPLED_BIT = 0x00000004u;
constexpr VkFlags ICICLE_VK_IMAGE_USAGE_STORAGE_BIT = 0x00000008u;
constexpr uint32_t ICICLE_VK_SAMPLE_COUNT_1_BIT = 0x00000001u;
constexpr uint32_t ICICLE_VK_IMAGE_LAYOUT_UNDEFINED = 0u;
constexpr uint32_t ICICLE_VK_IMAGE_LAYOUT_GENERAL = 1u;
constexpr uint32_t ICICLE_VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL = 5u;
constexpr uint32_t ICICLE_VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL = 7u;
constexpr uint32_t ICICLE_VK_IMAGE_VIEW_TYPE_2D = 1u;
constexpr VkFlags ICICLE_VK_IMAGE_ASPECT_COLOR_BIT = 0x00000001u;
constexpr uint32_t ICICLE_VK_FILTER_LINEAR = 1u;
constexpr uint32_t ICICLE_VK_SAMPLER_MIPMAP_MODE_NEAREST = 0u;
constexpr uint32_t ICICLE_VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE = 2u;
constexpr uint32_t ICICLE_VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK = 0u;
constexpr uint32_t ICICLE_VK_QUEUE_FAMILY_IGNORED = ~0u;
constexpr VkFlags ICICLE_VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT = 0x00000001u;
constexpr VkFlags ICICLE_VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT = 0x00000800u;
constexpr VkFlags ICICLE_VK_PIPELINE_STAGE_TRANSFER_BIT = 0x00001000u;
constexpr VkFlags ICICLE_VK_PIPELINE_STAGE_ALL_COMMANDS_BIT = 0x00010000u;
constexpr VkFlags ICICLE_VK_ACCESS_SHADER_READ_BIT = 0x00000020u;
constexpr VkFlags ICICLE_VK_ACCESS_SHADER_WRITE_BIT = 0x00000040u;
constexpr VkFlags ICICLE_VK_ACCESS_TRANSFER_READ_BIT = 0x00000800u;
constexpr VkFlags ICICLE_VK_ACCESS_TRANSFER_WRITE_BIT = 0x00001000u;
constexpr VkFlags ICICLE_VK_ACCESS_MEMORY_READ_BIT = 0x00008000u;
constexpr VkFlags ICICLE_VK_ACCESS_MEMORY_WRITE_BIT = 0x00010000u;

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

struct VkQueueFamilyProperties {
  VkFlags queueFlags;
  uint32_t queueCount;
  uint32_t timestampValidBits;
  uint32_t minImageTransferGranularity[3];
};

struct VkMemoryType {
  VkFlags propertyFlags;
  uint32_t heapIndex;
};

struct VkMemoryHeap {
  VkDeviceSize size;
  VkFlags flags;
};

struct VkPhysicalDeviceMemoryProperties {
  uint32_t memoryTypeCount;
  VkMemoryType memoryTypes[32];
  uint32_t memoryHeapCount;
  VkMemoryHeap memoryHeaps[16];
};

struct VkDeviceQueueCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  uint32_t queueFamilyIndex;
  uint32_t queueCount;
  const float* pQueuePriorities;
};

struct VkDeviceCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  uint32_t queueCreateInfoCount;
  const VkDeviceQueueCreateInfo* pQueueCreateInfos;
  uint32_t enabledLayerCount;
  const char* const* ppEnabledLayerNames;
  uint32_t enabledExtensionCount;
  const char* const* ppEnabledExtensionNames;
  const void* pEnabledFeatures;
};

struct VkBufferCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  VkDeviceSize size;
  VkFlags usage;
  uint32_t sharingMode;
  uint32_t queueFamilyIndexCount;
  const uint32_t* pQueueFamilyIndices;
};

struct VkMemoryRequirements {
  VkDeviceSize size;
  VkDeviceSize alignment;
  uint32_t memoryTypeBits;
};

struct VkMemoryAllocateInfo {
  VkStructureType sType;
  const void* pNext;
  VkDeviceSize allocationSize;
  uint32_t memoryTypeIndex;
};

struct VkShaderModuleCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  size_t codeSize;
  const uint32_t* pCode;
};

struct VkDescriptorSetLayoutBinding {
  uint32_t binding;
  uint32_t descriptorType;
  uint32_t descriptorCount;
  VkFlags stageFlags;
  const void* pImmutableSamplers;
};

struct VkDescriptorSetLayoutCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  uint32_t bindingCount;
  const VkDescriptorSetLayoutBinding* pBindings;
};

struct VkPushConstantRange {
  VkFlags stageFlags;
  uint32_t offset;
  uint32_t size;
};

struct VkPipelineLayoutCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  uint32_t setLayoutCount;
  const VkDescriptorSetLayout* pSetLayouts;
  uint32_t pushConstantRangeCount;
  const VkPushConstantRange* pPushConstantRanges;
};

struct VkPipelineShaderStageCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  uint32_t stage;
  VkShaderModule module;
  const char* pName;
  const void* pSpecializationInfo;
};

struct VkComputePipelineCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  VkPipelineShaderStageCreateInfo stage;
  VkPipelineLayout layout;
  VkPipeline basePipelineHandle;
  int32_t basePipelineIndex;
};

struct VkDescriptorPoolSize {
  uint32_t type;
  uint32_t descriptorCount;
};

struct VkDescriptorPoolCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  uint32_t maxSets;
  uint32_t poolSizeCount;
  const VkDescriptorPoolSize* pPoolSizes;
};

struct VkDescriptorSetAllocateInfo {
  VkStructureType sType;
  const void* pNext;
  VkDescriptorPool descriptorPool;
  uint32_t descriptorSetCount;
  const VkDescriptorSetLayout* pSetLayouts;
};

struct VkDescriptorBufferInfo {
  VkBuffer buffer;
  VkDeviceSize offset;
  VkDeviceSize range;
};

struct VkWriteDescriptorSet {
  VkStructureType sType;
  const void* pNext;
  VkDescriptorSet dstSet;
  uint32_t dstBinding;
  uint32_t dstArrayElement;
  uint32_t descriptorCount;
  uint32_t descriptorType;
  const void* pImageInfo;
  const VkDescriptorBufferInfo* pBufferInfo;
  const void* pTexelBufferView;
};

struct VkCommandPoolCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  uint32_t queueFamilyIndex;
};

struct VkCommandBufferAllocateInfo {
  VkStructureType sType;
  const void* pNext;
  VkCommandPool commandPool;
  uint32_t level;
  uint32_t commandBufferCount;
};

struct VkCommandBufferBeginInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  const void* pInheritanceInfo;
};

struct VkSubmitInfo {
  VkStructureType sType;
  const void* pNext;
  uint32_t waitSemaphoreCount;
  const VkSemaphore* pWaitSemaphores;
  const VkFlags* pWaitDstStageMask;
  uint32_t commandBufferCount;
  const VkCommandBuffer* pCommandBuffers;
  uint32_t signalSemaphoreCount;
  const VkSemaphore* pSignalSemaphores;
};

using PFN_vkGetInstanceProcAddr = PFN_vkVoidFunction (*)(VkInstance, const char*);
using PFN_vkGetDeviceProcAddr = PFN_vkVoidFunction (*)(VkDevice, const char*);
using PFN_vkCreateInstance = VkResult (*)(const VkInstanceCreateInfo*, const void*, VkInstance*);
using PFN_vkDestroyInstance = void (*)(VkInstance, const void*);
using PFN_vkEnumeratePhysicalDevices = VkResult (*)(VkInstance, uint32_t*, VkPhysicalDevice*);
using PFN_vkGetPhysicalDeviceProperties = void (*)(VkPhysicalDevice, VkPhysicalDevicePropertiesHeader*);
using PFN_vkGetPhysicalDeviceProperties2 = void (*)(VkPhysicalDevice, VkPhysicalDeviceProperties2*);
using PFN_vkGetPhysicalDeviceFeatures2 = void (*)(VkPhysicalDevice, VkPhysicalDeviceFeatures2*);
using PFN_vkGetPhysicalDeviceQueueFamilyProperties =
    void (*)(VkPhysicalDevice, uint32_t*, VkQueueFamilyProperties*);
using PFN_vkGetPhysicalDeviceMemoryProperties =
    void (*)(VkPhysicalDevice, VkPhysicalDeviceMemoryProperties*);
using PFN_vkEnumerateDeviceExtensionProperties =
    VkResult (*)(VkPhysicalDevice, const char*, uint32_t*, VkExtensionProperties*);
using PFN_vkGetPhysicalDeviceCooperativeMatrixPropertiesKHR =
    VkResult (*)(VkPhysicalDevice, uint32_t*, VkPhysicalDeviceCooperativeMatrixPropertiesKHR*);
using PFN_vkCreateDevice =
    VkResult (*)(VkPhysicalDevice, const VkDeviceCreateInfo*, const void*, VkDevice*);
using PFN_vkDestroyDevice = void (*)(VkDevice, const void*);
using PFN_vkGetDeviceQueue = void (*)(VkDevice, uint32_t, uint32_t, VkQueue*);
using PFN_vkDeviceWaitIdle = VkResult (*)(VkDevice);
using PFN_vkCreateBuffer =
    VkResult (*)(VkDevice, const VkBufferCreateInfo*, const void*, VkBuffer*);
using PFN_vkDestroyBuffer = void (*)(VkDevice, VkBuffer, const void*);
using PFN_vkGetBufferMemoryRequirements =
    void (*)(VkDevice, VkBuffer, VkMemoryRequirements*);
using PFN_vkAllocateMemory =
    VkResult (*)(VkDevice, const VkMemoryAllocateInfo*, const void*, VkDeviceMemory*);
using PFN_vkFreeMemory = void (*)(VkDevice, VkDeviceMemory, const void*);
using PFN_vkBindBufferMemory = VkResult (*)(VkDevice, VkBuffer, VkDeviceMemory, VkDeviceSize);
using PFN_vkMapMemory =
    VkResult (*)(VkDevice, VkDeviceMemory, VkDeviceSize, VkDeviceSize, VkFlags, void**);
using PFN_vkUnmapMemory = void (*)(VkDevice, VkDeviceMemory);
using PFN_vkCreateShaderModule =
    VkResult (*)(VkDevice, const VkShaderModuleCreateInfo*, const void*, VkShaderModule*);
using PFN_vkDestroyShaderModule = void (*)(VkDevice, VkShaderModule, const void*);
using PFN_vkCreateDescriptorSetLayout = VkResult (*)(
    VkDevice, const VkDescriptorSetLayoutCreateInfo*, const void*, VkDescriptorSetLayout*);
using PFN_vkDestroyDescriptorSetLayout = void (*)(VkDevice, VkDescriptorSetLayout, const void*);
using PFN_vkCreatePipelineLayout =
    VkResult (*)(VkDevice, const VkPipelineLayoutCreateInfo*, const void*, VkPipelineLayout*);
using PFN_vkDestroyPipelineLayout = void (*)(VkDevice, VkPipelineLayout, const void*);
using PFN_vkCreateComputePipelines = VkResult (*)(
    VkDevice, VkPipelineCache, uint32_t, const VkComputePipelineCreateInfo*, const void*,
    VkPipeline*);
using PFN_vkDestroyPipeline = void (*)(VkDevice, VkPipeline, const void*);
using PFN_vkCreateDescriptorPool =
    VkResult (*)(VkDevice, const VkDescriptorPoolCreateInfo*, const void*, VkDescriptorPool*);
using PFN_vkDestroyDescriptorPool = void (*)(VkDevice, VkDescriptorPool, const void*);
using PFN_vkAllocateDescriptorSets =
    VkResult (*)(VkDevice, const VkDescriptorSetAllocateInfo*, VkDescriptorSet*);
using PFN_vkUpdateDescriptorSets =
    void (*)(VkDevice, uint32_t, const VkWriteDescriptorSet*, uint32_t, const void*);
using PFN_vkCreateCommandPool =
    VkResult (*)(VkDevice, const VkCommandPoolCreateInfo*, const void*, VkCommandPool*);
using PFN_vkDestroyCommandPool = void (*)(VkDevice, VkCommandPool, const void*);
using PFN_vkAllocateCommandBuffers =
    VkResult (*)(VkDevice, const VkCommandBufferAllocateInfo*, VkCommandBuffer*);
using PFN_vkBeginCommandBuffer = VkResult (*)(VkCommandBuffer, const VkCommandBufferBeginInfo*);
using PFN_vkEndCommandBuffer = VkResult (*)(VkCommandBuffer);
using PFN_vkCmdBindPipeline = void (*)(VkCommandBuffer, uint32_t, VkPipeline);
using PFN_vkCmdBindDescriptorSets = void (*)(
    VkCommandBuffer, uint32_t, VkPipelineLayout, uint32_t, uint32_t, const VkDescriptorSet*,
    uint32_t, const uint32_t*);
using PFN_vkCmdPushConstants =
    void (*)(VkCommandBuffer, VkPipelineLayout, VkFlags, uint32_t, uint32_t, const void*);
using PFN_vkCmdDispatch = void (*)(VkCommandBuffer, uint32_t, uint32_t, uint32_t);
using PFN_vkQueueSubmit = VkResult (*)(VkQueue, uint32_t, const VkSubmitInfo*, VkFence);
using PFN_vkQueueWaitIdle = VkResult (*)(VkQueue);


struct VkExtent3D {
  uint32_t width;
  uint32_t height;
  uint32_t depth;
};

struct VkImageCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  uint32_t imageType;
  uint32_t format;
  VkExtent3D extent;
  uint32_t mipLevels;
  uint32_t arrayLayers;
  uint32_t samples;
  uint32_t tiling;
  VkFlags usage;
  uint32_t sharingMode;
  uint32_t queueFamilyIndexCount;
  const uint32_t* pQueueFamilyIndices;
  uint32_t initialLayout;
};

struct VkComponentMapping {
  uint32_t r;
  uint32_t g;
  uint32_t b;
  uint32_t a;
};

struct VkImageSubresourceRange {
  VkFlags aspectMask;
  uint32_t baseMipLevel;
  uint32_t levelCount;
  uint32_t baseArrayLayer;
  uint32_t layerCount;
};

struct VkImageViewCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  VkImage image;
  uint32_t viewType;
  uint32_t format;
  VkComponentMapping components;
  VkImageSubresourceRange subresourceRange;
};

struct VkSamplerCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
  uint32_t magFilter;
  uint32_t minFilter;
  uint32_t mipmapMode;
  uint32_t addressModeU;
  uint32_t addressModeV;
  uint32_t addressModeW;
  float mipLodBias;
  VkBool32 anisotropyEnable;
  float maxAnisotropy;
  VkBool32 compareEnable;
  uint32_t compareOp;
  float minLod;
  float maxLod;
  uint32_t borderColor;
  VkBool32 unnormalizedCoordinates;
};

struct VkDescriptorImageInfo {
  VkSampler sampler;
  VkImageView imageView;
  uint32_t imageLayout;
};

struct VkFenceCreateInfo {
  VkStructureType sType;
  const void* pNext;
  VkFlags flags;
};

struct VkMemoryBarrier {
  VkStructureType sType;
  const void* pNext;
  VkFlags srcAccessMask;
  VkFlags dstAccessMask;
};

struct VkImageMemoryBarrier {
  VkStructureType sType;
  const void* pNext;
  VkFlags srcAccessMask;
  VkFlags dstAccessMask;
  uint32_t oldLayout;
  uint32_t newLayout;
  uint32_t srcQueueFamilyIndex;
  uint32_t dstQueueFamilyIndex;
  VkImage image;
  VkImageSubresourceRange subresourceRange;
};

union VkClearColorValue {
  float float32[4];
  int32_t int32[4];
  uint32_t uint32[4];
};

using PFN_vkCreateImage =
    VkResult (*)(VkDevice, const VkImageCreateInfo*, const void*, VkImage*);
using PFN_vkDestroyImage = void (*)(VkDevice, VkImage, const void*);
using PFN_vkGetImageMemoryRequirements =
    void (*)(VkDevice, VkImage, VkMemoryRequirements*);
using PFN_vkBindImageMemory =
    VkResult (*)(VkDevice, VkImage, VkDeviceMemory, VkDeviceSize);
using PFN_vkCreateImageView =
    VkResult (*)(VkDevice, const VkImageViewCreateInfo*, const void*, VkImageView*);
using PFN_vkDestroyImageView = void (*)(VkDevice, VkImageView, const void*);
using PFN_vkCreateSampler =
    VkResult (*)(VkDevice, const VkSamplerCreateInfo*, const void*, VkSampler*);
using PFN_vkDestroySampler = void (*)(VkDevice, VkSampler, const void*);
using PFN_vkCreateFence =
    VkResult (*)(VkDevice, const VkFenceCreateInfo*, const void*, VkFence*);
using PFN_vkDestroyFence = void (*)(VkDevice, VkFence, const void*);
using PFN_vkWaitForFences =
    VkResult (*)(VkDevice, uint32_t, const VkFence*, VkBool32, uint64_t);
using PFN_vkResetFences = VkResult (*)(VkDevice, uint32_t, const VkFence*);
using PFN_vkResetCommandBuffer = VkResult (*)(VkCommandBuffer, VkFlags);
using PFN_vkCmdClearColorImage = void (*)(
    VkCommandBuffer, VkImage, uint32_t, const VkClearColorValue*, uint32_t,
    const VkImageSubresourceRange*);
using PFN_vkCmdPipelineBarrier = void (*)(
    VkCommandBuffer, VkFlags, VkFlags, VkFlags,
    uint32_t, const VkMemoryBarrier*,
    uint32_t, const void*,
    uint32_t, const VkImageMemoryBarrier*);

}  // namespace icicle::desktop
