// Probe for wgpu-native: lists adapters with features/limits, checks how callbacks fire,
// runs a multi-draw-indirect + binding-array render, and checks which calls abort.
// Usage: probe list | probe async [adapterIndex] | probe render <adapterIndex> | probe abort <case>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>
#ifdef _WIN32
#include <windows.h>
static unsigned long tid(void) { return GetCurrentThreadId(); }
#else
#include <pthread.h>
#include <unistd.h>
#include <sys/wait.h>
static unsigned long tid(void) { return (unsigned long)pthread_self(); }
#endif
#include "webgpu/wgpu.h"

#define SV(s) (int)((s).length == WGPU_STRLEN ? strlen((s).data ? (s).data : "") : (s).length), ((s).data ? (s).data : "")
#define LIT(s) ((WGPUStringView){s, WGPU_STRLEN})

static const struct { uint32_t v; const char *n; } FEATURES[] = {
#include "features.inc"
};
static const char *feature_name(uint32_t v) {
  for (size_t i = 0; i < sizeof FEATURES / sizeof FEATURES[0]; i++)
    if (FEATURES[i].v == v) return FEATURES[i].n;
  return "?";
}
static const char *backend_name(WGPUBackendType b) {
  switch (b) {
  case WGPUBackendType_Vulkan: return "Vulkan";
  case WGPUBackendType_OpenGL: return "OpenGL";
  case WGPUBackendType_OpenGLES: return "OpenGLES";
  case WGPUBackendType_D3D12: return "D3D12";
  case WGPUBackendType_D3D11: return "D3D11";
  case WGPUBackendType_Metal: return "Metal";
  case WGPUBackendType_Null: return "Null";
  default: return "other";
  }
}
static const char *adapter_type_name(WGPUAdapterType t) {
  switch (t) {
  case WGPUAdapterType_DiscreteGPU: return "DiscreteGPU";
  case WGPUAdapterType_IntegratedGPU: return "IntegratedGPU";
  case WGPUAdapterType_CPU: return "CPU";
  default: return "Unknown";
  }
}

static void log_cb(WGPULogLevel level, WGPUStringView msg, void *u) {
  (void)u;
  fprintf(stderr, "[wgpu log %d] %.*s\n", level, SV(msg));
}

static WGPUInstance make_instance(void) {
  wgpuSetLogCallback(log_cb, NULL);
  wgpuSetLogLevel(WGPULogLevel_Warn);
  return wgpuCreateInstance(NULL);
}

static size_t adapters(WGPUInstance inst, WGPUAdapter **out) {
  size_t n = wgpuInstanceEnumerateAdapters(inst, NULL, NULL);
  *out = calloc(n ? n : 1, sizeof(WGPUAdapter));
  wgpuInstanceEnumerateAdapters(inst, NULL, *out);
  return n;
}

static void print_info(WGPUAdapter a, const char *indent) {
  WGPUAdapterInfo info = {0};
  wgpuAdapterGetInfo(a, &info);
  printf("%sdevice=\"%.*s\" vendor=\"%.*s\" arch=\"%.*s\" driver=\"%.*s\" backend=%s type=%s vendorID=0x%04x deviceID=0x%04x subgroup=%u..%u\n",
         indent, SV(info.device), SV(info.vendor), SV(info.architecture), SV(info.description),
         backend_name(info.backendType), adapter_type_name(info.adapterType), info.vendorID, info.deviceID,
         info.subgroupMinSize, info.subgroupMaxSize);
  wgpuAdapterInfoFreeMembers(info);
}

#define LIMITS(X) \
  X(maxTextureDimension1D) X(maxTextureDimension2D) X(maxTextureDimension3D) X(maxTextureArrayLayers) \
  X(maxBindGroups) X(maxBindGroupsPlusVertexBuffers) X(maxBindingsPerBindGroup) \
  X(maxDynamicUniformBuffersPerPipelineLayout) X(maxDynamicStorageBuffersPerPipelineLayout) \
  X(maxSampledTexturesPerShaderStage) X(maxSamplersPerShaderStage) X(maxStorageBuffersPerShaderStage) \
  X(maxStorageTexturesPerShaderStage) X(maxUniformBuffersPerShaderStage) X(maxUniformBufferBindingSize) \
  X(maxStorageBufferBindingSize) X(minUniformBufferOffsetAlignment) X(minStorageBufferOffsetAlignment) \
  X(maxVertexBuffers) X(maxBufferSize) X(maxVertexAttributes) X(maxVertexBufferArrayStride) \
  X(maxInterStageShaderVariables) X(maxColorAttachments) X(maxColorAttachmentBytesPerSample) \
  X(maxComputeWorkgroupStorageSize) X(maxComputeInvocationsPerWorkgroup) X(maxComputeWorkgroupSizeX) \
  X(maxComputeWorkgroupSizeY) X(maxComputeWorkgroupSizeZ) X(maxComputeWorkgroupsPerDimension) X(maxImmediateSize)

