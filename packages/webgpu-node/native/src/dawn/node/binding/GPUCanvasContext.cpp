// Presents to a native window (X11 or Win32) through a wgpu Surface.

#include "src/dawn/node/binding/GPUCanvasContext.h"

#include <algorithm>
#include <cerrno>
#include <cstdlib>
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

bool ParseHandle(const std::string& hex, uint64_t* out) {
    if (hex.empty()) {
        *out = 0;
        return false;
    }
    char* end = nullptr;
    errno = 0;
    unsigned long long val = std::strtoull(hex.c_str(), &end, 16);
    if (errno != 0 || end != hex.c_str() + hex.size() || val == 0) {
        *out = 0;
        return false;
    }
    *out = static_cast<uint64_t>(val);
    return true;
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
    uint64_t hwnd = 0;
    if (window.kind != "win32" || !ParseHandle(window.windowHandle, &hwnd)) {
        Napi::Error::New(env, "createCanvasContext: expected a win32 window with a non-zero hex handle")
            .ThrowAsJavaScriptException();
        return {};
    }
    wgpu::SurfaceSourceWindowsHWND source;
    source.hinstance = GetModuleHandleW(nullptr);
    source.hwnd = reinterpret_cast<void*>(hwnd);
#else
    uint64_t display = 0;
    uint64_t xwindow = 0;
    if (window.kind != "x11" || !ParseHandle(window.displayHandle, &display) ||
        !ParseHandle(window.windowHandle, &xwindow)) {
        Napi::Error::New(env, "createCanvasContext: expected an x11 window with non-zero hex handles")
            .ThrowAsJavaScriptException();
        return {};
    }
    wgpu::SurfaceSourceXlibWindow source;
    source.display = reinterpret_cast<void*>(display);
    source.window = xwindow;
#endif
    desc.nextInChain = &source;
    wgpu::Surface surface = instance.CreateSurface(&desc);
    if (!surface) {
        Napi::Error::New(env, "createCanvasContext: failed to create Vulkan surface")
            .ThrowAsJavaScriptException();
        return {};
    }
    return interop::GPUCanvasContext::Create<GPUCanvasContext>(env, std::move(surface));
}

GPUCanvasContext::GPUCanvasContext(wgpu::Surface surface) : surface_(std::move(surface)) {}

GPUCanvasContext::~GPUCanvasContext() {
    if (current_handle_) {
        *current_handle_ = nullptr;
        current_handle_.reset();
    }
    if (device_ && surface_) {
        surface_.Unconfigure();
    }
    config_ = {};
    view_formats_.clear();
    device_ = nullptr;
    surface_ = nullptr;
}

void GPUCanvasContext::configure(Napi::Env env, interop::GPUCanvasConfiguration configuration) {
    if (!surface_) {
        Napi::Error::New(env, "configure: surface has been destroyed").ThrowAsJavaScriptException();
        return;
    }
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
    if (surface_.GetCapabilities(device->Adapter(), &caps) != wgpu::Status::Success) {
        Napi::Error::New(env, "configure: failed to query surface capabilities")
            .ThrowAsJavaScriptException();
        return;
    }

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
    if (current_handle_) {
        *current_handle_ = nullptr;
        current_handle_.reset();
    }
    if (!current_.IsEmpty()) {
        current_.Reset();
    }
}

void GPUCanvasContext::unconfigure(Napi::Env) {
    ReleaseCurrent();
    needs_reconfigure_ = false;
    if (device_ && surface_) {
        surface_.Unconfigure();
    }
    config_ = {};
    view_formats_.clear();
    device_ = nullptr;
}

void GPUCanvasContext::destroy(Napi::Env env) {
    unconfigure(env);
    surface_ = nullptr;
}

// shortcut: the configuration is not kept as JS objects, so this reports none; keep a persistent
// reference to the device if a caller needs it.
std::optional<interop::GPUCanvasConfiguration> GPUCanvasContext::getConfiguration(Napi::Env) {
    return std::nullopt;
}

interop::Interface<interop::GPUTexture> GPUCanvasContext::getCurrentTexture(Napi::Env env) {
    if (!surface_) {
        Napi::Error::New(env, "getCurrentTexture: surface has been destroyed")
            .ThrowAsJavaScriptException();
        return {};
    }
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
        if (attempt == 0) {
            surface_.Configure(&config_);
        }
    }
    if (!st.texture ||
        (st.status != wgpu::SurfaceGetCurrentTextureStatus::SuccessOptimal &&
         st.status != wgpu::SurfaceGetCurrentTextureStatus::SuccessSuboptimal)) {
        st.texture = nullptr;
        Napi::Error::New(env, "getCurrentTexture: the surface has no texture").ThrowAsJavaScriptException();
        return {};
    }
    wgpu::TextureDescriptor desc;
    desc.size = {config_.width, config_.height, 1};
    desc.format = config_.format;
    desc.usage = config_.usage;
    current_handle_ = std::make_shared<wgpu::Texture>(std::move(st.texture));
    auto texture = interop::GPUTexture::Create<GPUTexture>(env, device_, desc, current_handle_);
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
    if (!surface_ || current_.IsEmpty()) {
        return;
    }
    surface_.Present();
    ReleaseCurrent();
}

}  // namespace wgpu::binding
