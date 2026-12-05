#include "vulkan_compute_upscaler.h"

#include "upscale_spirv.h"
#include "vk_dyn.h"

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <limits>
#include <mutex>
#include <string>

namespace icicle::desktop {

namespace {

constexpr uint32_t kFrameRingSize = 3;

struct PushConstants {
  uint32_t renderWidth;
  uint32_t renderHeight;
  uint32_t displayWidth;
  uint32_t displayHeight;
  float jitterX;
  float jitterY;
  float motionScaleX;
  float motionScaleY;
  float sharpness;
  uint32_t resetHistory;
};

struct DeviceImage {
  VkImage image = 0;
  VkDeviceMemory memory = 0;
  VkImageView view = 0;
  uint32_t width = 0;
  uint32_t height = 0;
};

struct FrameSlot {
  VkCommandBuffer cmdBuf = nullptr;
  VkDescriptorSet descSet = 0;
  VkFence fence = 0;
  bool submitted = false;
};

template <typename Fn>
bool loadDeviceFn(
    PFN_vkGetDeviceProcAddr gdpa, VkDevice device, const char* name, Fn& out, std::string& err) {
  auto p = gdpa(device, name);
  if (!p) {
    err = std::string("Missing Vulkan device entry point: ") + name;
    return false;
  }
  out = reinterpret_cast<Fn>(p);
  return true;
}

template <typename Fn>
bool loadInstanceFn(
    PFN_vkGetInstanceProcAddr gipa, VkInstance instance, const char* name, Fn& out, std::string& err) {
  auto p = gipa(instance, name);
  if (!p) {
    err = std::string("Missing Vulkan instance entry point: ") + name;
    return false;
  }
  out = reinterpret_cast<Fn>(p);
  return true;
}

}  // namespace

struct VulkanComputeUpscaler::Impl {
  std::mutex evalMutex;
  // Borrowed from wgpu-native; never destroyed by this class.
  VkInstance instance = nullptr;
  VkPhysicalDevice physicalDevice = nullptr;
  VkDevice device = nullptr;
  VkQueue queue = nullptr;
  uint32_t queueFamilyIndex = 0;
  std::string deviceName;

  VkPhysicalDeviceMemoryProperties memProps{};

  // Owned Vulkan objects on the shared VkDevice.
  VkShaderModule shaderModule = 0;
  VkDescriptorSetLayout descSetLayout = 0;
  VkPipelineLayout pipelineLayout = 0;
  VkPipeline pipeline = 0;
  VkSampler linearSampler = 0;
  VkDescriptorPool descPool = 0;
  VkCommandPool cmdPool = 0;

  FrameSlot slots[kFrameRingSize]{};
  DeviceImage history[2]{};
  DeviceImage dummyZero{};
  bool historyImagesReady = false;
  bool dummyImageReady = false;
  uint32_t historyIndex = 0;
  uint32_t frameIndex = 0;

  // Device function pointers resolved from wgpu-native's vkGetDeviceProcAddr.
  PFN_vkGetPhysicalDeviceProperties pfnGetPhysProps = nullptr;
  PFN_vkGetPhysicalDeviceMemoryProperties pfnGetPhysMemProps = nullptr;
  PFN_vkCreateImage pfnCreateImage = nullptr;
  PFN_vkDestroyImage pfnDestroyImage = nullptr;
  PFN_vkGetImageMemoryRequirements pfnGetImageMemReqs = nullptr;
  PFN_vkAllocateMemory pfnAllocMem = nullptr;
  PFN_vkFreeMemory pfnFreeMem = nullptr;
  PFN_vkBindImageMemory pfnBindImageMem = nullptr;
  PFN_vkCreateImageView pfnCreateImageView = nullptr;
  PFN_vkDestroyImageView pfnDestroyImageView = nullptr;
  PFN_vkCreateSampler pfnCreateSampler = nullptr;
  PFN_vkDestroySampler pfnDestroySampler = nullptr;
  PFN_vkCreateShaderModule pfnCreateShader = nullptr;
  PFN_vkDestroyShaderModule pfnDestroyShader = nullptr;
  PFN_vkCreateDescriptorSetLayout pfnCreateDsl = nullptr;
  PFN_vkDestroyDescriptorSetLayout pfnDestroyDsl = nullptr;
  PFN_vkCreatePipelineLayout pfnCreatePipeLayout = nullptr;
  PFN_vkDestroyPipelineLayout pfnDestroyPipeLayout = nullptr;
  PFN_vkCreateComputePipelines pfnCreateComputePipes = nullptr;
  PFN_vkDestroyPipeline pfnDestroyPipe = nullptr;
  PFN_vkCreateDescriptorPool pfnCreateDescPool = nullptr;
  PFN_vkDestroyDescriptorPool pfnDestroyDescPool = nullptr;
  PFN_vkAllocateDescriptorSets pfnAllocDescSets = nullptr;
  PFN_vkUpdateDescriptorSets pfnUpdateDescSets = nullptr;
  PFN_vkCreateCommandPool pfnCreateCmdPool = nullptr;
  PFN_vkDestroyCommandPool pfnDestroyCmdPool = nullptr;
  PFN_vkAllocateCommandBuffers pfnAllocCmdBufs = nullptr;
  PFN_vkResetCommandBuffer pfnResetCmdBuf = nullptr;
  PFN_vkBeginCommandBuffer pfnBeginCmd = nullptr;
  PFN_vkEndCommandBuffer pfnEndCmd = nullptr;
  PFN_vkCmdBindPipeline pfnCmdBindPipe = nullptr;
  PFN_vkCmdBindDescriptorSets pfnCmdBindDescSets = nullptr;
  PFN_vkCmdPushConstants pfnCmdPushConstants = nullptr;
  PFN_vkCmdClearColorImage pfnCmdClearColorImage = nullptr;
  PFN_vkCmdPipelineBarrier pfnCmdPipelineBarrier = nullptr;
  PFN_vkCmdDispatch pfnCmdDispatch = nullptr;
  PFN_vkCreateFence pfnCreateFence = nullptr;
  PFN_vkDestroyFence pfnDestroyFence = nullptr;
  PFN_vkWaitForFences pfnWaitForFences = nullptr;
  PFN_vkResetFences pfnResetFences = nullptr;
  PFN_vkQueueSubmit pfnQueueSubmit = nullptr;