static void print_limits(const char *what, const WGPULimits *l, const WGPUNativeLimits *n) {
  printf("    %s limits:", what);
#define P(f) printf(" %s=%llu", #f, (unsigned long long)l->f);
  LIMITS(P)
#undef P
  if (n)
    printf(" native.maxNonSamplerBindings=%u native.maxBindingArrayElementsPerShaderStage=%u native.maxBindingArraySamplerElementsPerShaderStage=%u native.maxMultiviewViewCount=%u",
           n->maxNonSamplerBindings, n->maxBindingArrayElementsPerShaderStage,
           n->maxBindingArraySamplerElementsPerShaderStage, n->maxMultiviewViewCount);
  printf("\n");
}

static void print_features(WGPUSupportedFeatures *f) {
  printf("    features(%zu):", f->featureCount);
  for (size_t i = 0; i < f->featureCount; i++) printf(" %s", feature_name(f->features[i]));
  printf("\n");
}

/* ---------- list ---------- */
struct req { int fired; WGPUAdapter adapter; WGPUDevice device; char msg[512]; };
static void on_adapter(WGPURequestAdapterStatus s, WGPUAdapter a, WGPUStringView m, void *u1, void *u2) {
  (void)u2;
  struct req *r = u1;
  r->fired = 1;
  r->adapter = s == WGPURequestAdapterStatus_Success ? a : NULL;
  snprintf(r->msg, sizeof r->msg, "%.*s", SV(m));
}

static WGPUAdapter request_adapter(WGPUInstance inst, WGPURequestAdapterOptions *opts, int *sync) {
  struct req r = {0};
  WGPURequestAdapterCallbackInfo cb = {.mode = WGPUCallbackMode_AllowProcessEvents, .callback = on_adapter, .userdata1 = &r};
  wgpuInstanceRequestAdapter(inst, opts, cb);
  *sync = r.fired;
  while (!r.fired) wgpuInstanceProcessEvents(inst);
  if (!r.adapter) printf("    requestAdapter failed: %s\n", r.msg);
  return r.adapter;
}

static int cmd_list(void) {
  WGPUInstance inst = make_instance();
  WGPUAdapter *as;
  size_t n = adapters(inst, &as);
  printf("enumerateAdapters: %zu adapters\n", n);
  for (size_t i = 0; i < n; i++) {
    printf("[%zu]\n", i);
    print_info(as[i], "    ");
    WGPUSupportedFeatures f = {0};
    wgpuAdapterGetFeatures(as[i], &f);
    print_features(&f);
    wgpuSupportedFeaturesFreeMembers(f);
    WGPUNativeLimits nl = WGPU_NATIVE_LIMITS_INIT;
    WGPULimits l = WGPU_LIMITS_INIT;
    l.nextInChain = (WGPUChainedStruct *)&nl.chain;
    wgpuAdapterGetLimits(as[i], &l);
    print_limits("adapter", &l, &nl);
  }
  struct { const char *name; WGPURequestAdapterOptions o; } cases[] = {
      {"default (no options)", WGPU_REQUEST_ADAPTER_OPTIONS_INIT},
      {"powerPreference=low-power", WGPU_REQUEST_ADAPTER_OPTIONS_INIT},
      {"powerPreference=high-performance", WGPU_REQUEST_ADAPTER_OPTIONS_INIT},
      {"forceFallbackAdapter=true", WGPU_REQUEST_ADAPTER_OPTIONS_INIT},
      {"backendType=OpenGL", WGPU_REQUEST_ADAPTER_OPTIONS_INIT},
  };
  cases[1].o.powerPreference = WGPUPowerPreference_LowPower;
  cases[2].o.powerPreference = WGPUPowerPreference_HighPerformance;
  cases[3].o.forceFallbackAdapter = 1;
  cases[4].o.backendType = WGPUBackendType_OpenGL;
  for (size_t i = 0; i < sizeof cases / sizeof cases[0]; i++) {
    int sync;
    WGPUAdapter a = request_adapter(inst, i == 0 ? NULL : &cases[i].o, &sync);
    printf("requestAdapter %s: callback fired inside the call=%d\n", cases[i].name, sync);
    if (a) {
      print_info(a, "    ");
      WGPULimits l = WGPU_LIMITS_INIT;
      // A device made without requiredLimits gets these (the WebGPU defaults, clamped to the adapter).
      struct req r = {0};
      (void)r;
      wgpuAdapterRelease(a);
    }
  }
  return 0;
}

