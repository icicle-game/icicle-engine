#include "vulkan_compute_upscaler.h"

#include "dynlib.h"
#include "upscale_spirv.h"
#include "vk_dyn.h"

#include <cstring>
#include <vector>

namespace icicle::desktop {
namespace {

struct UpscalePushConstants {
  uint32_t renderW;
  uint32_t renderH;
  uint32_t displayW;
  uint32_t displayH;
  float jitterX;
  float jitterY;
  float blendAlpha;
  float sharpness;
};

struct MappedBuffer {
  VkBuffer buffer = 0;
  VkDeviceMemory memory = 0;
  void* mapped = nullptr;
  VkDeviceSize size = 0;
};

}  // namespace

struct VulkanComputeUpscaler::Impl {
  DynLibHandle lib = nullptr;
  VkInstance instance = nullptr;
  VkPhysicalDevice physicalDevice = nullptr;
  VkDevice device = nullptr;
  VkQueue queue = nullptr;
  uint32_t queueFamilyIndex = 0;
  VkPhysicalDeviceMemoryProperties memProps{};

  VkShaderModule shaderModule = 0;
  VkDescriptorSetLayout descSetLayout = 0;
  VkPipelineLayout pipelineLayout = 0;
  VkPipeline pipeline = 0;
  VkDescriptorPool descPool = 0;
  VkDescriptorSet descSets[2] = {0, 0};
  VkCommandPool cmdPool = 0;
  VkCommandBuffer cmdBuf = nullptr;

  MappedBuffer srcBuf{};
  MappedBuffer histBuf[2]{};
  uint32_t allocRenderW = 0;
  uint32_t allocRenderH = 0;
  uint32_t allocDisplayW = 0;
  uint32_t allocDisplayH = 0;
  uint32_t pingPong = 0;
  bool hasHistory = false;

  PFN_vkDestroyInstance destroyInstance = nullptr;
  PFN_vkDestroyDevice destroyDevice = nullptr;
  PFN_vkDeviceWaitIdle deviceWaitIdle = nullptr;
  PFN_vkCreateBuffer createBuffer = nullptr;
  PFN_vkDestroyBuffer destroyBuffer = nullptr;
  PFN_vkGetBufferMemoryRequirements getBufferMemReqs = nullptr;
  PFN_vkAllocateMemory allocateMemory = nullptr;
  PFN_vkFreeMemory freeMemory = nullptr;
  PFN_vkBindBufferMemory bindBufferMemory = nullptr;
  PFN_vkMapMemory mapMemory = nullptr;
  PFN_vkUnmapMemory unmapMemory = nullptr;
  PFN_vkCreateShaderModule createShaderModule = nullptr;
  PFN_vkDestroyShaderModule destroyShaderModule = nullptr;
  PFN_vkCreateDescriptorSetLayout createDescSetLayout = nullptr;
  PFN_vkDestroyDescriptorSetLayout destroyDescSetLayout = nullptr;
  PFN_vkCreatePipelineLayout createPipelineLayout = nullptr;
  PFN_vkDestroyPipelineLayout destroyPipelineLayout = nullptr;
  PFN_vkCreateComputePipelines createComputePipelines = nullptr;
  PFN_vkDestroyPipeline destroyPipeline = nullptr;
  PFN_vkCreateDescriptorPool createDescPool = nullptr;
  PFN_vkDestroyDescriptorPool destroyDescPool = nullptr;
  PFN_vkAllocateDescriptorSets allocateDescSets = nullptr;
  PFN_vkUpdateDescriptorSets updateDescSets = nullptr;
  PFN_vkCreateCommandPool createCmdPool = nullptr;
  PFN_vkDestroyCommandPool destroyCmdPool = nullptr;
  PFN_vkAllocateCommandBuffers allocateCmdBufs = nullptr;
  PFN_vkBeginCommandBuffer beginCmdBuf = nullptr;
  PFN_vkEndCommandBuffer endCmdBuf = nullptr;
  PFN_vkCmdBindPipeline cmdBindPipeline = nullptr;
  PFN_vkCmdBindDescriptorSets cmdBindDescSets = nullptr;
  PFN_vkCmdPushConstants cmdPushConstants = nullptr;
  PFN_vkCmdDispatch cmdDispatch = nullptr;
  PFN_vkQueueSubmit queueSubmit = nullptr;
  PFN_vkQueueWaitIdle queueWaitIdle = nullptr;