  void waitAllInFlight() {
    if (!device || !pfnWaitForFences) return;
    for (auto& slot : slots) {
      if (slot.submitted && slot.fence) {
        pfnWaitForFences(device, 1, &slot.fence, 1u, std::numeric_limits<uint64_t>::max());
        if (pfnResetFences) {
          pfnResetFences(device, 1, &slot.fence);
        }
        slot.submitted = false;
      }
    }
  }

  void destroyImage(DeviceImage& img) {
    if (!device) return;
    if (img.view && pfnDestroyImageView) pfnDestroyImageView(device, img.view, nullptr);
    if (img.image && pfnDestroyImage) pfnDestroyImage(device, img.image, nullptr);
    if (img.memory && pfnFreeMem) pfnFreeMem(device, img.memory, nullptr);
    img = {};
  }

  ~Impl() {
    if (!device) return;
    waitAllInFlight();
    destroyImage(history[0]);
    destroyImage(history[1]);
    destroyImage(dummyZero);
    for (auto& slot : slots) {
      if (slot.fence && pfnDestroyFence) {
        pfnDestroyFence(device, slot.fence, nullptr);
        slot.fence = 0;
      }
    }
    if (cmdPool && pfnDestroyCmdPool) pfnDestroyCmdPool(device, cmdPool, nullptr);
    if (descPool && pfnDestroyDescPool) pfnDestroyDescPool(device, descPool, nullptr);
    if (linearSampler && pfnDestroySampler) pfnDestroySampler(device, linearSampler, nullptr);
    if (pipeline && pfnDestroyPipe) pfnDestroyPipe(device, pipeline, nullptr);
    if (pipelineLayout && pfnDestroyPipeLayout) pfnDestroyPipeLayout(device, pipelineLayout, nullptr);
    if (descSetLayout && pfnDestroyDsl) pfnDestroyDsl(device, descSetLayout, nullptr);
    if (shaderModule && pfnDestroyShader) pfnDestroyShader(device, shaderModule, nullptr);
  }

  bool findMemoryType(uint32_t typeBits, VkFlags preferredProps, uint32_t& indexOut) const {
    for (uint32_t i = 0; i < memProps.memoryTypeCount; ++i) {
      if ((typeBits & (1u << i)) != 0 &&
          (memProps.memoryTypes[i].propertyFlags & preferredProps) == preferredProps) {
        indexOut = i;
        return true;
      }
    }
    for (uint32_t i = 0; i < memProps.memoryTypeCount; ++i) {
      if ((typeBits & (1u << i)) != 0) {
        indexOut = i;
        return true;
      }
    }
    return false;
  }