/* ---------- async ---------- */
static unsigned long main_tid;
static int lost_fired, uncaptured_fired;
static void on_lost(WGPUDevice const *d, WGPUDeviceLostReason reason, WGPUStringView m, void *u1, void *u2) {
  (void)d; (void)u1; (void)u2;
  lost_fired++;
  printf("    device-lost callback: reason=%d message=\"%.*s\" thread=%s\n", reason, SV(m), tid() == main_tid ? "main" : "other");
}
static void on_uncaptured(WGPUDevice const *d, WGPUErrorType t, WGPUStringView m, void *u1, void *u2) {
  (void)d; (void)u1; (void)u2;
  uncaptured_fired++;
  char first[200];
  snprintf(first, sizeof first, "%.*s", SV(m));
  for (char *p = first; *p; p++) if (*p == '\n') *p = ' ';
  printf("    uncaptured-error callback: type=%d message=\"%s...\"\n", t, first);
}
static void on_device(WGPURequestDeviceStatus s, WGPUDevice d, WGPUStringView m, void *u1, void *u2) {
  (void)u2;
  struct req *r = u1;
  r->fired = 1;
  r->device = s == WGPURequestDeviceStatus_Success ? d : NULL;
  snprintf(r->msg, sizeof r->msg, "%.*s", SV(m));
}

static const WGPULimits *required_limits;
static WGPUDevice make_device(WGPUInstance inst, WGPUAdapter a, const WGPUFeatureName *feats, size_t nfeats,
                              int with_handlers) {
  struct req r = {0};
  WGPUDeviceDescriptor dd = WGPU_DEVICE_DESCRIPTOR_INIT;
  dd.requiredLimits = required_limits;
  dd.requiredFeatures = feats;
  dd.requiredFeatureCount = nfeats;
  if (with_handlers) {
    dd.deviceLostCallbackInfo.mode = WGPUCallbackMode_AllowSpontaneous;
    dd.deviceLostCallbackInfo.callback = on_lost;
    dd.uncapturedErrorCallbackInfo.callback = on_uncaptured;
  }
  WGPURequestDeviceCallbackInfo cb = {.mode = WGPUCallbackMode_AllowProcessEvents, .callback = on_device, .userdata1 = &r};
  wgpuAdapterRequestDevice(a, &dd, cb);
  printf("    requestDevice: callback fired inside the call=%d\n", r.fired);
  while (!r.fired) wgpuInstanceProcessEvents(inst);
  if (!r.device) printf("    requestDevice failed: %s\n", r.msg);
  return r.device;
}

static int map_fired, done_fired;
static unsigned long map_tid;
static void on_map(WGPUMapAsyncStatus s, WGPUStringView m, void *u1, void *u2) {
  (void)u1; (void)u2;
  map_fired = 1;
  map_tid = tid();
  printf("    mapAsync callback: status=%d message=\"%.*s\" thread=%s\n", s, SV(m), tid() == main_tid ? "main" : "other");
}
static void on_done(WGPUQueueWorkDoneStatus s, WGPUStringView m, void *u1, void *u2) {
  (void)m; (void)u1; (void)u2;
  done_fired = 1;
  printf("    onSubmittedWorkDone callback: status=%d thread=%s\n", s, tid() == main_tid ? "main" : "other");
}
static int pop_fired;
static void on_pop(WGPUPopErrorScopeStatus s, WGPUErrorType t, WGPUStringView m, void *u1, void *u2) {
  (void)u1; (void)u2;
  pop_fired = 1;
  char first[160];
  snprintf(first, sizeof first, "%.*s", SV(m));
  for (char *p = first; *p; p++) if (*p == '\n') *p = ' ';
  printf("    popErrorScope callback: status=%d type=%d message=\"%s...\"\n", s, t, first);
}

#ifndef _WIN32
static void *poll_thread(void *dev) {
  wgpuDevicePoll((WGPUDevice)dev, 1, NULL);
  return NULL;
}
#endif

static WGPUAdapter pick(WGPUInstance inst, int idx) {
  if (idx < 0) {
    int sync;
    return request_adapter(inst, NULL, &sync);
  }
  WGPUAdapter *as;
  size_t n = adapters(inst, &as);
  if ((size_t)idx >= n) { printf("no adapter %d\n", idx); exit(2); }
  return as[idx];
}