  void destroyMappedBuffer(MappedBuffer& b) {
    if (!device) return;
    if (b.mapped && b.memory && unmapMemory) {
      unmapMemory(device, b.memory);
      b.mapped = nullptr;
    }
    if (b.buffer && destroyBuffer) {
      destroyBuffer(device, b.buffer, nullptr);
      b.buffer = 0;
    }
    if (b.memory && freeMemory) {
      freeMemory(device, b.memory, nullptr);
      b.memory = 0;
    }
    b.size = 0;
  }

  bool findMemoryType(uint32_t typeBits, VkFlags requiredFlags, uint32_t& indexOut) const {
    for (uint32_t i = 0; i < memProps.memoryTypeCount; ++i) {
      if ((typeBits & (1u << i)) != 0 &&
          (memProps.memoryTypes[i].propertyFlags & requiredFlags) == requiredFlags) {
        indexOut = i;
        return true;
      }
    }
    return false;
  }

  bool createMappedBuffer(VkDeviceSize byteSize, MappedBuffer& out, std::string& errOut) {
    VkBufferCreateInfo bci{};
    bci.sType = ICICLE_VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO;
    bci.size = byteSize;
    bci.usage = ICICLE_VK_BUFFER_USAGE_STORAGE_BUFFER_BIT;
    bci.sharingMode = ICICLE_VK_SHARING_MODE_EXCLUSIVE;

    VkResult r = createBuffer(device, &bci, nullptr, &out.buffer);
    if (r != ICICLE_VK_SUCCESS || out.buffer == 0) {
      errOut = "vkCreateBuffer failed (" + std::to_string(r) + ")";
      return false;
    }

    VkMemoryRequirements req{};
    getBufferMemReqs(device, out.buffer, &req);

    uint32_t memTypeIndex = 0;
    const VkFlags flags =
        ICICLE_VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | ICICLE_VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    if (!findMemoryType(req.memoryTypeBits, flags, memTypeIndex)) {
      errOut = "No host-visible coherent Vulkan memory type available";
      destroyMappedBuffer(out);
      return false;
    }

    VkMemoryAllocateInfo mai{};
    mai.sType = ICICLE_VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
    mai.allocationSize = req.size;
    mai.memoryTypeIndex = memTypeIndex;
    r = allocateMemory(device, &mai, nullptr, &out.memory);
    if (r != ICICLE_VK_SUCCESS || out.memory == 0) {
      errOut = "vkAllocateMemory failed (" + std::to_string(r) + ")";
      destroyMappedBuffer(out);
      return false;
    }

    r = bindBufferMemory(device, out.buffer, out.memory, 0);
    if (r != ICICLE_VK_SUCCESS) {
      errOut = "vkBindBufferMemory failed (" + std::to_string(r) + ")";
      destroyMappedBuffer(out);
      return false;
    }

    r = mapMemory(device, out.memory, 0, byteSize, 0, &out.mapped);
    if (r != ICICLE_VK_SUCCESS || !out.mapped) {
      errOut = "vkMapMemory failed (" + std::to_string(r) + ")";
      destroyMappedBuffer(out);
      return false;
    }

    out.size = byteSize;
    std::memset(out.mapped, 0, static_cast<size_t>(byteSize));
    return true;
  }

  void updateDescriptors() {
    for (uint32_t setIdx = 0; setIdx < 2; ++setIdx) {
      VkDescriptorBufferInfo srcInfo{srcBuf.buffer, 0, ICICLE_VK_WHOLE_SIZE};
      VkDescriptorBufferInfo prevInfo{histBuf[setIdx].buffer, 0, ICICLE_VK_WHOLE_SIZE};
      VkDescriptorBufferInfo dstInfo{histBuf[1 - setIdx].buffer, 0, ICICLE_VK_WHOLE_SIZE};

      VkWriteDescriptorSet writes[3]{};
      for (uint32_t b = 0; b < 3; ++b) {
        writes[b].sType = ICICLE_VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
        writes[b].dstSet = descSets[setIdx];
        writes[b].dstBinding = b;
        writes[b].descriptorCount = 1;
        writes[b].descriptorType = ICICLE_VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
      }
      writes[0].pBufferInfo = &srcInfo;
      writes[1].pBufferInfo = &prevInfo;
      writes[2].pBufferInfo = &dstInfo;
      updateDescSets(device, 3, writes, 0, nullptr);
    }
  }