  bool createImage2D(
      uint32_t width,
      uint32_t height,
      uint32_t format,
      VkFlags usage,
      DeviceImage& out,
      std::string& err) {
    destroyImage(out);

    VkImageCreateInfo ici{};
    ici.sType = ICICLE_VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO;
    ici.imageType = ICICLE_VK_IMAGE_TYPE_2D;
    ici.format = format;
    ici.extent = {width, height, 1};
    ici.mipLevels = 1;
    ici.arrayLayers = 1;
    ici.samples = ICICLE_VK_SAMPLE_COUNT_1_BIT;
    ici.tiling = ICICLE_VK_IMAGE_TILING_OPTIMAL;
    ici.usage = usage;
    ici.sharingMode = ICICLE_VK_SHARING_MODE_EXCLUSIVE;
    ici.initialLayout = ICICLE_VK_IMAGE_LAYOUT_UNDEFINED;

    if (pfnCreateImage(device, &ici, nullptr, &out.image) != ICICLE_VK_SUCCESS) {
      err = "vkCreateImage failed for upscaler texture";
      return false;
    }

    VkMemoryRequirements req{};
    pfnGetImageMemReqs(device, out.image, &req);
    uint32_t memIdx = 0;
    if (!findMemoryType(req.memoryTypeBits, ICICLE_VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, memIdx)) {
      destroyImage(out);
      err = "No compatible Vulkan memory type found for upscaler image";
      return false;
    }

    VkMemoryAllocateInfo mai{};
    mai.sType = ICICLE_VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
    mai.allocationSize = req.size;
    mai.memoryTypeIndex = memIdx;
    if (pfnAllocMem(device, &mai, nullptr, &out.memory) != ICICLE_VK_SUCCESS) {
      destroyImage(out);
      err = "vkAllocateMemory failed for upscaler image";
      return false;
    }

    if (pfnBindImageMem(device, out.image, out.memory, 0) != ICICLE_VK_SUCCESS) {
      destroyImage(out);
      err = "vkBindImageMemory failed for upscaler image";
      return false;
    }

    VkImageViewCreateInfo vci{};
    vci.sType = ICICLE_VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
    vci.image = out.image;
    vci.viewType = ICICLE_VK_IMAGE_VIEW_TYPE_2D;
    vci.format = format;
    vci.subresourceRange.aspectMask = ICICLE_VK_IMAGE_ASPECT_COLOR_BIT;
    vci.subresourceRange.baseMipLevel = 0;
    vci.subresourceRange.levelCount = 1;
    vci.subresourceRange.baseArrayLayer = 0;
    vci.subresourceRange.layerCount = 1;

    if (pfnCreateImageView(device, &vci, nullptr, &out.view) != ICICLE_VK_SUCCESS) {
      destroyImage(out);
      err = "vkCreateImageView failed for upscaler image";
      return false;
    }

    out.width = width;
    out.height = height;
    return true;
  }

