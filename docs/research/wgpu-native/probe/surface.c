// Surface probe: an Xlib window -> wgpu surface; prints capabilities, configures, renders a few frames,
// resizes the window without reconfiguring and prints what getCurrentTexture reports.
// Usage: surface <adapterIndex>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <X11/Xlib.h>
#include "webgpu/wgpu.h"

#define SV(s) (int)((s).length == WGPU_STRLEN ? strlen((s).data ? (s).data : "") : (s).length), ((s).data ? (s).data : "")

static int dev_ready;
static WGPUDevice device;
static void on_device(WGPURequestDeviceStatus s, WGPUDevice d, WGPUStringView m, void *u1, void *u2) {
  (void)u1; (void)u2;
  if (s != WGPURequestDeviceStatus_Success) printf("requestDevice failed: %.*s\n", SV(m));
  device = d;
  dev_ready = 1;
}
static void on_err(WGPUDevice const *d, WGPUErrorType t, WGPUStringView m, void *u1, void *u2) {
  (void)d; (void)u1; (void)u2;
  printf("uncaptured error %d: %.*s\n", t, SV(m));
}

static const char *status_name(WGPUSurfaceGetCurrentTextureStatus s) {
  switch ((int)s) {
  case WGPUSurfaceGetCurrentTextureStatus_SuccessOptimal: return "SuccessOptimal";
  case WGPUSurfaceGetCurrentTextureStatus_SuccessSuboptimal: return "SuccessSuboptimal";
  case WGPUSurfaceGetCurrentTextureStatus_Timeout: return "Timeout";
  case WGPUSurfaceGetCurrentTextureStatus_Outdated: return "Outdated";
  case WGPUSurfaceGetCurrentTextureStatus_Lost: return "Lost";
  case WGPUSurfaceGetCurrentTextureStatus_Error: return "Error";
  case WGPUSurfaceGetCurrentTextureStatus_Occluded: return "Occluded(native)";
  default: return "?";
  }
}

static void frame(WGPUSurface surface, const char *what) {
  WGPUSurfaceTexture st = {0};
  wgpuSurfaceGetCurrentTexture(surface, &st);
  printf("  %s: getCurrentTexture status=%s texture=%s", what, status_name(st.status), st.texture ? "yes" : "null");
  if (st.texture) {
    printf(" size=%ux%u format=0x%x", wgpuTextureGetWidth(st.texture), wgpuTextureGetHeight(st.texture), wgpuTextureGetFormat(st.texture));
    WGPUTextureView v = wgpuTextureCreateView(st.texture, NULL);
    WGPUCommandEncoder e = wgpuDeviceCreateCommandEncoder(device, NULL);
    WGPURenderPassColorAttachment ca = WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT;
    ca.view = v;
    ca.loadOp = WGPULoadOp_Clear;
    ca.storeOp = WGPUStoreOp_Store;
    ca.clearValue = (WGPUColor){0.1, 0.3, 0.6, 1};
    WGPURenderPassDescriptor rp = WGPU_RENDER_PASS_DESCRIPTOR_INIT;
    rp.colorAttachmentCount = 1;
    rp.colorAttachments = &ca;
    WGPURenderPassEncoder p = wgpuCommandEncoderBeginRenderPass(e, &rp);
    wgpuRenderPassEncoderEnd(p);
    WGPUCommandBuffer cb = wgpuCommandEncoderFinish(e, NULL);
    wgpuQueueSubmit(wgpuDeviceGetQueue(device), 1, &cb);
    WGPUStatus ps = wgpuSurfacePresent(surface);
    printf(" present=%s", ps == WGPUStatus_Success ? "Success" : "Error");
    wgpuTextureViewRelease(v);
    wgpuTextureRelease(st.texture);
  }
  printf("\n");
}

int main(int argc, char **argv) {
  setvbuf(stdout, NULL, _IONBF, 0);
  int idx = argc > 1 ? atoi(argv[1]) : 0;
  Display *dpy = XOpenDisplay(NULL);
  if (!dpy) { printf("no X display\n"); return 1; }
  Window win = XCreateSimpleWindow(dpy, DefaultRootWindow(dpy), 0, 0, 320, 240, 0, 0, 0);
  XMapWindow(dpy, win);
  XSync(dpy, False);
  usleep(200000);

  WGPUInstance inst = wgpuCreateInstance(NULL);
  WGPUSurfaceSourceXlibWindow xs = {.chain = {.sType = WGPUSType_SurfaceSourceXlibWindow}, .display = dpy, .window = win};
  WGPUSurfaceDescriptor sd = {.nextInChain = &xs.chain};
  WGPUSurface surface = wgpuInstanceCreateSurface(inst, &sd);

  size_t n = wgpuInstanceEnumerateAdapters(inst, NULL, NULL);
  WGPUAdapter *as = calloc(n, sizeof *as);
  wgpuInstanceEnumerateAdapters(inst, NULL, as);
  WGPUAdapter a = as[idx];
  WGPUAdapterInfo info = {0};
  wgpuAdapterGetInfo(a, &info);
  printf("adapter %d: %.*s\n", idx, SV(info.device));

  WGPUSurfaceCapabilities caps = {0};
  wgpuSurfaceGetCapabilities(surface, a, &caps);
  printf("  usages=0x%llx formats:", (unsigned long long)caps.usages);
  for (size_t i = 0; i < caps.formatCount; i++) printf(" 0x%x", caps.formats[i]);
  printf("\n  presentModes:");
  for (size_t i = 0; i < caps.presentModeCount; i++) printf(" %d", caps.presentModes[i]);
  printf("\n  alphaModes:");
  for (size_t i = 0; i < caps.alphaModeCount; i++) printf(" %d", caps.alphaModes[i]);
  printf("\n");

  WGPUDeviceDescriptor dd = WGPU_DEVICE_DESCRIPTOR_INIT;
  dd.uncapturedErrorCallbackInfo.callback = on_err;
  WGPURequestDeviceCallbackInfo cb = {.mode = WGPUCallbackMode_AllowProcessEvents, .callback = on_device};
  wgpuAdapterRequestDevice(a, &dd, cb);
  while (!dev_ready) wgpuInstanceProcessEvents(inst);

  WGPUSurfaceConfiguration cfg = WGPU_SURFACE_CONFIGURATION_INIT;
  cfg.device = device;
  cfg.format = caps.formats[0];
  cfg.usage = WGPUTextureUsage_RenderAttachment;
  cfg.width = 320;
  cfg.height = 240;
  cfg.presentMode = WGPUPresentMode_Fifo;
  cfg.alphaMode = WGPUCompositeAlphaMode_Auto;
  wgpuSurfaceConfigure(surface, &cfg);
  for (int i = 0; i < 3; i++) frame(surface, "320x240");

  XResizeWindow(dpy, win, 480, 360);
  XSync(dpy, False);
  usleep(300000);
  for (int i = 0; i < 3; i++) frame(surface, "window now 480x360, not reconfigured");
  cfg.width = 480;
  cfg.height = 360;
  wgpuSurfaceConfigure(surface, &cfg);
  frame(surface, "reconfigured 480x360");

  XUnmapWindow(dpy, win);
  XSync(dpy, False);
  usleep(300000);
  frame(surface, "window unmapped");

  wgpuSurfaceUnconfigure(surface);
  wgpuSurfaceRelease(surface);
  XDestroyWindow(dpy, win);
  XCloseDisplay(dpy);
  printf("done\n");
  return 0;
}