  bool ensureBuffers(uint32_t rw, uint32_t rh, uint32_t dw, uint32_t dh, std::string& errOut) {
    constexpr uint32_t kMaxDim = 16384u;
    if (rw == 0 || rh == 0 || dw == 0 || dh == 0 || rw > kMaxDim || rh > kMaxDim ||
        dw > kMaxDim || dh > kMaxDim) {
      errOut = "Upscaler dimensions must be in range 1..16384";
      return false;
    }
    const VkDeviceSize srcBytes = static_cast<VkDeviceSize>(rw) * rh * 4u * sizeof(float);
    const VkDeviceSize dstBytes = static_cast<VkDeviceSize>(dw) * dh * 4u * sizeof(float);

    const bool needSrc = srcBuf.buffer == 0 || srcBuf.size < srcBytes;
    const bool needDst =
        histBuf[0].buffer == 0 || histBuf[0].size < dstBytes || dw != allocDisplayW || dh != allocDisplayH;
    if (!needSrc && !needDst) {
      allocRenderW = rw;
      allocRenderH = rh;
      return true;
    }

    if (deviceWaitIdle) deviceWaitIdle(device);

    if (needSrc) {
      destroyMappedBuffer(srcBuf);
      if (!createMappedBuffer(srcBytes, srcBuf, errOut)) return false;
    }
    if (needDst) {
      destroyMappedBuffer(histBuf[0]);
      destroyMappedBuffer(histBuf[1]);
      if (!createMappedBuffer(dstBytes, histBuf[0], errOut)) {
        if (needSrc) destroyMappedBuffer(srcBuf);
        return false;
      }
      if (!createMappedBuffer(dstBytes, histBuf[1], errOut)) {
        destroyMappedBuffer(histBuf[0]);
        if (needSrc) destroyMappedBuffer(srcBuf);
        return false;
      }
      hasHistory = false;
      pingPong = 0;
    }

    allocRenderW = rw;
    allocRenderH = rh;
    allocDisplayW = dw;
    allocDisplayH = dh;
    updateDescriptors();
    return true;
  }