  bool ensureHistoryImages(uint32_t dw, uint32_t dh, std::string& err) {
    if (history[0].image != 0 && history[0].width == dw && history[0].height == dh) {
      return true;
    }
    waitAllInFlight();
    const VkFlags usage =
        ICICLE_VK_IMAGE_USAGE_SAMPLED_BIT | ICICLE_VK_IMAGE_USAGE_STORAGE_BIT |
        ICICLE_VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    if (!createImage2D(dw, dh, ICICLE_VK_FORMAT_R16G16B16A16_SFLOAT, usage, history[0], err)) {
      return false;
    }
    if (!createImage2D(dw, dh, ICICLE_VK_FORMAT_R16G16B16A16_SFLOAT, usage, history[1], err)) {
      destroyImage(history[0]);
      return false;
    }
    historyImagesReady = false;
    historyIndex = 0;
    return true;
  }
};

VulkanComputeUpscaler::VulkanComputeUpscaler(std::unique_ptr<Impl> impl)
    : impl_(std::move(impl)) {}

VulkanComputeUpscaler::~VulkanComputeUpscaler() = default;

const std::string& VulkanComputeUpscaler::deviceName() const {
  return impl_->deviceName;
}

std::unique_ptr<VulkanComputeUpscaler> VulkanComputeUpscaler::create(
    const NativeVulkanDeviceHandles& handles,
    uint32_t renderWidth,
    uint32_t renderHeight,
    uint32_t displayWidth,
    uint32_t displayHeight,
    std::string& errorOut) {
  (void)renderWidth;
  (void)renderHeight;
  if (!handles.valid()) {
    errorOut = "Zero-copy Vulkan Compute upscaler requires valid shared Vulkan device handles";
    return nullptr;
  }

  auto impl = std::make_unique<Impl>();
  impl->instance = reinterpret_cast<VkInstance>(static_cast<uintptr_t>(handles.instance));
  impl->physicalDevice =
      reinterpret_cast<VkPhysicalDevice>(static_cast<uintptr_t>(handles.physicalDevice));
  impl->device = reinterpret_cast<VkDevice>(static_cast<uintptr_t>(handles.device));
  impl->queue = reinterpret_cast<VkQueue>(static_cast<uintptr_t>(handles.queue));
  impl->queueFamilyIndex = handles.queueFamilyIndex;

  auto gipa = reinterpret_cast<PFN_vkGetInstanceProcAddr>(
      static_cast<uintptr_t>(handles.getInstanceProcAddr));
  auto gdpa = reinterpret_cast<PFN_vkGetDeviceProcAddr>(
      static_cast<uintptr_t>(handles.getDeviceProcAddr));

  if (!loadInstanceFn(gipa, impl->instance, "vkGetPhysicalDeviceProperties", impl->pfnGetPhysProps, errorOut) ||
      !loadInstanceFn(gipa, impl->instance, "vkGetPhysicalDeviceMemoryProperties", impl->pfnGetPhysMemProps, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCreateImage", impl->pfnCreateImage, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkDestroyImage", impl->pfnDestroyImage, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkGetImageMemoryRequirements", impl->pfnGetImageMemReqs, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkAllocateMemory", impl->pfnAllocMem, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkFreeMemory", impl->pfnFreeMem, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkBindImageMemory", impl->pfnBindImageMem, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCreateImageView", impl->pfnCreateImageView, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkDestroyImageView", impl->pfnDestroyImageView, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCreateSampler", impl->pfnCreateSampler, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkDestroySampler", impl->pfnDestroySampler, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCreateShaderModule", impl->pfnCreateShader, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkDestroyShaderModule", impl->pfnDestroyShader, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCreateDescriptorSetLayout", impl->pfnCreateDsl, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkDestroyDescriptorSetLayout", impl->pfnDestroyDsl, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCreatePipelineLayout", impl->pfnCreatePipeLayout, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkDestroyPipelineLayout", impl->pfnDestroyPipeLayout, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCreateComputePipelines", impl->pfnCreateComputePipes, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkDestroyPipeline", impl->pfnDestroyPipe, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCreateDescriptorPool", impl->pfnCreateDescPool, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkDestroyDescriptorPool", impl->pfnDestroyDescPool, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkAllocateDescriptorSets", impl->pfnAllocDescSets, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkUpdateDescriptorSets", impl->pfnUpdateDescSets, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCreateCommandPool", impl->pfnCreateCmdPool, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkDestroyCommandPool", impl->pfnDestroyCmdPool, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkAllocateCommandBuffers", impl->pfnAllocCmdBufs, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkResetCommandBuffer", impl->pfnResetCmdBuf, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkBeginCommandBuffer", impl->pfnBeginCmd, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkEndCommandBuffer", impl->pfnEndCmd, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCmdBindPipeline", impl->pfnCmdBindPipe, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCmdBindDescriptorSets", impl->pfnCmdBindDescSets, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCmdPushConstants", impl->pfnCmdPushConstants, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCmdClearColorImage", impl->pfnCmdClearColorImage, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCmdPipelineBarrier", impl->pfnCmdPipelineBarrier, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCmdDispatch", impl->pfnCmdDispatch, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkCreateFence", impl->pfnCreateFence, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkDestroyFence", impl->pfnDestroyFence, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkWaitForFences", impl->pfnWaitForFences, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkResetFences", impl->pfnResetFences, errorOut) ||
      !loadDeviceFn(gdpa, impl->device, "vkQueueSubmit", impl->pfnQueueSubmit, errorOut)) {
    return nullptr;
  }

  VkPhysicalDevicePropertiesHeader props{};
  impl->pfnGetPhysProps(impl->physicalDevice, &props);
  impl->deviceName = props.deviceName;
  impl->pfnGetPhysMemProps(impl->physicalDevice, &impl->memProps);

  // Shader module.
  VkShaderModuleCreateInfo smci{};
  smci.sType = ICICLE_VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
  smci.codeSize = kUpscaleComputeSpirvSize;
  smci.pCode = kUpscaleComputeSpirv;
  if (impl->pfnCreateShader(impl->device, &smci, nullptr, &impl->shaderModule) != ICICLE_VK_SUCCESS) {
    errorOut = "vkCreateShaderModule failed for upscaler compute SPIR-V";
    return nullptr;
  }

  // Descriptor set layout:
  // 0: color (SAMPLED_IMAGE), 1: motion (SAMPLED_IMAGE), 2: reactive (SAMPLED_IMAGE),
  // 3: linearSampler (SAMPLER), 4: prevHistory (SAMPLED_IMAGE),
  // 5: nextHistory (STORAGE_IMAGE), 6: output (STORAGE_IMAGE).
  VkDescriptorSetLayoutBinding bindings[7]{};
  const uint32_t bindingTypes[7] = {
      ICICLE_VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
      ICICLE_VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
      ICICLE_VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
      ICICLE_VK_DESCRIPTOR_TYPE_SAMPLER,
      ICICLE_VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
      ICICLE_VK_DESCRIPTOR_TYPE_STORAGE_IMAGE,
      ICICLE_VK_DESCRIPTOR_TYPE_STORAGE_IMAGE,
  };
  for (uint32_t i = 0; i < 7; ++i) {
    bindings[i].binding = i;
    bindings[i].descriptorType = bindingTypes[i];
    bindings[i].descriptorCount = 1;
    bindings[i].stageFlags = ICICLE_VK_SHADER_STAGE_COMPUTE_BIT;
  }
  VkDescriptorSetLayoutCreateInfo dslci{};
  dslci.sType = ICICLE_VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO;
  dslci.bindingCount = 7;
  dslci.pBindings = bindings;
  if (impl->pfnCreateDsl(impl->device, &dslci, nullptr, &impl->descSetLayout) != ICICLE_VK_SUCCESS) {
    errorOut = "vkCreateDescriptorSetLayout failed";
    return nullptr;
  }

  VkPushConstantRange pcRange{};
  pcRange.stageFlags = ICICLE_VK_SHADER_STAGE_COMPUTE_BIT;
  pcRange.offset = 0;
  pcRange.size = sizeof(PushConstants);

  VkPipelineLayoutCreateInfo plci{};
  plci.sType = ICICLE_VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO;
  plci.setLayoutCount = 1;
  plci.pSetLayouts = &impl->descSetLayout;
  plci.pushConstantRangeCount = 1;
  plci.pPushConstantRanges = &pcRange;
  if (impl->pfnCreatePipeLayout(impl->device, &plci, nullptr, &impl->pipelineLayout) !=
      ICICLE_VK_SUCCESS) {
    errorOut = "vkCreatePipelineLayout failed";
    return nullptr;
  }

  VkComputePipelineCreateInfo cpci{};
  cpci.sType = ICICLE_VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO;
  cpci.stage.sType = ICICLE_VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
  cpci.stage.stage = ICICLE_VK_SHADER_STAGE_COMPUTE_BIT;
  cpci.stage.module = impl->shaderModule;
  cpci.stage.pName = "main";
  cpci.layout = impl->pipelineLayout;
  cpci.basePipelineIndex = -1;
  if (impl->pfnCreateComputePipes(impl->device, 0, 1, &cpci, nullptr, &impl->pipeline) !=
      ICICLE_VK_SUCCESS) {
    errorOut = "vkCreateComputePipelines failed";
    return nullptr;
  }

  VkSamplerCreateInfo sci{};
  sci.sType = ICICLE_VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO;
  sci.magFilter = ICICLE_VK_FILTER_LINEAR;
  sci.minFilter = ICICLE_VK_FILTER_LINEAR;
  sci.mipmapMode = ICICLE_VK_SAMPLER_MIPMAP_MODE_NEAREST;
  sci.addressModeU = ICICLE_VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
  sci.addressModeV = ICICLE_VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
  sci.addressModeW = ICICLE_VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
  sci.maxLod = 1.0f;
  sci.borderColor = ICICLE_VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK;
  if (impl->pfnCreateSampler(impl->device, &sci, nullptr, &impl->linearSampler) !=
      ICICLE_VK_SUCCESS) {
    errorOut = "vkCreateSampler failed";
    return nullptr;
  }

  VkDescriptorPoolSize poolSizes[3]{
      {ICICLE_VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 4 * kFrameRingSize},
      {ICICLE_VK_DESCRIPTOR_TYPE_SAMPLER, 1 * kFrameRingSize},
      {ICICLE_VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 2 * kFrameRingSize},
  };
  VkDescriptorPoolCreateInfo dpci{};
  dpci.sType = ICICLE_VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO;
  dpci.maxSets = kFrameRingSize;
  dpci.poolSizeCount = 3;
  dpci.pPoolSizes = poolSizes;
  if (impl->pfnCreateDescPool(impl->device, &dpci, nullptr, &impl->descPool) != ICICLE_VK_SUCCESS) {
    errorOut = "vkCreateDescriptorPool failed";
    return nullptr;
  }

  VkDescriptorSetLayout setLayouts[kFrameRingSize];
  VkDescriptorSet descSets[kFrameRingSize]{};
  for (uint32_t i = 0; i < kFrameRingSize; ++i) setLayouts[i] = impl->descSetLayout;
  VkDescriptorSetAllocateInfo dsai{};
  dsai.sType = ICICLE_VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO;
  dsai.descriptorPool = impl->descPool;
  dsai.descriptorSetCount = kFrameRingSize;
  dsai.pSetLayouts = setLayouts;
  if (impl->pfnAllocDescSets(impl->device, &dsai, descSets) != ICICLE_VK_SUCCESS) {
    errorOut = "vkAllocateDescriptorSets failed";
    return nullptr;
  }

  VkCommandPoolCreateInfo cmdPci{};
  cmdPci.sType = ICICLE_VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO;
  cmdPci.flags = ICICLE_VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
  cmdPci.queueFamilyIndex = impl->queueFamilyIndex;
  if (impl->pfnCreateCmdPool(impl->device, &cmdPci, nullptr, &impl->cmdPool) != ICICLE_VK_SUCCESS) {
    errorOut = "vkCreateCommandPool failed";
    return nullptr;
  }

  VkCommandBuffer cmdBufs[kFrameRingSize]{};
  VkCommandBufferAllocateInfo cbai{};
  cbai.sType = ICICLE_VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO;
  cbai.commandPool = impl->cmdPool;
  cbai.level = ICICLE_VK_COMMAND_BUFFER_LEVEL_PRIMARY;
  cbai.commandBufferCount = kFrameRingSize;
  if (impl->pfnAllocCmdBufs(impl->device, &cbai, cmdBufs) != ICICLE_VK_SUCCESS) {
    errorOut = "vkAllocateCommandBuffers failed";
    return nullptr;
  }

  VkFenceCreateInfo fci{};
  fci.sType = ICICLE_VK_STRUCTURE_TYPE_FENCE_CREATE_INFO;
  for (uint32_t i = 0; i < kFrameRingSize; ++i) {
    impl->slots[i].descSet = descSets[i];
    impl->slots[i].cmdBuf = cmdBufs[i];
    if (impl->pfnCreateFence(impl->device, &fci, nullptr, &impl->slots[i].fence) !=
        ICICLE_VK_SUCCESS) {
      errorOut = "vkCreateFence failed";
      return nullptr;
    }
  }

  // 1x1 zero dummy image for optional motion / reactive inputs.
  if (!impl->createImage2D(
          1,
          1,
          ICICLE_VK_FORMAT_R8G8B8A8_UNORM,
          ICICLE_VK_IMAGE_USAGE_SAMPLED_BIT | ICICLE_VK_IMAGE_USAGE_TRANSFER_DST_BIT,
          impl->dummyZero,
          errorOut)) {
    return nullptr;
  }
  if (!impl->ensureHistoryImages(
          std::max(1u, displayWidth), std::max(1u, displayHeight), errorOut)) {
    return nullptr;
  }

  return std::unique_ptr<VulkanComputeUpscaler>(new VulkanComputeUpscaler(std::move(impl)));
}

bool VulkanComputeUpscaler::evaluate(const UpscalerEvaluateParams& params, std::string& errorOut) {
  std::lock_guard<std::mutex> lock(impl_->evalMutex);
  if (params.renderWidth == 0 || params.renderHeight == 0 ||
      params.displayWidth == 0 || params.displayHeight == 0) {
    errorOut = "Upscaler dimensions must be positive";
    return false;
  }
  if (params.vulkan.colorView == 0 || params.vulkan.outputView == 0) {
    errorOut = "Zero-copy Vulkan Compute dispatch requires valid colorView and outputView";
    return false;
  }

  const bool sizeChanged =
      impl_->history[0].width != params.displayWidth ||
      impl_->history[0].height != params.displayHeight;
  if (!impl_->ensureHistoryImages(params.displayWidth, params.displayHeight, errorOut)) {
    return false;
  }

  FrameSlot& slot = impl_->slots[impl_->frameIndex % kFrameRingSize];
  if (slot.submitted) {
    if (impl_->pfnWaitForFences(
            impl_->device, 1, &slot.fence, 1u, std::numeric_limits<uint64_t>::max()) !=
        ICICLE_VK_SUCCESS) {
      errorOut = "vkWaitForFences failed";
      return false;
    }
    if (impl_->pfnResetFences(impl_->device, 1, &slot.fence) != ICICLE_VK_SUCCESS) {
      errorOut = "vkResetFences failed";
      return false;
    }
    slot.submitted = false;
  }

  const uint32_t prevHist = impl_->historyIndex;
  const uint32_t nextHist = prevHist ^ 1u;
  const bool resetHistory = params.resetHistory || sizeChanged || !impl_->historyImagesReady;

  const VkImageView colorView = params.vulkan.colorView;
  const VkImageView motionView =
      params.vulkan.motionView ? params.vulkan.motionView : impl_->dummyZero.view;
  const VkImageView reactiveView =
      params.vulkan.reactiveView ? params.vulkan.reactiveView : impl_->dummyZero.view;
  const VkImageView outputView = params.vulkan.outputView;

  VkDescriptorImageInfo imgInfos[7]{};
  imgInfos[0] = {0, colorView, ICICLE_VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
  imgInfos[1] = {0, motionView, ICICLE_VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
  imgInfos[2] = {0, reactiveView, ICICLE_VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
  imgInfos[3] = {impl_->linearSampler, 0, ICICLE_VK_IMAGE_LAYOUT_UNDEFINED};
  imgInfos[4] = {0, impl_->history[prevHist].view, ICICLE_VK_IMAGE_LAYOUT_GENERAL};
  imgInfos[5] = {0, impl_->history[nextHist].view, ICICLE_VK_IMAGE_LAYOUT_GENERAL};
  imgInfos[6] = {0, outputView, ICICLE_VK_IMAGE_LAYOUT_GENERAL};

  const uint32_t descTypes[7] = {
      ICICLE_VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
      ICICLE_VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
      ICICLE_VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
      ICICLE_VK_DESCRIPTOR_TYPE_SAMPLER,
      ICICLE_VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
      ICICLE_VK_DESCRIPTOR_TYPE_STORAGE_IMAGE,
      ICICLE_VK_DESCRIPTOR_TYPE_STORAGE_IMAGE,
  };

  VkWriteDescriptorSet writes[7]{};
  for (uint32_t i = 0; i < 7; ++i) {
    writes[i].sType = ICICLE_VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    writes[i].dstSet = slot.descSet;
    writes[i].dstBinding = i;
    writes[i].descriptorCount = 1;
    writes[i].descriptorType = descTypes[i];
    writes[i].pImageInfo = &imgInfos[i];
  }
  impl_->pfnUpdateDescSets(impl_->device, 7, writes, 0, nullptr);

  if (impl_->pfnResetCmdBuf(slot.cmdBuf, 0) != ICICLE_VK_SUCCESS) {
    errorOut = "vkResetCommandBuffer failed";
    return false;
  }

  VkCommandBufferBeginInfo cbbi{};
  cbbi.sType = ICICLE_VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO;
  cbbi.flags = ICICLE_VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
  if (impl_->pfnBeginCmd(slot.cmdBuf, &cbbi) != ICICLE_VK_SUCCESS) {
    errorOut = "vkBeginCommandBuffer failed";
    return false;
  }

  VkImageSubresourceRange colorRange{};
  colorRange.aspectMask = ICICLE_VK_IMAGE_ASPECT_COLOR_BIT;
  colorRange.baseMipLevel = 0;
  colorRange.levelCount = 1;
  colorRange.baseArrayLayer = 0;
  colorRange.layerCount = 1;

  // One-time GPU initialization of 1x1 zero dummy image.
  if (!impl_->dummyImageReady) {
    VkImageMemoryBarrier toClear{};
    toClear.sType = ICICLE_VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    toClear.srcAccessMask = 0;
    toClear.dstAccessMask = ICICLE_VK_ACCESS_TRANSFER_WRITE_BIT;
    toClear.oldLayout = ICICLE_VK_IMAGE_LAYOUT_UNDEFINED;
    toClear.newLayout = ICICLE_VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    toClear.srcQueueFamilyIndex = ICICLE_VK_QUEUE_FAMILY_IGNORED;
    toClear.dstQueueFamilyIndex = ICICLE_VK_QUEUE_FAMILY_IGNORED;
    toClear.image = impl_->dummyZero.image;
    toClear.subresourceRange = colorRange;
    impl_->pfnCmdPipelineBarrier(
        slot.cmdBuf,
        ICICLE_VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
        ICICLE_VK_PIPELINE_STAGE_TRANSFER_BIT,
        0,
        0, nullptr,
        0, nullptr,
        1, &toClear);

    VkClearColorValue zero{};
    impl_->pfnCmdClearColorImage(
        slot.cmdBuf,
        impl_->dummyZero.image,
        ICICLE_VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
        &zero,
        1,
        &colorRange);

    VkImageMemoryBarrier toSample{};
    toSample.sType = ICICLE_VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    toSample.srcAccessMask = ICICLE_VK_ACCESS_TRANSFER_WRITE_BIT;
    toSample.dstAccessMask = ICICLE_VK_ACCESS_SHADER_READ_BIT;
    toSample.oldLayout = ICICLE_VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    toSample.newLayout = ICICLE_VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    toSample.srcQueueFamilyIndex = ICICLE_VK_QUEUE_FAMILY_IGNORED;
    toSample.dstQueueFamilyIndex = ICICLE_VK_QUEUE_FAMILY_IGNORED;
    toSample.image = impl_->dummyZero.image;
    toSample.subresourceRange = colorRange;
    impl_->pfnCmdPipelineBarrier(
        slot.cmdBuf,
        ICICLE_VK_PIPELINE_STAGE_TRANSFER_BIT,
        ICICLE_VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
        0,
        0, nullptr,
        0, nullptr,
        1, &toSample);
    impl_->dummyImageReady = true;
  }

  // One-time GPU initialization of internal history ping-pong images.
  if (!impl_->historyImagesReady) {
    VkImageMemoryBarrier toClear[2]{};
    for (int i = 0; i < 2; ++i) {
      toClear[i].sType = ICICLE_VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
      toClear[i].srcAccessMask = 0;
      toClear[i].dstAccessMask = ICICLE_VK_ACCESS_TRANSFER_WRITE_BIT;
      toClear[i].oldLayout = ICICLE_VK_IMAGE_LAYOUT_UNDEFINED;
      toClear[i].newLayout = ICICLE_VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
      toClear[i].srcQueueFamilyIndex = ICICLE_VK_QUEUE_FAMILY_IGNORED;
      toClear[i].dstQueueFamilyIndex = ICICLE_VK_QUEUE_FAMILY_IGNORED;
      toClear[i].image = impl_->history[i].image;
      toClear[i].subresourceRange = colorRange;
    }
    impl_->pfnCmdPipelineBarrier(
        slot.cmdBuf,
        ICICLE_VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
        ICICLE_VK_PIPELINE_STAGE_TRANSFER_BIT,
        0,
        0, nullptr,
        0, nullptr,
        2, toClear);

    VkClearColorValue zero{};
    impl_->pfnCmdClearColorImage(
        slot.cmdBuf, impl_->history[0].image, ICICLE_VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &zero, 1, &colorRange);
    impl_->pfnCmdClearColorImage(
        slot.cmdBuf, impl_->history[1].image, ICICLE_VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &zero, 1, &colorRange);

    VkImageMemoryBarrier toGeneral[2]{};
    for (int i = 0; i < 2; ++i) {
      toGeneral[i].sType = ICICLE_VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
      toGeneral[i].srcAccessMask = ICICLE_VK_ACCESS_TRANSFER_WRITE_BIT;
      toGeneral[i].dstAccessMask =
          ICICLE_VK_ACCESS_SHADER_READ_BIT | ICICLE_VK_ACCESS_SHADER_WRITE_BIT;
      toGeneral[i].oldLayout = ICICLE_VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
      toGeneral[i].newLayout = ICICLE_VK_IMAGE_LAYOUT_GENERAL;
      toGeneral[i].srcQueueFamilyIndex = ICICLE_VK_QUEUE_FAMILY_IGNORED;
      toGeneral[i].dstQueueFamilyIndex = ICICLE_VK_QUEUE_FAMILY_IGNORED;
      toGeneral[i].image = impl_->history[i].image;
      toGeneral[i].subresourceRange = colorRange;
    }
    impl_->pfnCmdPipelineBarrier(
        slot.cmdBuf,
        ICICLE_VK_PIPELINE_STAGE_TRANSFER_BIT,
        ICICLE_VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
        0,
        0, nullptr,
        0, nullptr,
        2, toGeneral);
    impl_->historyImagesReady = true;
  }

  // Ensure prior wgpu submissions and previous frame's history write are visible to compute.
  VkMemoryBarrier preBarrier{};
  preBarrier.sType = ICICLE_VK_STRUCTURE_TYPE_MEMORY_BARRIER;
  preBarrier.srcAccessMask = ICICLE_VK_ACCESS_MEMORY_WRITE_BIT;
  preBarrier.dstAccessMask = ICICLE_VK_ACCESS_SHADER_READ_BIT | ICICLE_VK_ACCESS_SHADER_WRITE_BIT;
  impl_->pfnCmdPipelineBarrier(
      slot.cmdBuf,
      ICICLE_VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,
      ICICLE_VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
      0,
      1, &preBarrier,
      0, nullptr,
      0, nullptr);

  PushConstants pc{};
  pc.renderWidth = params.renderWidth;
  pc.renderHeight = params.renderHeight;
  pc.displayWidth = params.displayWidth;
  pc.displayHeight = params.displayHeight;
  pc.jitterX = params.jitterX;
  pc.jitterY = params.jitterY;
  pc.motionScaleX = params.motionScaleX;
  pc.motionScaleY = params.motionScaleY;
  pc.sharpness = std::clamp(params.sharpness, 0.0f, 1.0f);
  pc.resetHistory = resetHistory ? 1u : 0u;

  impl_->pfnCmdBindPipe(slot.cmdBuf, ICICLE_VK_PIPELINE_BIND_POINT_COMPUTE, impl_->pipeline);
  impl_->pfnCmdBindDescSets(
      slot.cmdBuf,
      ICICLE_VK_PIPELINE_BIND_POINT_COMPUTE,
      impl_->pipelineLayout,
      0,
      1,
      &slot.descSet,
      0,
      nullptr);
  impl_->pfnCmdPushConstants(
      slot.cmdBuf,
      impl_->pipelineLayout,
      ICICLE_VK_SHADER_STAGE_COMPUTE_BIT,
      0,
      sizeof(pc),
      &pc);
  impl_->pfnCmdDispatch(
      slot.cmdBuf,
      (params.displayWidth + 7u) / 8u,
      (params.displayHeight + 7u) / 8u,
      1u);

  // Make output and history writes visible to subsequent wgpu passes (tonemap, next frame).
  VkMemoryBarrier postBarrier{};
  postBarrier.sType = ICICLE_VK_STRUCTURE_TYPE_MEMORY_BARRIER;
  postBarrier.srcAccessMask = ICICLE_VK_ACCESS_SHADER_WRITE_BIT;
  postBarrier.dstAccessMask =
      ICICLE_VK_ACCESS_SHADER_READ_BIT | ICICLE_VK_ACCESS_TRANSFER_READ_BIT |
      ICICLE_VK_ACCESS_MEMORY_READ_BIT;
  impl_->pfnCmdPipelineBarrier(
      slot.cmdBuf,
      ICICLE_VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
      ICICLE_VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,
      0,
      1, &postBarrier,
      0, nullptr,
      0, nullptr);

  if (impl_->pfnEndCmd(slot.cmdBuf) != ICICLE_VK_SUCCESS) {
    errorOut = "vkEndCommandBuffer failed";
    return false;
  }

  VkSubmitInfo si{};
  si.sType = ICICLE_VK_STRUCTURE_TYPE_SUBMIT_INFO;
  si.commandBufferCount = 1;
  si.pCommandBuffers = &slot.cmdBuf;
  if (impl_->pfnQueueSubmit(impl_->queue, 1, &si, slot.fence) != ICICLE_VK_SUCCESS) {
    errorOut = "vkQueueSubmit failed for upscaler compute dispatch";
    return false;
  }

  slot.submitted = true;
  impl_->historyIndex = nextHist;
  impl_->frameIndex++;
  return true;
}

}  // namespace icicle::desktop
