#ifndef SRC_DAWN_NODE_BINDING_NATIVEVULKANINTEROP_H_
#define SRC_DAWN_NODE_BINDING_NATIVEVULKANINTEROP_H_

#include <webgpu/webgpu.h>

#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <string>

extern "C" {

struct WGPUNativeVulkanHandles {
    uint64_t instance;
    uint64_t physical_device;
    uint64_t device;
    uint64_t queue;
    uint32_t queue_family_index;
    uint32_t _pad;
    uint64_t get_instance_proc_addr;
    uint64_t get_device_proc_addr;
};

uint32_t wgpuDeviceGetNativeVulkanHandles(WGPUDevice device, WGPUNativeVulkanHandles* out);
uint64_t wgpuTextureGetNativeVulkanImage(WGPUTexture texture);
uint64_t wgpuTextureViewGetNativeVulkanImageView(WGPUTextureView view);
void wgpuCommandEncoderTransitionTextures(WGPUCommandEncoder encoder,
                                          size_t read_count,
                                          const WGPUTexture* read_textures,
                                          size_t write_count,
                                          const WGPUTexture* write_textures);

}  // extern "C"

namespace wgpu::binding {

inline std::string FormatHexHandle(uint64_t value) {
    if (value == 0) {
        return "";
    }
    char buf[32];
    std::snprintf(buf, sizeof(buf), "0x%llx", static_cast<unsigned long long>(value));
    return std::string(buf);
}

}  // namespace wgpu::binding

#endif  // SRC_DAWN_NODE_BINDING_NATIVEVULKANINTEROP_H_