  ~Impl() {
    if (device && deviceWaitIdle) deviceWaitIdle(device);
    destroyMappedBuffer(srcBuf);
    destroyMappedBuffer(histBuf[0]);
    destroyMappedBuffer(histBuf[1]);
    if (device) {
      if (cmdPool && destroyCmdPool) destroyCmdPool(device, cmdPool, nullptr);
      if (descPool && destroyDescPool) destroyDescPool(device, descPool, nullptr);
      if (pipeline && destroyPipeline) destroyPipeline(device, pipeline, nullptr);
      if (pipelineLayout && destroyPipelineLayout) destroyPipelineLayout(device, pipelineLayout, nullptr);
      if (descSetLayout && destroyDescSetLayout) destroyDescSetLayout(device, descSetLayout, nullptr);
      if (shaderModule && destroyShaderModule) destroyShaderModule(device, shaderModule, nullptr);
      if (destroyDevice) destroyDevice(device, nullptr);
    }
    if (instance && destroyInstance) destroyInstance(instance, nullptr);
    if (lib) closeDynLib(lib);
  }
};

VulkanComputeUpscaler::VulkanComputeUpscaler() : impl_(std::make_unique<Impl>()) {}
VulkanComputeUpscaler::~VulkanComputeUpscaler() = default;

std::unique_ptr<VulkanComputeUpscaler> VulkanComputeUpscaler::create(
    uint32_t renderWidth, uint32_t renderHeight, uint32_t displayWidth, uint32_t displayHeight,
    std::string& errorOut) {
  auto up = std::unique_ptr<VulkanComputeUpscaler>(new VulkanComputeUpscaler());
  auto& d = *up->impl_;

#if defined(_WIN32)
  const char* candidates[] = {"vulkan-1.dll"};
#elif defined(__APPLE__)
  const char* candidates[] = {
      "libvulkan.1.dylib", "libMoltenVK.dylib", "/usr/local/lib/libvulkan.1.dylib"};
#else
  const char* candidates[] = {"libvulkan.so.1", "libvulkan.so"};
#endif

  for (const char* path : candidates) {
    d.lib = openDynLib(path);
    if (d.lib) break;
  }
  if (!d.lib) {
    errorOut = "Vulkan loader not found: " + lastDynLibError();
    return nullptr;
  }

  auto getInstProc = loadDynSym<PFN_vkGetInstanceProcAddr>(d.lib, "vkGetInstanceProcAddr");
  if (!getInstProc) {
    errorOut = "vkGetInstanceProcAddr missing from Vulkan loader";
    return nullptr;
  }

  auto createInstance =
      reinterpret_cast<PFN_vkCreateInstance>(getInstProc(nullptr, "vkCreateInstance"));
  if (!createInstance) {
    errorOut = "vkCreateInstance unavailable";
    return nullptr;
  }

  const uint32_t apiVersions[] = {
      icicleVkMakeApiVersion(0, 1, 4, 0),
      icicleVkMakeApiVersion(0, 1, 3, 0),
      icicleVkMakeApiVersion(0, 1, 2, 0),
      icicleVkMakeApiVersion(0, 1, 1, 0),
  };
  VkResult res = -1;
  for (uint32_t apiVer : apiVersions) {
    VkApplicationInfo appInfo{};
    appInfo.sType = ICICLE_VK_STRUCTURE_TYPE_APPLICATION_INFO;
    appInfo.pApplicationName = "icicle-upscaler-vk";
    appInfo.applicationVersion = 1;
    appInfo.pEngineName = "icicle-engine";
    appInfo.engineVersion = 1;
    appInfo.apiVersion = apiVer;

    VkInstanceCreateInfo ici{};
    ici.sType = ICICLE_VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
    ici.pApplicationInfo = &appInfo;
    res = createInstance(&ici, nullptr, &d.instance);
    if (res == ICICLE_VK_SUCCESS && d.instance) break;
  }
  if (res != ICICLE_VK_SUCCESS || !d.instance) {
    errorOut = "vkCreateInstance failed (" + std::to_string(res) + ")";
    return nullptr;
  }

  d.destroyInstance =
      reinterpret_cast<PFN_vkDestroyInstance>(getInstProc(d.instance, "vkDestroyInstance"));
  auto enumDevs = reinterpret_cast<PFN_vkEnumeratePhysicalDevices>(
      getInstProc(d.instance, "vkEnumeratePhysicalDevices"));
  auto getProps = reinterpret_cast<PFN_vkGetPhysicalDeviceProperties>(
      getInstProc(d.instance, "vkGetPhysicalDeviceProperties"));
  auto getQueueProps = reinterpret_cast<PFN_vkGetPhysicalDeviceQueueFamilyProperties>(
      getInstProc(d.instance, "vkGetPhysicalDeviceQueueFamilyProperties"));
  auto getMemProps = reinterpret_cast<PFN_vkGetPhysicalDeviceMemoryProperties>(
      getInstProc(d.instance, "vkGetPhysicalDeviceMemoryProperties"));
  auto createDevice =
      reinterpret_cast<PFN_vkCreateDevice>(getInstProc(d.instance, "vkCreateDevice"));
  auto getDevProc =
      reinterpret_cast<PFN_vkGetDeviceProcAddr>(getInstProc(d.instance, "vkGetDeviceProcAddr"));

  if (!enumDevs || !getProps || !getQueueProps || !getMemProps || !createDevice || !getDevProc) {
    errorOut = "Required Vulkan instance entry points missing";
    return nullptr;
  }

  uint32_t devCount = 0;
  if (enumDevs(d.instance, &devCount, nullptr) != ICICLE_VK_SUCCESS || devCount == 0) {
    errorOut = "No Vulkan physical devices available";
    return nullptr;
  }
  std::vector<VkPhysicalDevice> physDevs(devCount);
  enumDevs(d.instance, &devCount, physDevs.data());

  int bestRank = -1;
  for (VkPhysicalDevice pd : physDevs) {
    if (!pd) continue;
    VkPhysicalDevicePropertiesHeader hdr{};
    getProps(pd, &hdr);
    // Reject CPU/software Vulkan devices (deviceType == 4) and pre-1.1 API versions.
    if (hdr.deviceType == 4u) continue;
    if (icicleVkApiVersionMajor(hdr.apiVersion) == 1u &&
        icicleVkApiVersionMinor(hdr.apiVersion) < 1u) {
      continue;
    }

    uint32_t qCount = 0;
    getQueueProps(pd, &qCount, nullptr);
    if (qCount == 0) continue;
    std::vector<VkQueueFamilyProperties> qProps(qCount);
    getQueueProps(pd, &qCount, qProps.data());

    uint32_t computeFamily = UINT32_MAX;
    for (uint32_t q = 0; q < qCount; ++q) {
      if ((qProps[q].queueFlags & ICICLE_VK_QUEUE_COMPUTE_BIT) != 0 && qProps[q].queueCount > 0) {
        computeFamily = q;
        break;
      }
    }
    if (computeFamily == UINT32_MAX) continue;

    int rank = (hdr.deviceType == 2u) ? 3 : (hdr.deviceType == 1u ? 2 : 1);
    if (rank > bestRank) {
      bestRank = rank;
      d.physicalDevice = pd;
      d.queueFamilyIndex = computeFamily;
      up->deviceName_ = hdr.deviceName;
    }
  }

  if (!d.physicalDevice) {
    errorOut = "No hardware Vulkan 1.1+ compute GPU available";
    return nullptr;
  }

  getMemProps(d.physicalDevice, &d.memProps);

  float priority = 1.0f;
  VkDeviceQueueCreateInfo qci{};
  qci.sType = ICICLE_VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO;
  qci.queueFamilyIndex = d.queueFamilyIndex;
  qci.queueCount = 1;
  qci.pQueuePriorities = &priority;

  VkDeviceCreateInfo dci{};
  dci.sType = ICICLE_VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO;
  dci.queueCreateInfoCount = 1;
  dci.pQueueCreateInfos = &qci;
  res = createDevice(d.physicalDevice, &dci, nullptr, &d.device);
  if (res != ICICLE_VK_SUCCESS || !d.device) {
    errorOut = "vkCreateDevice failed (" + std::to_string(res) + ")";
    return nullptr;
  }

  auto loadDev = [&](const char* name) { return getDevProc(d.device, name); };
  d.destroyDevice = reinterpret_cast<PFN_vkDestroyDevice>(loadDev("vkDestroyDevice"));
  auto getDeviceQueue = reinterpret_cast<PFN_vkGetDeviceQueue>(loadDev("vkGetDeviceQueue"));
  d.deviceWaitIdle = reinterpret_cast<PFN_vkDeviceWaitIdle>(loadDev("vkDeviceWaitIdle"));
  d.createBuffer = reinterpret_cast<PFN_vkCreateBuffer>(loadDev("vkCreateBuffer"));
  d.destroyBuffer = reinterpret_cast<PFN_vkDestroyBuffer>(loadDev("vkDestroyBuffer"));
  d.getBufferMemReqs =
      reinterpret_cast<PFN_vkGetBufferMemoryRequirements>(loadDev("vkGetBufferMemoryRequirements"));
  d.allocateMemory = reinterpret_cast<PFN_vkAllocateMemory>(loadDev("vkAllocateMemory"));
  d.freeMemory = reinterpret_cast<PFN_vkFreeMemory>(loadDev("vkFreeMemory"));
  d.bindBufferMemory = reinterpret_cast<PFN_vkBindBufferMemory>(loadDev("vkBindBufferMemory"));
  d.mapMemory = reinterpret_cast<PFN_vkMapMemory>(loadDev("vkMapMemory"));
  d.unmapMemory = reinterpret_cast<PFN_vkUnmapMemory>(loadDev("vkUnmapMemory"));
  d.createShaderModule = reinterpret_cast<PFN_vkCreateShaderModule>(loadDev("vkCreateShaderModule"));
  d.destroyShaderModule =
      reinterpret_cast<PFN_vkDestroyShaderModule>(loadDev("vkDestroyShaderModule"));
  d.createDescSetLayout =
      reinterpret_cast<PFN_vkCreateDescriptorSetLayout>(loadDev("vkCreateDescriptorSetLayout"));
  d.destroyDescSetLayout =
      reinterpret_cast<PFN_vkDestroyDescriptorSetLayout>(loadDev("vkDestroyDescriptorSetLayout"));
  d.createPipelineLayout =
      reinterpret_cast<PFN_vkCreatePipelineLayout>(loadDev("vkCreatePipelineLayout"));
  d.destroyPipelineLayout =
      reinterpret_cast<PFN_vkDestroyPipelineLayout>(loadDev("vkDestroyPipelineLayout"));
  d.createComputePipelines =
      reinterpret_cast<PFN_vkCreateComputePipelines>(loadDev("vkCreateComputePipelines"));
  d.destroyPipeline = reinterpret_cast<PFN_vkDestroyPipeline>(loadDev("vkDestroyPipeline"));
  d.createDescPool = reinterpret_cast<PFN_vkCreateDescriptorPool>(loadDev("vkCreateDescriptorPool"));
  d.destroyDescPool =
      reinterpret_cast<PFN_vkDestroyDescriptorPool>(loadDev("vkDestroyDescriptorPool"));
  d.allocateDescSets =
      reinterpret_cast<PFN_vkAllocateDescriptorSets>(loadDev("vkAllocateDescriptorSets"));
  d.updateDescSets =
      reinterpret_cast<PFN_vkUpdateDescriptorSets>(loadDev("vkUpdateDescriptorSets"));
  d.createCmdPool = reinterpret_cast<PFN_vkCreateCommandPool>(loadDev("vkCreateCommandPool"));
  d.destroyCmdPool = reinterpret_cast<PFN_vkDestroyCommandPool>(loadDev("vkDestroyCommandPool"));
  d.allocateCmdBufs =
      reinterpret_cast<PFN_vkAllocateCommandBuffers>(loadDev("vkAllocateCommandBuffers"));
  d.beginCmdBuf = reinterpret_cast<PFN_vkBeginCommandBuffer>(loadDev("vkBeginCommandBuffer"));
  d.endCmdBuf = reinterpret_cast<PFN_vkEndCommandBuffer>(loadDev("vkEndCommandBuffer"));
  d.cmdBindPipeline = reinterpret_cast<PFN_vkCmdBindPipeline>(loadDev("vkCmdBindPipeline"));
  d.cmdBindDescSets =
      reinterpret_cast<PFN_vkCmdBindDescriptorSets>(loadDev("vkCmdBindDescriptorSets"));
  d.cmdPushConstants = reinterpret_cast<PFN_vkCmdPushConstants>(loadDev("vkCmdPushConstants"));
  d.cmdDispatch = reinterpret_cast<PFN_vkCmdDispatch>(loadDev("vkCmdDispatch"));
  d.queueSubmit = reinterpret_cast<PFN_vkQueueSubmit>(loadDev("vkQueueSubmit"));
  d.queueWaitIdle = reinterpret_cast<PFN_vkQueueWaitIdle>(loadDev("vkQueueWaitIdle"));

  if (!getDeviceQueue || !d.createBuffer || !d.getBufferMemReqs || !d.allocateMemory ||
      !d.bindBufferMemory || !d.mapMemory || !d.createShaderModule || !d.createDescSetLayout ||
      !d.createPipelineLayout || !d.createComputePipelines || !d.createDescPool ||
      !d.allocateDescSets || !d.updateDescSets || !d.createCmdPool || !d.allocateCmdBufs ||
      !d.beginCmdBuf || !d.endCmdBuf || !d.cmdBindPipeline || !d.cmdBindDescSets ||
      !d.cmdPushConstants || !d.cmdDispatch || !d.queueSubmit || !d.queueWaitIdle) {
    errorOut = "Required Vulkan device compute entry points missing";
    return nullptr;
  }

  getDeviceQueue(d.device, d.queueFamilyIndex, 0, &d.queue);

  VkShaderModuleCreateInfo smci{};
  smci.sType = ICICLE_VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
  smci.codeSize = sizeof(kUpscaleComputeSpirv);
  smci.pCode = kUpscaleComputeSpirv;
  res = d.createShaderModule(d.device, &smci, nullptr, &d.shaderModule);
  if (res != ICICLE_VK_SUCCESS || !d.shaderModule) {
    errorOut = "vkCreateShaderModule failed (" + std::to_string(res) + ")";
    return nullptr;
  }

  VkDescriptorSetLayoutBinding bindings[3]{};
  for (uint32_t i = 0; i < 3; ++i) {
    bindings[i].binding = i;
    bindings[i].descriptorType = ICICLE_VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
    bindings[i].descriptorCount = 1;
    bindings[i].stageFlags = ICICLE_VK_SHADER_STAGE_COMPUTE_BIT;
  }
  VkDescriptorSetLayoutCreateInfo dslci{};
  dslci.sType = ICICLE_VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO;
  dslci.bindingCount = 3;
  dslci.pBindings = bindings;
  res = d.createDescSetLayout(d.device, &dslci, nullptr, &d.descSetLayout);
  if (res != ICICLE_VK_SUCCESS || !d.descSetLayout) {
    errorOut = "vkCreateDescriptorSetLayout failed (" + std::to_string(res) + ")";
    return nullptr;
  }

  VkPushConstantRange pcRange{};
  pcRange.stageFlags = ICICLE_VK_SHADER_STAGE_COMPUTE_BIT;
  pcRange.offset = 0;
  pcRange.size = sizeof(UpscalePushConstants);

  VkPipelineLayoutCreateInfo plci{};
  plci.sType = ICICLE_VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO;
  plci.setLayoutCount = 1;
  plci.pSetLayouts = &d.descSetLayout;
  plci.pushConstantRangeCount = 1;
  plci.pPushConstantRanges = &pcRange;
  res = d.createPipelineLayout(d.device, &plci, nullptr, &d.pipelineLayout);
  if (res != ICICLE_VK_SUCCESS || !d.pipelineLayout) {
    errorOut = "vkCreatePipelineLayout failed (" + std::to_string(res) + ")";
    return nullptr;
  }

  VkComputePipelineCreateInfo cpci{};
  cpci.sType = ICICLE_VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO;
  cpci.stage.sType = ICICLE_VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
  cpci.stage.stage = ICICLE_VK_SHADER_STAGE_COMPUTE_BIT;
  cpci.stage.module = d.shaderModule;
  cpci.stage.pName = "main";
  cpci.layout = d.pipelineLayout;
  cpci.basePipelineIndex = -1;
  res = d.createComputePipelines(d.device, 0, 1, &cpci, nullptr, &d.pipeline);
  if (res != ICICLE_VK_SUCCESS || !d.pipeline) {
    errorOut = "vkCreateComputePipelines failed (" + std::to_string(res) + ")";
    return nullptr;
  }

  VkDescriptorPoolSize poolSize{};
  poolSize.type = ICICLE_VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
  poolSize.descriptorCount = 6;
  VkDescriptorPoolCreateInfo dpci{};
  dpci.sType = ICICLE_VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO;
  dpci.maxSets = 2;
  dpci.poolSizeCount = 1;
  dpci.pPoolSizes = &poolSize;
  res = d.createDescPool(d.device, &dpci, nullptr, &d.descPool);
  if (res != ICICLE_VK_SUCCESS || !d.descPool) {
    errorOut = "vkCreateDescriptorPool failed (" + std::to_string(res) + ")";
    return nullptr;
  }

  VkDescriptorSetLayout setLayouts[2] = {d.descSetLayout, d.descSetLayout};
  VkDescriptorSetAllocateInfo dsai{};
  dsai.sType = ICICLE_VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO;
  dsai.descriptorPool = d.descPool;
  dsai.descriptorSetCount = 2;
  dsai.pSetLayouts = setLayouts;
  res = d.allocateDescSets(d.device, &dsai, d.descSets);
  if (res != ICICLE_VK_SUCCESS) {
    errorOut = "vkAllocateDescriptorSets failed (" + std::to_string(res) + ")";
    return nullptr;
  }

  VkCommandPoolCreateInfo cmdPci{};
  cmdPci.sType = ICICLE_VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO;
  cmdPci.flags = ICICLE_VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
  cmdPci.queueFamilyIndex = d.queueFamilyIndex;
  res = d.createCmdPool(d.device, &cmdPci, nullptr, &d.cmdPool);
  if (res != ICICLE_VK_SUCCESS || !d.cmdPool) {
    errorOut = "vkCreateCommandPool failed (" + std::to_string(res) + ")";
    return nullptr;
  }

  VkCommandBufferAllocateInfo cbai{};
  cbai.sType = ICICLE_VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO;
  cbai.commandPool = d.cmdPool;
  cbai.level = ICICLE_VK_COMMAND_BUFFER_LEVEL_PRIMARY;
  cbai.commandBufferCount = 1;
  res = d.allocateCmdBufs(d.device, &cbai, &d.cmdBuf);
  if (res != ICICLE_VK_SUCCESS || !d.cmdBuf) {
    errorOut = "vkAllocateCommandBuffers failed (" + std::to_string(res) + ")";
    return nullptr;
  }

  if (!d.ensureBuffers(renderWidth, renderHeight, displayWidth, displayHeight, errorOut)) {
    return nullptr;
  }

  return up;
}

bool VulkanComputeUpscaler::evaluate(const UpscalerEvaluateParams& params, std::string& errorOut) {
  auto& d = *impl_;
  const uint32_t rw = params.renderWidth;
  const uint32_t rh = params.renderHeight;
  const uint32_t dw = params.displayWidth;
  const uint32_t dh = params.displayHeight;
  if (rw == 0 || rh == 0 || dw == 0 || dh == 0) {
    errorOut = "Upscaler dimensions must be non-zero";
    return false;
  }

  const size_t requiredSrcFloats = static_cast<size_t>(rw) * rh * 4u;
  const size_t requiredDstFloats = static_cast<size_t>(dw) * dh * 4u;
  if (!params.colorData || params.colorFloatCount < requiredSrcFloats || !params.outputData ||
      params.outputFloatCount < requiredDstFloats) {
    errorOut = "colorData/outputData buffers smaller than required RGBA32F pixel dimensions";
    return false;
  }

  if (!d.ensureBuffers(rw, rh, dw, dh, errorOut)) {
    return false;
  }

  std::memcpy(d.srcBuf.mapped, params.colorData, requiredSrcFloats * sizeof(float));

  UpscalePushConstants pc{};
  pc.renderW = rw;
  pc.renderH = rh;
  pc.displayW = dw;
  pc.displayH = dh;
  pc.jitterX = params.jitterX;
  pc.jitterY = params.jitterY;
  pc.blendAlpha = (params.resetHistory || !d.hasHistory) ? 1.0f : 0.14f;
  pc.sharpness = params.sharpness;

  VkCommandBufferBeginInfo bi{};
  bi.sType = ICICLE_VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO;
  bi.flags = ICICLE_VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
  VkResult res = d.beginCmdBuf(d.cmdBuf, &bi);
  if (res != ICICLE_VK_SUCCESS) {
    errorOut = "vkBeginCommandBuffer failed (" + std::to_string(res) + ")";
    return false;
  }

  const uint32_t setIdx = d.pingPong;
  d.cmdBindPipeline(d.cmdBuf, ICICLE_VK_PIPELINE_BIND_POINT_COMPUTE, d.pipeline);
  d.cmdBindDescSets(
      d.cmdBuf, ICICLE_VK_PIPELINE_BIND_POINT_COMPUTE, d.pipelineLayout, 0, 1,
      &d.descSets[setIdx], 0, nullptr);
  d.cmdPushConstants(
      d.cmdBuf, d.pipelineLayout, ICICLE_VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(pc), &pc);
  d.cmdDispatch(d.cmdBuf, (dw + 7u) / 8u, (dh + 7u) / 8u, 1u);

  res = d.endCmdBuf(d.cmdBuf);
  if (res != ICICLE_VK_SUCCESS) {
    errorOut = "vkEndCommandBuffer failed (" + std::to_string(res) + ")";
    return false;
  }

  VkSubmitInfo si{};
  si.sType = ICICLE_VK_STRUCTURE_TYPE_SUBMIT_INFO;
  si.commandBufferCount = 1;
  si.pCommandBuffers = &d.cmdBuf;
  res = d.queueSubmit(d.queue, 1, &si, 0);
  if (res != ICICLE_VK_SUCCESS) {
    errorOut = "vkQueueSubmit failed (" + std::to_string(res) + ")";
    return false;
  }

  res = d.queueWaitIdle(d.queue);
  if (res != ICICLE_VK_SUCCESS) {
    errorOut = "vkQueueWaitIdle failed (" + std::to_string(res) + ")";
    return false;
  }

  const uint32_t dstHistIdx = 1u - setIdx;
  std::memcpy(params.outputData, d.histBuf[dstHistIdx].mapped, requiredDstFloats * sizeof(float));
  d.pingPong = dstHistIdx;
  d.hasHistory = true;
  ++dispatchCount_;
  return true;
}

}  // namespace icicle::desktop
