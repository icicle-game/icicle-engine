// Presents to a native window (X11 or Win32) through a wgpu Surface.

#ifndef SRC_DAWN_NODE_BINDING_GPUCANVASCONTEXT_H_
#define SRC_DAWN_NODE_BINDING_GPUCANVASCONTEXT_H_

#include <webgpu/webgpu_cpp.h>

#include <memory>
#include <optional>
#include <variant>
#include <vector>

#include "src/dawn/node/interop/NodeAPI.h"
#include "src/dawn/node/interop/WebGPU.h"

namespace wgpu::binding {

class GPUCanvasContext final : public interop::GPUCanvasContext {
  public:
    static interop::Interface<interop::GPUCanvasContext> FromNativeWindow(
        Napi::Env env,
        const wgpu::Instance& instance,
        const interop::GPUNativeWindow& window);

    explicit GPUCanvasContext(wgpu::Surface surface);
    ~GPUCanvasContext() override;

    void configure(Napi::Env, interop::GPUCanvasConfiguration configuration) override;
    void unconfigure(Napi::Env) override;
    std::optional<interop::GPUCanvasConfiguration> getConfiguration(Napi::Env) override;
    interop::Interface<interop::GPUTexture> getCurrentTexture(Napi::Env) override;
    std::variant<interop::Interface<interop::HTMLCanvasElement>,
                 interop::Interface<interop::OffscreenCanvas>>
        getCanvas(Napi::Env) override;
    void present(Napi::Env) override;
    void destroy(Napi::Env) override;

  private:
    void ReleaseCurrent();

    wgpu::Surface surface_;
    wgpu::Device device_;
    wgpu::SurfaceConfiguration config_;
    std::vector<wgpu::TextureFormat> view_formats_;
    bool needs_reconfigure_ = false;
    std::shared_ptr<wgpu::Texture> current_handle_;
    Napi::ObjectReference current_;  // the texture handed out this frame, until present()
};

}  // namespace wgpu::binding

#endif  // SRC_DAWN_NODE_BINDING_GPUCANVASCONTEXT_H_