static int cmd_async(int idx) {
  main_tid = tid();
  WGPUInstance inst = make_instance();
  WGPUAdapter a = pick(inst, idx);
  print_info(a, "    ");
  WGPUDevice dev = make_device(inst, a, NULL, 0, 1);
  WGPULimits dl = WGPU_LIMITS_INIT;
  wgpuDeviceGetLimits(dev, &dl);
  print_limits("device (no requiredLimits)", &dl, NULL);
  WGPUQueue q = wgpuDeviceGetQueue(dev);

  WGPUBufferDescriptor bd = WGPU_BUFFER_DESCRIPTOR_INIT;
  bd.size = 16;
  bd.usage = WGPUBufferUsage_MapRead | WGPUBufferUsage_CopyDst;
  WGPUBuffer rb = wgpuDeviceCreateBuffer(dev, &bd);
  uint32_t data[4] = {1, 2, 3, 4};
  wgpuQueueWriteBuffer(q, rb, 0, data, sizeof data);

  printf("  1. mapAsync after writeBuffer, nothing submitted:\n");
  WGPUBufferMapCallbackInfo mcb = {.mode = WGPUCallbackMode_AllowProcessEvents, .callback = on_map};
  WGPUFuture fut = wgpuBufferMapAsync(rb, WGPUMapMode_Read, 0, 16, mcb);
  printf("    returned future id=%llu; fired inside mapAsync=%d\n", (unsigned long long)fut.id, map_fired);
  int iters = 0;
  while (!map_fired && iters < 1000) { wgpuInstanceProcessEvents(inst); iters++; }
  printf("    fired after %d wgpuInstanceProcessEvents calls\n", iters);
  const uint32_t *p = wgpuBufferGetConstMappedRange(rb, 0, 16);
  printf("    mapped data: %u %u %u %u\n", p[0], p[1], p[2], p[3]);
  wgpuBufferUnmap(rb);

  printf("  2. onSubmittedWorkDone, then an empty submit, no polling:\n");
  WGPUQueueWorkDoneCallbackInfo dcb = {.mode = WGPUCallbackMode_AllowProcessEvents, .callback = on_done};
  wgpuQueueOnSubmittedWorkDone(q, dcb);
  printf("    fired inside onSubmittedWorkDone=%d\n", done_fired);
  WGPUCommandEncoder enc = wgpuDeviceCreateCommandEncoder(dev, NULL);
  WGPUCommandBuffer cbuf = wgpuCommandEncoderFinish(enc, NULL);
  wgpuQueueSubmit(q, 1, &cbuf);
  printf("    fired inside wgpuQueueSubmit=%d\n", done_fired);
  iters = 0;
  while (!done_fired && iters < 100000) { wgpuInstanceProcessEvents(inst); iters++; }
  printf("    fired after %d wgpuInstanceProcessEvents calls\n", iters);

#ifndef _WIN32
  printf("  3. mapAsync, then wgpuDevicePoll(wait) on another thread:\n");
  map_fired = 0;
  wgpuBufferMapAsync(rb, WGPUMapMode_Read, 0, 16, mcb);
  pthread_t th;
  pthread_create(&th, NULL, poll_thread, dev);
  pthread_join(th, NULL);
  printf("    fired=%d on %s thread\n", map_fired, map_fired ? (map_tid == main_tid ? "main" : "the polling") : "-");
  if (map_fired) wgpuBufferUnmap(rb);
#endif

  printf("  4. popErrorScope around an invalid createBuffer (MapRead|MapWrite):\n");
  wgpuDevicePushErrorScope(dev, WGPUErrorFilter_Validation);
  bd.usage = WGPUBufferUsage_MapRead | WGPUBufferUsage_MapWrite;
  WGPUBuffer bad = wgpuDeviceCreateBuffer(dev, &bd);
  printf("    createBuffer returned %s handle\n", bad ? "a non-null (error object)" : "a NULL");
  WGPUPopErrorScopeCallbackInfo pcb = {.mode = WGPUCallbackMode_AllowProcessEvents, .callback = on_pop};
  wgpuDevicePopErrorScope(dev, pcb);
  printf("    fired inside popErrorScope=%d\n", pop_fired);

  printf("  5. invalid createBuffer with no scope:\n");
  wgpuDeviceCreateBuffer(dev, &bd);
  printf("    uncaptured callback fired inside the call=%d\n", uncaptured_fired);

  printf("  6. errors inside a command encoder (invalid copy) surface at Finish/Submit?\n");
  uncaptured_fired = 0;
  enc = wgpuDeviceCreateCommandEncoder(dev, NULL);
  wgpuCommandEncoderCopyBufferToBuffer(enc, rb, 0, rb, 0, 16); // MapRead buffer has no CopySrc and src==dst
  printf("    after the bad copy: uncaptured=%d\n", uncaptured_fired);
  cbuf = wgpuCommandEncoderFinish(enc, NULL);
  printf("    after Finish: uncaptured=%d\n", uncaptured_fired);

  printf("  7. device.destroy():\n");
  lost_fired = 0;
  wgpuDeviceDestroy(dev);
  printf("    lost fired inside destroy=%d\n", lost_fired);
  for (int i = 0; i < 10; i++) wgpuInstanceProcessEvents(inst);
  wgpuDevicePoll(dev, 0, NULL);
  printf("    lost fired after ProcessEvents/Poll=%d\n", lost_fired);
  bd.usage = WGPUBufferUsage_CopyDst;
  uncaptured_fired = 0;
  wgpuDeviceCreateBuffer(dev, &bd);
  printf("    after createBuffer on destroyed device: lost=%d uncaptured=%d\n", lost_fired, uncaptured_fired);
  enc = wgpuDeviceCreateCommandEncoder(dev, NULL);
  cbuf = wgpuCommandEncoderFinish(enc, NULL);
  wgpuQueueSubmit(q, 1, &cbuf);
  printf("    after submit on destroyed device: lost=%d uncaptured=%d\n", lost_fired, uncaptured_fired);
  return 0;
}

