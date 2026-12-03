// Presents to a native window (X11 or Win32) through a wgpu Surface.

#include "src/dawn/node/binding/GPUCanvasContext.h"

#include <algorithm>
#include <string>
#include <utility>

#include "src/dawn/node/binding/Converter.h"
#include "src/dawn/node/binding/Errors.h"
#include "src/dawn/node/binding/GPUDevice.h"
#include "src/dawn/node/binding/GPUTexture.h"

#if defined(_WIN32)
#include <windows.h>
#endif

namespace wgpu::binding {

namespace {

uint64_t ParseHandle(const std::string& hex) {
    return hex.empty() ? 0 : std::stoull(hex, nullptr, 16);
}

wgpu::PresentMode ToPresentMode(interop::GPUPresentMode mode) {
    switch (mode) {
        case interop::GPUPresentMode::kFifoRelaxed:
            return wgpu::PresentMode::FifoRelaxed;
        case interop::GPUPresentMode::kImmediate:
            return wgpu::PresentMode::Immediate;
        case interop::GPUPresentMode::kMailbox:
            return wgpu::PresentMode::Mailbox;
        default:
            return wgpu::PresentMode::Fifo;
    }
}

template <typename T>
bool Contains(const T* items, size_t count, T value) {
    return items != nullptr && std::find(items, items + count, value) != items + count;
}

}  // namespace

interop::Interface<interop::GPUCanvasContext> GPUCanvasContext::FromNativeWindow(
    Napi::Env env,
    const wgpu::Instance& instance,
    const interop::GPUNativeWindow& window) {
    wgpu::SurfaceDescriptor desc;
#if defined(_WIN32)
    wgpu::SurfaceSourceWindowsHWND source;
    source.hinstance = GetModuleHandleW(nullptr);
    source.hwnd = reinterpret_cast<void*>(ParseHandle(window.windowHandle));
    if (window.kind != "win32") {
        Napi::Error::New(env, "createCanvasContext: expected a win32 window").ThrowAsJavaScriptException();
        return {};
    }
#else
    wgpu::SurfaceSourceXlibWindow source;
    source.display = reinterpret_cast<void*>(ParseHandle(window.displayHandle));
    source.window = ParseHandle(window.windowHandle);
    if (window.kind != "x11" || !source.display) {
        Napi::Error::New(env, "createCanvasContext: expected an x11 window").ThrowAsJavaScriptException();
        return {};
    }
#endif
    desc.nextInChain = &source;
    wgpu::Surface surface = instance.CreateSurface(&desc);
    return interop::GPUCanvasContext::Create<GPUCanvasContext>(env, std::move(surface));
}

GPUCanvasContext::GPUCanvasContext(wgpu::Surface surface) : surface_(std::move(surface)) {}

void GPUCanvasContext::configure(Napi::Env env, interop::GPUCanvasConfiguration configuration) {
    Converter conv(env);
    auto* device = configuration.device.As<GPUDevice>();
    wgpu::TextureFormat format;
    wgpu::TextureUsage usage;
    if (!device || !conv(format, configuration.format) || !conv(usage, configuration.usage)) {
        return;
    }
    if (configuration.width == 0 || configuration.height == 0) {
        Napi::Error::New(env, "configure: width and height must be non-zero").ThrowAsJavaScriptException();
        return;
    }

    std::vector<wgpu::TextureFormat> viewFormats;
    for (auto f : configuration.viewFormats) {
        wgpu::TextureFormat vf;
        if (!conv(vf, f)) {
            return;
        }
        viewFormats.push_back(vf);
    }

    wgpu::SurfaceCapabilities caps{};
    surface_.GetCapabilities(device->Adapter(), &caps);

    wgpu::PresentMode requestedMode = ToPresentMode(configuration.presentMode);
    wgpu::PresentMode presentMode = wgpu::PresentMode::Fifo;
    if (Contains(caps.presentModes, caps.presentModeCount, requestedMode)) {
        presentMode = requestedMode;
    } else if (Contains(caps.presentModes, caps.presentModeCount, wgpu::PresentMode::Fifo)) {
        presentMode = wgpu::PresentMode::Fifo;
    } else if (caps.presentModeCount > 0) {
        presentMode = caps.presentModes[0];
    }

    wgpu::CompositeAlphaMode alphaMode = wgpu::CompositeAlphaMode::Auto;
    if (Contains(caps.alphaModes, caps.alphaModeCount, wgpu::CompositeAlphaMode::Opaque)) {
        alphaMode = wgpu::CompositeAlphaMode::Opaque;
    } else if (caps.alphaModeCount > 0) {
        alphaMode = caps.alphaModes[0];
    }

    // Drop usage bits the swapchain cannot support (e.g. COPY_SRC on some drivers); screenshots
    // render to an offscreen texture instead.
    if (caps.usages != wgpu::TextureUsage::None) {
        usage = usage & caps.usages;
    }

    device_ = *device;
    view_formats_ = std::move(viewFormats);
    config_ = {};
    config_.device = device_;
    config_.format = format;
    config_.usage = usage;
    config_.width = configuration.width;
    config_.height = configuration.height;
    config_.presentMode = presentMode;
    config_.alphaMode = alphaMode;
    config_.viewFormatCount = view_formats_.size();
    config_.viewFormats = view_formats_.empty() ? nullptr : view_formats_.data();
    needs_reconfigure_ = false;
    ReleaseCurrent();
    surface_.Configure(&config_);
}

void GPUCanvasContext::ReleaseCurrent() {
    if (!current_.IsEmpty()) {
        interop::Interface<interop::GPUTexture>(current_.Value()).As<GPUTexture>()->ReleaseHandle();
        current_.Reset();
    }
}

void GPUCanvasContext::unconfigure(Napi::Env) {
    ReleaseCurrent();
    needs_reconfigure_ = false;
    device_ = nullptr;
    surface_.Unconfigure();
}

// shortcut: the configuration is not kept as JS objects, so this reports none; keep a persistent
// reference to the device if a caller needs it.
std::optional<interop::GPUCanvasConfiguration> GPUCanvasContext::getConfiguration(Napi::Env) {
    return std::nullopt;
}

interop::Interface<interop::GPUTexture> GPUCanvasContext::getCurrentTexture(Napi::Env env) {
    if (!current_.IsEmpty()) {
        return interop::Interface<interop::GPUTexture>(current_.Value());
    }
    if (!device_) {
        Napi::Error::New(env, "getCurrentTexture: context is not configured").ThrowAsJavaScriptException();
        return {};
    }
    if (needs_reconfigure_) {
        surface_.Configure(&config_);
        needs_reconfigure_ = false;
    }
    wgpu::SurfaceTexture st;
    for (int attempt = 0; attempt < 2; attempt++) {
        surface_.GetCurrentTexture(&st);
        if (st.status == wgpu::SurfaceGetCurrentTextureStatus::SuccessOptimal) {
            break;
        }
        if (st.status == wgpu::SurfaceGetCurrentTextureStatus::SuccessSuboptimal) {
            needs_reconfigure_ = true;
            break;
        }
        // Outdated or lost: configure again with the same size and retry once.
        st.texture = nullptr;
        surface_.Configure(&config_);
    }
    if (!st.texture) {
        Napi::Error::New(env, "getCurrentTexture: the surface has no texture").ThrowAsJavaScriptException();
        return {};
    }
    wgpu::TextureDescriptor desc;
    desc.size = {config_.width, config_.height, 1};
    desc.format = config_.format;
    desc.usage = config_.usage;
    auto texture = interop::GPUTexture::Create<GPUTexture>(env, device_, desc, std::move(st.texture));
    current_ = Napi::Persistent(static_cast<Napi::Object>(texture));
    return texture;
}

std::variant<interop::Interface<interop::HTMLCanvasElement>,
             interop::Interface<interop::OffscreenCanvas>>
GPUCanvasContext::getCanvas(Napi::Env env) {
    Napi::Error::New(env, "a native window context has no canvas").ThrowAsJavaScriptException();
    return interop::Interface<interop::HTMLCanvasElement>{};
}

void GPUCanvasContext::present(Napi::Env) {
    if (current_.IsEmpty()) {
        return;
    }
    surface_.Present();
    ReleaseCurrent();
}

}  // namespace wgpu::binding