/* ---------- render: multi-draw-indirect + binding array, timestamps ---------- */
static const char *WGSL =
    "@group(0) @binding(0) var texs: binding_array<texture_2d<f32>, 2>;\n"
    "struct VO { @builtin(position) p: vec4f, @location(0) @interpolate(flat) i: u32 }\n"
    "@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> VO {\n"
    "  var xs = array<f32, 6>(0., 1., 0., 0., 1., 1.);\n"
    "  var ys = array<f32, 6>(0., 0., 1., 1., 0., 1.);\n"
    "  return VO(vec4f(-1.0 + f32(i) + xs[v], -1.0 + 2.0 * ys[v], 0., 1.), i);\n"
    "}\n"
    "@fragment fn fs(in: VO) -> @location(0) vec4f { return textureLoad(texs[in.i], vec2i(0, 0), 0); }\n";

static int has(WGPUAdapter a, uint32_t f) { return wgpuAdapterHasFeature(a, (WGPUFeatureName)f); }

static void wait_map(WGPUInstance inst, WGPUDevice dev, WGPUBuffer b, size_t size) {
  map_fired = 0;
  WGPUBufferMapCallbackInfo mcb = {.mode = WGPUCallbackMode_AllowProcessEvents, .callback = on_map};
  wgpuBufferMapAsync(b, WGPUMapMode_Read, 0, size, mcb);
  while (!map_fired) { wgpuDevicePoll(dev, 1, NULL); wgpuInstanceProcessEvents(inst); }
}

static int cmd_render(int idx, int use_count) {
  main_tid = tid();
  WGPUInstance inst = make_instance();
  WGPUAdapter a = pick(inst, idx);
  print_info(a, "    ");
  WGPUFeatureName feats[8];
  size_t nf = 0;
  uint32_t need[] = {WGPUFeatureName_IndirectFirstInstance, WGPUNativeFeature_TextureBindingArray,
                     WGPUNativeFeature_SampledTextureAndStorageBufferArrayNonUniformIndexing};
  for (size_t i = 0; i < 3; i++) {
    if (!has(a, need[i])) { printf("    SKIP: adapter lacks %s\n", feature_name(need[i])); return 0; }
    feats[nf++] = (WGPUFeatureName)need[i];
  }
  int ts = has(a, WGPUFeatureName_TimestampQuery), ts_pass = has(a, WGPUNativeFeature_TimestampQueryInsidePasses);
  int mdic = has(a, WGPUNativeFeature_MultiDrawIndirectCount);
  if (ts) feats[nf++] = WGPUFeatureName_TimestampQuery;
  if (ts_pass) feats[nf++] = (WGPUFeatureName)WGPUNativeFeature_TimestampQueryInsidePasses;
  if (use_count && !mdic) { printf("    SKIP: no MultiDrawIndirectCount\n"); return 0; }
  if (use_count) feats[nf++] = (WGPUFeatureName)WGPUNativeFeature_MultiDrawIndirectCount;
  // Binding arrays need a native limit above its default of 0.
  static WGPUNativeLimits nl;
  nl = (WGPUNativeLimits)WGPU_NATIVE_LIMITS_INIT;
  static WGPULimits rl;
  rl = (WGPULimits)WGPU_LIMITS_INIT;
  nl.maxBindingArrayElementsPerShaderStage = 2;
  rl.nextInChain = (WGPUChainedStruct *)&nl.chain;
  required_limits = &rl;
  WGPUDevice dev = make_device(inst, a, feats, nf, 1);
  WGPUQueue q = wgpuDeviceGetQueue(dev);

  WGPUTexture tex[2];
  WGPUTextureView views[2];
  uint8_t colors[2][4] = {{255, 0, 0, 255}, {0, 255, 0, 255}};
  for (int i = 0; i < 2; i++) {
    WGPUTextureDescriptor td = WGPU_TEXTURE_DESCRIPTOR_INIT;
    td.size = (WGPUExtent3D){1, 1, 1};
    td.format = WGPUTextureFormat_RGBA8Unorm;
    td.usage = WGPUTextureUsage_TextureBinding | WGPUTextureUsage_CopyDst;
    tex[i] = wgpuDeviceCreateTexture(dev, &td);
    WGPUTexelCopyTextureInfo dst = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
    dst.texture = tex[i];
    WGPUTexelCopyBufferLayout lay = {0, 4, 1};
    wgpuQueueWriteTexture(q, &dst, colors[i], 4, &lay, &(WGPUExtent3D){1, 1, 1});
    views[i] = wgpuTextureCreateView(tex[i], NULL);
  }
  WGPUBindGroupLayoutEntryExtras lex = {.chain = {.sType = (WGPUSType)WGPUSType_BindGroupLayoutEntryExtras}, .count = 2};
  WGPUBindGroupLayoutEntry le = WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
  le.nextInChain = &lex.chain;
  le.binding = 0;
  le.visibility = WGPUShaderStage_Fragment;
  le.texture.sampleType = WGPUTextureSampleType_Float;
  le.texture.viewDimension = WGPUTextureViewDimension_2D;
  WGPUBindGroupLayoutDescriptor bgld = WGPU_BIND_GROUP_LAYOUT_DESCRIPTOR_INIT;
  bgld.entryCount = 1;
  bgld.entries = &le;
  WGPUBindGroupLayout bgl = wgpuDeviceCreateBindGroupLayout(dev, &bgld);
  WGPUBindGroupEntryExtras bex = {.chain = {.sType = (WGPUSType)WGPUSType_BindGroupEntryExtras}, .textureViews = views, .textureViewCount = 2};
  WGPUBindGroupEntry be = WGPU_BIND_GROUP_ENTRY_INIT;
  be.nextInChain = &bex.chain;
  be.binding = 0;
  WGPUBindGroupDescriptor bgd = WGPU_BIND_GROUP_DESCRIPTOR_INIT;
  bgd.layout = bgl;
  bgd.entryCount = 1;
  bgd.entries = &be;
  WGPUBindGroup bg = wgpuDeviceCreateBindGroup(dev, &bgd);

  WGPUShaderSourceWGSL src = {.chain = {.sType = WGPUSType_ShaderSourceWGSL}, .code = LIT(WGSL)};
  WGPUShaderModuleDescriptor smd = {.nextInChain = &src.chain};
  WGPUShaderModule sm = wgpuDeviceCreateShaderModule(dev, &smd);
  WGPUPipelineLayoutDescriptor pld = WGPU_PIPELINE_LAYOUT_DESCRIPTOR_INIT;
  pld.bindGroupLayoutCount = 1;
  pld.bindGroupLayouts = &bgl;
  WGPUPipelineLayout pl = wgpuDeviceCreatePipelineLayout(dev, &pld);
  WGPUColorTargetState cts = WGPU_COLOR_TARGET_STATE_INIT;
  cts.format = WGPUTextureFormat_RGBA8Unorm;
  WGPUFragmentState fs = WGPU_FRAGMENT_STATE_INIT;
  fs.module = sm;
  fs.entryPoint = LIT("fs");
  fs.targetCount = 1;
  fs.targets = &cts;
  WGPURenderPipelineDescriptor rpd = WGPU_RENDER_PIPELINE_DESCRIPTOR_INIT;
  rpd.layout = pl;
  rpd.vertex.module = sm;
  rpd.vertex.entryPoint = LIT("vs");
  rpd.fragment = &fs;
  WGPURenderPipeline pipe = wgpuDeviceCreateRenderPipeline(dev, &rpd);

  WGPUTextureDescriptor td = WGPU_TEXTURE_DESCRIPTOR_INIT;
  td.size = (WGPUExtent3D){2, 1, 1};
  td.format = WGPUTextureFormat_RGBA8Unorm;
  td.usage = WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_CopySrc;
  WGPUTexture target = wgpuDeviceCreateTexture(dev, &td);
  WGPUTextureView tv = wgpuTextureCreateView(target, NULL);

  uint32_t draws[9] = {6, 1, 0, 0, 6, 1, 0, 1, 2}; // two DrawIndirectArgs, then the count
  WGPUBufferDescriptor bd = WGPU_BUFFER_DESCRIPTOR_INIT;
  bd.size = sizeof draws + 12;
  bd.usage = WGPUBufferUsage_Indirect | WGPUBufferUsage_CopyDst;
  WGPUBuffer ib = wgpuDeviceCreateBuffer(dev, &bd);
  wgpuQueueWriteBuffer(q, ib, 0, draws, 36);
  bd.size = 256;
  bd.usage = WGPUBufferUsage_MapRead | WGPUBufferUsage_CopyDst;
  WGPUBuffer rb = wgpuDeviceCreateBuffer(dev, &bd);

  WGPUQuerySet qs = NULL;
  WGPUBuffer qbuf = NULL, qread = NULL;
  int nq = ts_pass ? 4 : 2;
  if (ts) {
    WGPUQuerySetDescriptor qsd = {.type = WGPUQueryType_Timestamp, .count = (uint32_t)nq};
    qs = wgpuDeviceCreateQuerySet(dev, &qsd);
    bd.size = 8 * nq;
    bd.usage = WGPUBufferUsage_QueryResolve | WGPUBufferUsage_CopySrc;
    qbuf = wgpuDeviceCreateBuffer(dev, &bd);
    bd.usage = WGPUBufferUsage_MapRead | WGPUBufferUsage_CopyDst;
    qread = wgpuDeviceCreateBuffer(dev, &bd);
  }

  WGPUCommandEncoder enc = wgpuDeviceCreateCommandEncoder(dev, NULL);
  WGPURenderPassColorAttachment ca = WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT;
  ca.view = tv;
  ca.loadOp = WGPULoadOp_Clear;
  ca.storeOp = WGPUStoreOp_Store;
  ca.clearValue = (WGPUColor){0, 0, 1, 1};
  WGPUPassTimestampWrites tw = {.querySet = qs, .beginningOfPassWriteIndex = 0, .endOfPassWriteIndex = 1};
  WGPURenderPassDescriptor rpdesc = WGPU_RENDER_PASS_DESCRIPTOR_INIT;
  rpdesc.colorAttachmentCount = 1;
  rpdesc.colorAttachments = &ca;
  if (ts) rpdesc.timestampWrites = &tw;
  WGPURenderPassEncoder pass = wgpuCommandEncoderBeginRenderPass(enc, &rpdesc);
  wgpuRenderPassEncoderSetPipeline(pass, pipe);
  wgpuRenderPassEncoderSetBindGroup(pass, 0, bg, 0, NULL);
  if (ts_pass) wgpuRenderPassEncoderWriteTimestamp(pass, qs, 2);
  if (use_count)
    wgpuRenderPassEncoderMultiDrawIndirectCount(pass, ib, 0, ib, 32, 2);
  else
    wgpuRenderPassEncoderMultiDrawIndirect(pass, ib, 0, 2);
  if (ts_pass) wgpuRenderPassEncoderWriteTimestamp(pass, qs, 3);
  wgpuRenderPassEncoderEnd(pass);
  WGPUTexelCopyTextureInfo csrc = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
  csrc.texture = target;
  WGPUTexelCopyBufferInfo cdst = WGPU_TEXEL_COPY_BUFFER_INFO_INIT;
  cdst.buffer = rb;
  cdst.layout.bytesPerRow = 256;
  cdst.layout.rowsPerImage = 1;
  wgpuCommandEncoderCopyTextureToBuffer(enc, &csrc, &cdst, &(WGPUExtent3D){2, 1, 1});
  if (ts) {
    wgpuCommandEncoderResolveQuerySet(enc, qs, 0, nq, qbuf, 0);
    wgpuCommandEncoderCopyBufferToBuffer(enc, qbuf, 0, qread, 0, 8 * nq);
  }
  WGPUCommandBuffer cb = wgpuCommandEncoderFinish(enc, NULL);
  wgpuQueueSubmit(q, 1, &cb);
  wait_map(inst, dev, rb, 256);
  const uint8_t *px = wgpuBufferGetConstMappedRange(rb, 0, 8);
  int ok = px[0] == 255 && px[1] == 0 && px[5] == 255 && px[4] == 0;
  printf("    %s: pixel0=(%u,%u,%u,%u) pixel1=(%u,%u,%u,%u) -> %s\n",
         use_count ? "multiDrawIndirectCount" : "multiDrawIndirect", px[0], px[1], px[2], px[3], px[4], px[5], px[6], px[7],
         ok ? "OK (instance 0 sampled texs[0] red, instance 1 sampled texs[1] green)" : "WRONG");
  if (ts) {
    wait_map(inst, dev, qread, 8 * nq);
    const uint64_t *t = wgpuBufferGetConstMappedRange(qread, 0, 8 * nq);
    float period = wgpuQueueGetTimestampPeriod(q);
    printf("    timestamps: period=%g ns/tick, pass begin..end=%llu ticks", period, (unsigned long long)(t[1] - t[0]));
    if (ts_pass) printf(", inside-pass writes=%llu ticks", (unsigned long long)(t[3] - t[2]));
    printf("\n");
  }
  return ok ? 0 : 1;
}

/* ---------- abort: which calls kill the process ---------- */
static int cmd_abort(const char *what) {
  WGPUInstance inst = make_instance();
  WGPUAdapter a = pick(inst, -1);
  WGPUDevice dev = make_device(inst, a, NULL, 0, 1);
  WGPUBufferDescriptor bd = WGPU_BUFFER_DESCRIPTOR_INIT;
  bd.size = 16;
  bd.usage = WGPUBufferUsage_CopyDst;
  WGPUBuffer b = wgpuDeviceCreateBuffer(dev, &bd);
  fflush(stdout);
  if (!strcmp(what, "setlabel")) wgpuBufferSetLabel(b, LIT("x"));
  else if (!strcmp(what, "mapstate")) wgpuBufferGetMapState(b);
  else if (!strcmp(what, "popempty")) {
    WGPUPopErrorScopeCallbackInfo pcb = {.mode = WGPUCallbackMode_AllowProcessEvents, .callback = on_pop};
    wgpuDevicePopErrorScope(dev, pcb);
  } else if (!strcmp(what, "waitany")) {
    WGPUFutureWaitInfo w = {0};
    wgpuInstanceWaitAny(inst, 1, &w, 0);
  } else if (!strcmp(what, "nohandler")) {
    WGPUDevice d2 = make_device(inst, a, NULL, 0, 0);
    bd.usage = WGPUBufferUsage_MapRead | WGPUBufferUsage_MapWrite;
    wgpuDeviceCreateBuffer(d2, &bd);
  } else if (!strcmp(what, "compilationinfo")) {
    WGPUShaderSourceWGSL src = {.chain = {.sType = WGPUSType_ShaderSourceWGSL}, .code = LIT("@compute @workgroup_size(1) fn main() {}")};
    WGPUShaderModuleDescriptor smd = {.nextInChain = &src.chain};
    WGPUShaderModule sm = wgpuDeviceCreateShaderModule(dev, &smd);
    WGPUCompilationInfoCallbackInfo ci = {0};
    wgpuShaderModuleGetCompilationInfo(sm, ci);
  } else if (!strcmp(what, "badshader")) {
    WGPUShaderSourceWGSL src = {.chain = {.sType = WGPUSType_ShaderSourceWGSL}, .code = LIT("fn main( {")};
    WGPUShaderModuleDescriptor smd = {.nextInChain = &src.chain};
    WGPUShaderModule sm = wgpuDeviceCreateShaderModule(dev, &smd);
    printf("bad shader: module=%s uncaptured=%d\n", sm ? "non-null" : "null", uncaptured_fired);
  } else if (!strcmp(what, "asyncpipeline")) {
    WGPUCreateComputePipelineAsyncCallbackInfo ci = {0};
    WGPUComputePipelineDescriptor d = WGPU_COMPUTE_PIPELINE_DESCRIPTOR_INIT;
    wgpuDeviceCreateComputePipelineAsync(dev, &d, ci);
  } else if (!strcmp(what, "allfeatures")) {
    // Request every feature the adapter reports, as the engine does.
    WGPUSupportedFeatures f = {0};
    wgpuAdapterGetFeatures(a, &f);
    WGPUDevice d2 = make_device(inst, a, f.features, f.featureCount, 1);
    printf("device with all %zu adapter features: %s\n", f.featureCount, d2 ? "created" : "FAILED");
    if (d2) {
      WGPUSupportedFeatures g = {0};
      wgpuDeviceGetFeatures(d2, &g);
      printf("device reports %zu features\n", g.featureCount);
    }
  } else if (!strcmp(what, "subgroups")) {
    // The standard "subgroups" feature name, which the adapter never reports.
    WGPUFeatureName s = WGPUFeatureName_Subgroups;
    WGPUDevice d2 = make_device(inst, a, &s, 1, 1);
    printf("device requesting standard Subgroups: %s, hasFeature(Subgroups)=%u hasFeature(native Subgroup)=%u\n",
           d2 ? "created" : "FAILED", d2 ? wgpuDeviceHasFeature(d2, WGPUFeatureName_Subgroups) : 0,
           d2 ? wgpuDeviceHasFeature(d2, (WGPUFeatureName)WGPUNativeFeature_Subgroup) : 0);
  } else { printf("unknown case\n"); return 2; }
  printf("returned normally\n");
  return 0;
}

int main(int argc, char **argv) {
  setvbuf(stdout, NULL, _IONBF, 0);
  if (argc < 2) { fprintf(stderr, "usage: probe list|async [i]|render i [count]|abort case\n"); return 2; }
  if (!strcmp(argv[1], "list")) return cmd_list();
  if (!strcmp(argv[1], "async")) return cmd_async(argc > 2 ? atoi(argv[2]) : -1);
  if (!strcmp(argv[1], "render")) return cmd_render(argc > 2 ? atoi(argv[2]) : -1, argc > 3);
  if (!strcmp(argv[1], "abort")) return cmd_abort(argv[2]);
  return 2;
}
