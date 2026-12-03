import { CString, dlopen, FFIType, type Pointer, ptr, suffix } from "bun:ffi";
import { existsSync, readdirSync } from "node:fs";
import { basename, dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import {
  type HostImeState,
  type HostInputEvent,
  IcicleError,
  type InspectionMethods,
  type Nullable,
  type Optional,
  type UpscaleQuality,
  type UpscalerKind,
} from "@icicle-engine/core";

export interface NativeAddonVersion {
  readonly addonVersion: string;
  readonly ffiAbiVersion: number;
  readonly platform: string;
  readonly arch: string;
  readonly glfwLoaded: boolean;
  readonly glfwVersion: string;
  readonly glfwPlatform: string;
  /** The C library's character-type locale once GLFW started, which input methods read. */
  readonly textLocale: string;
}

export interface VulkanCooperativeMatrixConfig {
  readonly m: number;
  readonly n: number;
  readonly k: number;
  readonly aType: string;
  readonly bType: string;
  readonly cType: string;
  readonly resultType: string;
  readonly scope: string;
}

export interface VulkanDeviceInfo {
  readonly index: number;
  readonly vendorId: number;
  readonly deviceId: number;
  readonly deviceName: string;
  readonly deviceType: "discrete" | "integrated" | "virtual" | "cpu" | "other";
  readonly apiVersion: string;
  readonly apiVersionRaw: number;
  readonly driverName: string;
  readonly driverInfo: string;
  readonly extensionCount: number;
  readonly cooperativeMatrix: boolean;
  readonly cooperativeMatrixConfigs: readonly VulkanCooperativeMatrixConfig[];
  readonly dp4a: boolean;
  readonly externalMemoryFd: boolean;
  readonly externalMemoryDmaBuf: boolean;
  readonly externalSemaphoreFd: boolean;
  readonly nvxBinaryImport: boolean;
  readonly mutableDescriptorType: boolean;
  readonly shaderFloat16Int8: boolean;
}

export interface VulkanProbeResult {
  readonly available: boolean;
  readonly loaderPath: string;
  readonly error: string;
  readonly devices: readonly VulkanDeviceInfo[];
}

export interface NativeUpscalerProbeEntry {
  readonly kind: UpscalerKind;
  readonly displayName: string;
  readonly available: boolean;
  readonly reason: string;
  readonly libraryName: string;
  readonly libraryPath: string;
  readonly hardwareMatch: boolean;
  readonly jitterSign: 1 | -1;
  readonly mipBiasOffset: number;
  readonly mvScaleMode: "pixels" | "normalized";
  readonly temporal: boolean;
  readonly supportsDynamicResolution: boolean;
  readonly supportsReactiveMask: boolean;
  readonly supportsExposureTexture: boolean;
  readonly supportsAutoExposure: boolean;
  readonly supportsSharpness: boolean;
  readonly preservesAlpha: boolean;
  readonly requiresCameraParams: boolean;
  readonly hardwareDetails: string;
}

export interface UpscalerProbeReport {
  readonly platform: string;
  readonly preferredNative: Nullable<UpscalerKind>;
  readonly backends: readonly NativeUpscalerProbeEntry[];
}

export interface NativeWindowConfig {
  readonly id: string;
  readonly title?: Optional<string>;
  readonly width?: Optional<number>;
  readonly height?: Optional<number>;
  readonly decorated?: Optional<boolean>;
  readonly hidden?: Optional<boolean>;
}

export interface NativeWindowHandleInfo {
  readonly kind: "win32" | "x11" | "wayland" | "cocoa" | "null" | "unknown";
  readonly displayHandle: string;
  readonly windowHandle: string;
  readonly metalLayerHandle: string;
}

export interface NativeWindowInfo {
  readonly id: string;
  readonly windowId: number;
  readonly width: number;
  readonly height: number;
  readonly pixelWidth: number;
  readonly pixelHeight: number;
  readonly scaleFactor: number;
  readonly nativeHandle: NativeWindowHandleInfo;
}

export interface NativeWindowMetrics {
  readonly width: number;
  readonly height: number;
  readonly pixelWidth: number;
  readonly pixelHeight: number;
  readonly scaleFactor: number;
}

export interface NativeWindowState {
  readonly maximized: boolean;
  readonly minimized: boolean;
  readonly fullscreen: boolean;
  readonly focused: boolean;
}

export interface NativeWindowResize {
  readonly window: string;
  readonly width: number;
  readonly height: number;
  readonly pixelWidth: number;
  readonly pixelHeight: number;
  readonly scaleFactor: number;
}

export interface NativeDroppedFiles {
  readonly window: string;
  readonly paths: readonly string[];
}

export interface NativePollResult {
  readonly events: readonly HostInputEvent[];
  readonly resized: readonly NativeWindowResize[];
  readonly droppedFiles: readonly NativeDroppedFiles[];
  readonly closeRequested: readonly string[];
}

export interface NativeUpscalerVulkanDeviceHandles {
  readonly instance: string;
  readonly physicalDevice: string;
  readonly device: string;
  readonly queue: string;
  readonly queueFamilyIndex: number;
  readonly getInstanceProcAddr: string;
  readonly getDeviceProcAddr: string;
}

export interface NativeUpscalerVulkanImageHandles {
  readonly colorImage: string;
  readonly colorView: string;
  readonly depthImage?: Optional<string>;
  readonly depthView?: Optional<string>;
  readonly motionImage?: Optional<string>;
  readonly motionView?: Optional<string>;
  readonly reactiveImage?: Optional<string>;
  readonly reactiveView?: Optional<string>;
  readonly outputImage: string;
  readonly outputView: string;
}

export interface NativeUpscalerContextConfig {
  readonly kind: UpscalerKind;
  readonly renderWidth: number;
  readonly renderHeight: number;
  readonly displayWidth: number;
  readonly displayHeight: number;
  readonly quality: UpscaleQuality;
  readonly hdr: boolean;
  readonly depthInverted: boolean;
  /** Shared Vulkan device/queue handles borrowed from wgpu-native for zero-copy compute interop. */
  readonly vulkan?: Optional<NativeUpscalerVulkanDeviceHandles>;
}

export interface NativeUpscalerEvaluateParams {
  readonly renderWidth: number;
  readonly renderHeight: number;
  readonly displayWidth: number;
  readonly displayHeight: number;
  readonly jitterX: number;
  readonly jitterY: number;
  readonly motionScaleX: number;
  readonly motionScaleY: number;
  readonly deltaTimeMs: number;
  readonly preExposure: number;
  readonly exposureScale: number;
  readonly resetHistory: boolean;
  readonly cameraNear: number;
  readonly cameraFar: number;
  readonly cameraFovY: number;
  readonly sharpness: number;
  /** Shared Vulkan image/view handles borrowed from wgpu-native for zero-copy dispatch. */
  readonly vulkan?: Optional<NativeUpscalerVulkanImageHandles>;
}

export interface NativeUpscalerEvaluateResult {
  readonly ok: boolean;
  readonly executed: boolean;
  readonly reason: string;
}

export interface DesktopNativeAddon {
  getVersion(): NativeAddonVersion;
  probeVulkan(): VulkanProbeResult;
  probeUpscalers(): UpscalerProbeReport;
  createWindow(config: NativeWindowConfig): NativeWindowInfo;
  destroyWindow(windowId: string): boolean;
  getWindowMetrics(windowId: string): NativeWindowMetrics;
  setWindowSize(windowId: string, width: number, height: number): boolean;
  minimizeWindow(windowId: string): boolean;
  toggleMaximizeWindow(windowId: string): boolean;
  /** Restores a minimized or maximized window to its normal size. */
  restoreWindow(windowId: string): boolean;
  /** Shows the window full screen on its monitor, or windowed where it was. */
  setWindowFullscreen(windowId: string, fullscreen: boolean): boolean;
  getWindowState(windowId: string): NativeWindowState;
  startWindowDrag(
    windowId: string,
    mode: "move" | NonNullable<InspectionMethods["host.window_control"]["params"]["edge"]>,
  ): boolean;
  getClipboardText(windowId: string): string;
  setClipboardText(windowId: string, text: string): boolean;
  pollEvents(): NativePollResult;
  setImeState(windowId: string, state: Nullable<HostImeState>): boolean;
  setCursor(windowId: string, cursor: string): boolean;
  setPointerLock(windowId: string, locked: boolean): boolean;
  createUpscalerContext(config: NativeUpscalerContextConfig): number;
  evaluateUpscaler(
    contextId: number,
    params: NativeUpscalerEvaluateParams,
  ): NativeUpscalerEvaluateResult;
  destroyUpscalerContext(contextId: number): boolean;
  audioCreate?(headlessNull: boolean): bigint;
  audioDestroy?(handle: bigint): void;
  audioGetState?(handle: bigint): number;
  audioGetSampleRate?(handle: bigint): number;
  audioLoadClip?(handle: bigint, clipId: number, data: Uint8Array): boolean;
  audioUnloadClip?(handle: bigint, clipId: number): void;
  audioPlayVoice?(
    handle: bigint,
    voiceId: number,
    clipId: number,
    gain: number,
    pitch: number,
    loop: boolean,
    offsetSeconds: number,
    spatial: boolean,
    posX: number,
    posY: number,
    posZ: number,
    refDistance: number,
    maxDistance: number,
    rolloff: number,
  ): boolean;
  audioUpdateVoice?(
    handle: bigint,
    voiceId: number,
    gain: number,
    pitch: number,
    loop: boolean,
    spatial: boolean,
    posX: number,
    posY: number,
    posZ: number,
    refDistance: number,
    maxDistance: number,
    rolloff: number,
  ): void;
  audioStopVoice?(handle: bigint, voiceId: number): void;
  audioSetListener?(
    handle: bigint,
    px: number,
    py: number,
    pz: number,
    fx: number,
    fy: number,
    fz: number,
    ux: number,
    uy: number,
    uz: number,
    gain: number,
  ): void;
  pollGamepads?(
    outIds: Int32Array,
    outButtons: Uint32Array,
    outAxes: Float32Array,
    maxSlots: number,
  ): number;
}

const libFileName =
  process.platform === "win32" ? `icicle_desktop.${suffix}` : `libicicle_desktop.${suffix}`;

const packageRoot = resolve(fileURLToPath(new URL("../", import.meta.url)));

export const defaultNativeAddonPath: string = resolve(
  join(packageRoot, "native/build", libFileName),
);

/** Resolves the desktop native shared library for repo, multi-config MSVC, portable bundle, or compiled runs. */
export function resolveNativeAddonPath(
  options: {
    readonly override?: Optional<string>;
    readonly repoPath?: string;
    readonly execPath?: string;
    readonly libName?: string;
    readonly exists?: (path: string) => boolean;
  } = {},
): string {
  const {
    override = process.env.ICICLE_DESKTOP_ADDON,
    repoPath = defaultNativeAddonPath,
    execPath = process.execPath,
    libName = libFileName,
    exists = existsSync,
  } = options;
  if (override) return resolve(override);
  const direct = resolve(repoPath);
  if (exists(direct)) return direct;
  const release = resolve(join(dirname(direct), "Release", basename(direct)));
  if (exists(release)) return release;
  const sibling = resolve(join(dirname(execPath), libName));
  if (exists(sibling)) return sibling;
  return direct;
}

/** Built native desktop addon library and third-party license notices owned by `@icicle-engine/host-desktop`. */
export interface DesktopNativeArtifacts {
  readonly library: Optional<{ readonly name: string; readonly path: string }>;
  readonly licenses: readonly { readonly name: string; readonly path: string }[];
  readonly missing: readonly string[];
}

/** Locates `icicle_desktop` and its bundled third-party license files for desktop packaging. */
export function desktopNativeArtifacts(
  options: {
    readonly repoPath?: string;
    readonly licenseDir?: string;
    readonly execPath?: string;
    readonly libName?: string;
    readonly exists?: (path: string) => boolean;
    readonly listDir?: (dir: string) => readonly string[];
  } = {},
): DesktopNativeArtifacts {
  const {
    repoPath = defaultNativeAddonPath,
    licenseDir = join(packageRoot, "LICENSES"),
    execPath = process.execPath,
    libName = libFileName,
    exists = existsSync,
    listDir = (dir: string) => (exists(dir) ? readdirSync(dir) : []),
  } = options;
  const candidate = resolveNativeAddonPath({ repoPath, execPath, libName, exists });
  const library = exists(candidate) ? { name: libName, path: candidate } : undefined;
  const licenses = [...listDir(licenseDir)]
    .sort()
    .map((name) => ({ name, path: resolve(join(licenseDir, name)) }));
  return {
    library,
    licenses,
    missing: library ? [] : [libName],
  };
}

const encoder = new TextEncoder();
const cstr = (s: string): Uint8Array => encoder.encode(`${s}\0`);
const readCString = (p: Pointer | bigint | null): string =>
  p ? new CString(Number(p) as Pointer).toString() : "";

function isPlainObject(v: unknown): v is Record<string, unknown> {
  return typeof v === "object" && v !== null && !Array.isArray(v);
}

function assertNonNegativeUint32(val: unknown, name: string): number {
  if (val === undefined) return 0;
  if (typeof val !== "number" || !Number.isFinite(val) || val < 0 || val > 0xffffffff) {
    throw new RangeError(`${name} must be a non-negative 32-bit integer`);
  }
  return Math.trunc(val);
}

function assertNonNegativeHandle(val: unknown, name: string): bigint {
  if (typeof val !== "number") {
    throw new TypeError(`${name} must be a number`);
  }
  if (!Number.isFinite(val) || !Number.isInteger(val) || val < 0) {
    throw new RangeError(`${name} must be a non-negative integer`);
  }
  return BigInt(val);
}

function parseHexU64(s: Optional<string>): bigint {
  if (!s) return 0n;
  try {
    return BigInt(s);
  } catch {
    return 0n;
  }
}

const loadedAddons = new Map<string, DesktopNativeAddon>();

/** Loads the compiled desktop FFI shared library (`ICICLE_DESKTOP_ADDON` if set), caching per path. */
export function loadDesktopNativeAddon(): DesktopNativeAddon {
  const addonPath = resolveNativeAddonPath();
  const cached = loadedAddons.get(addonPath);
  if (cached) return cached;
  if (!existsSync(addonPath)) {
    throw new IcicleError(
      "icicle.gpu",
      `Desktop native library not found at "${addonPath}". Run "bun packages/host-desktop/scripts/build-native.ts" to build it.`,
    );
  }
  try {
    const lib = dlopen(addonPath, {
      icicle_desktop_set_env: { args: [FFIType.ptr, FFIType.ptr], returns: FFIType.void },
      icicle_desktop_last_error: { args: [], returns: FFIType.ptr },
      icicle_desktop_last_reason: { args: [], returns: FFIType.ptr },
      icicle_desktop_get_version: { args: [], returns: FFIType.ptr },
      icicle_desktop_probe_vulkan: { args: [], returns: FFIType.ptr },
      icicle_desktop_probe_upscalers: { args: [], returns: FFIType.ptr },
      icicle_desktop_create_window: {
        args: [FFIType.ptr, FFIType.ptr, FFIType.i32, FFIType.i32, FFIType.i32, FFIType.i32],
        returns: FFIType.ptr,
      },
      icicle_desktop_destroy_window: { args: [FFIType.ptr], returns: FFIType.i32 },
      icicle_desktop_get_window_metrics: { args: [FFIType.ptr], returns: FFIType.ptr },
      icicle_desktop_set_window_size: {
        args: [FFIType.ptr, FFIType.i32, FFIType.i32],
        returns: FFIType.i32,
      },
      icicle_desktop_minimize_window: { args: [FFIType.ptr], returns: FFIType.i32 },
      icicle_desktop_toggle_maximize_window: { args: [FFIType.ptr], returns: FFIType.i32 },
      icicle_desktop_restore_window: { args: [FFIType.ptr], returns: FFIType.i32 },
      icicle_desktop_set_window_fullscreen: {
        args: [FFIType.ptr, FFIType.i32],
        returns: FFIType.i32,
      },
      icicle_desktop_get_window_state: { args: [FFIType.ptr], returns: FFIType.ptr },
      icicle_desktop_start_window_drag: {
        args: [FFIType.ptr, FFIType.ptr],
        returns: FFIType.i32,
      },
      icicle_desktop_get_clipboard_text: { args: [FFIType.ptr], returns: FFIType.ptr },
      icicle_desktop_set_clipboard_text: {
        args: [FFIType.ptr, FFIType.ptr],
        returns: FFIType.i32,
      },
      icicle_desktop_poll_events: { args: [], returns: FFIType.ptr },
      icicle_desktop_set_ime_state: {
        args: [
          FFIType.ptr,
          FFIType.i32,
          FFIType.i32,
          FFIType.i32,
          FFIType.i32,
          FFIType.i32,
          FFIType.i32,
        ],
        returns: FFIType.i32,
      },
      icicle_desktop_set_cursor: { args: [FFIType.ptr, FFIType.ptr], returns: FFIType.i32 },
      icicle_desktop_set_pointer_lock: {
        args: [FFIType.ptr, FFIType.i32],
        returns: FFIType.i32,
      },
      icicle_desktop_create_upscaler_context: {
        args: [
          FFIType.ptr,
          FFIType.u32,
          FFIType.u32,
          FFIType.u32,
          FFIType.u32,
          FFIType.ptr,
          FFIType.i32,
          FFIType.i32,
          FFIType.u64,
          FFIType.u64,
          FFIType.u64,
          FFIType.u64,
          FFIType.u32,
          FFIType.u64,
          FFIType.u64,
        ],
        returns: FFIType.u64,
      },
      icicle_desktop_evaluate_upscaler: {
        args: [
          FFIType.u64,
          FFIType.u32,
          FFIType.u32,
          FFIType.u32,
          FFIType.u32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.i32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.u64,
          FFIType.u64,
          FFIType.u64,
          FFIType.u64,
          FFIType.u64,
          FFIType.u64,
          FFIType.u64,
          FFIType.u64,
          FFIType.u64,
          FFIType.u64,
        ],
        returns: FFIType.i32,
      },
      icicle_desktop_destroy_upscaler_context: { args: [FFIType.u64], returns: FFIType.i32 },
      icicle_desktop_audio_create: { args: [FFIType.i32], returns: FFIType.u64 },
      icicle_desktop_audio_destroy: { args: [FFIType.u64], returns: FFIType.void },
      icicle_desktop_audio_get_state: { args: [FFIType.u64], returns: FFIType.i32 },
      icicle_desktop_audio_get_sample_rate: { args: [FFIType.u64], returns: FFIType.u32 },
      icicle_desktop_audio_load_clip: {
        args: [FFIType.u64, FFIType.u32, FFIType.ptr, FFIType.u32],
        returns: FFIType.i32,
      },
      icicle_desktop_audio_unload_clip: {
        args: [FFIType.u64, FFIType.u32],
        returns: FFIType.void,
      },
      icicle_desktop_audio_play_voice: {
        args: [
          FFIType.u64,
          FFIType.u32,
          FFIType.u32,
          FFIType.f32,
          FFIType.f32,
          FFIType.i32,
          FFIType.f32,
          FFIType.i32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
        ],
        returns: FFIType.i32,
      },
      icicle_desktop_audio_update_voice: {
        args: [
          FFIType.u64,
          FFIType.u32,
          FFIType.f32,
          FFIType.f32,
          FFIType.i32,
          FFIType.i32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
        ],
        returns: FFIType.void,
      },
      icicle_desktop_audio_stop_voice: {
        args: [FFIType.u64, FFIType.u32],
        returns: FFIType.void,
      },
      icicle_desktop_audio_set_listener: {
        args: [
          FFIType.u64,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
          FFIType.f32,
        ],
        returns: FFIType.void,
      },
      icicle_desktop_poll_gamepads: {
        args: [FFIType.ptr, FFIType.ptr, FFIType.ptr, FFIType.u32],
        returns: FFIType.u32,
      },
    });

    const s = lib.symbols;
    const lastError = () => readCString(s.icicle_desktop_last_error());
    const lastReason = () => readCString(s.icicle_desktop_last_reason());
    const upscalerEnvKeys = [
      "ICICLE_FSR3_SO",
      "ICICLE_FSR3_DLL",
      "ICICLE_FSR3_SHA256",
      "ICICLE_FSR4_SO",
      "ICICLE_FSR4_DLL",
      "ICICLE_FSR4_SHA256",
      "ICICLE_XESS_DLL",
      "ICICLE_DLSS_SO",
      "ICICLE_DLSS_DLL",
      "ICICLE_DIRECTSR_DLL",
    ] as const;
    const syncUpscalerEnv = () => {
      for (const key of upscalerEnvKeys) {
        const val = process.env[key];
        const kBuf = cstr(key);
        if (val === undefined) {
          s.icicle_desktop_set_env(ptr(kBuf), null);
        } else {
          const vBuf = cstr(val);
          s.icicle_desktop_set_env(ptr(kBuf), ptr(vBuf));
        }
      }
    };

    const addon: DesktopNativeAddon = {
      getVersion() {
        return JSON.parse(readCString(s.icicle_desktop_get_version())) as NativeAddonVersion;
      },
      probeVulkan() {
        return JSON.parse(readCString(s.icicle_desktop_probe_vulkan())) as VulkanProbeResult;
      },
      probeUpscalers() {
        syncUpscalerEnv();
        return JSON.parse(readCString(s.icicle_desktop_probe_upscalers())) as UpscalerProbeReport;
      },
      createWindow(config) {
        const idBuf = cstr(config?.id ?? "main");
        const titleBuf = cstr(config?.title ?? "Icicle Desktop");
        const p = s.icicle_desktop_create_window(
          ptr(idBuf),
          ptr(titleBuf),
          config?.width ?? 1280,
          config?.height ?? 720,
          config?.decorated === false ? 0 : 1,
          config?.hidden ? 1 : 0,
        );
        if (!p) throw new Error(lastError() || "createWindow failed");
        return JSON.parse(readCString(p)) as NativeWindowInfo;
      },
      destroyWindow(windowId) {
        const idBuf = cstr(windowId ?? "main");
        return s.icicle_desktop_destroy_window(ptr(idBuf)) !== 0;
      },
      getWindowMetrics(windowId) {
        const idBuf = cstr(windowId ?? "main");
        const p = s.icicle_desktop_get_window_metrics(ptr(idBuf));
        if (!p) throw new Error(lastError() || "getWindowMetrics failed");
        return JSON.parse(readCString(p)) as NativeWindowMetrics;
      },
      setWindowSize(windowId, width, height) {
        const idBuf = cstr(windowId ?? "main");
        return s.icicle_desktop_set_window_size(ptr(idBuf), width | 0, height | 0) !== 0;
      },
      minimizeWindow(windowId) {
        const idBuf = cstr(windowId ?? "main");
        return s.icicle_desktop_minimize_window(ptr(idBuf)) !== 0;
      },
      toggleMaximizeWindow(windowId) {
        const idBuf = cstr(windowId ?? "main");
        return s.icicle_desktop_toggle_maximize_window(ptr(idBuf)) !== 0;
      },
      restoreWindow(windowId) {
        const idBuf = cstr(windowId ?? "main");
        return s.icicle_desktop_restore_window(ptr(idBuf)) !== 0;
      },
      setWindowFullscreen(windowId, fullscreen) {
        const idBuf = cstr(windowId ?? "main");
        return s.icicle_desktop_set_window_fullscreen(ptr(idBuf), fullscreen ? 1 : 0) !== 0;
      },
      getWindowState(windowId) {
        const idBuf = cstr(windowId ?? "main");
        const p = s.icicle_desktop_get_window_state(ptr(idBuf));
        if (!p) throw new Error(lastError() || "getWindowState failed");
        return JSON.parse(readCString(p)) as NativeWindowState;
      },
      startWindowDrag(windowId, mode) {
        const idBuf = cstr(windowId ?? "main");
        const modeBuf = cstr(mode ?? "move");
        return s.icicle_desktop_start_window_drag(ptr(idBuf), ptr(modeBuf)) !== 0;
      },
      getClipboardText(windowId) {
        const idBuf = cstr(windowId ?? "main");
        return readCString(s.icicle_desktop_get_clipboard_text(ptr(idBuf)));
      },
      setClipboardText(windowId, text) {
        const idBuf = cstr(windowId ?? "main");
        const textBuf = cstr(text ?? "");
        return s.icicle_desktop_set_clipboard_text(ptr(idBuf), ptr(textBuf)) !== 0;
      },
      pollEvents() {
        return JSON.parse(readCString(s.icicle_desktop_poll_events())) as NativePollResult;
      },
      setImeState(windowId, state) {
        const idBuf = cstr(windowId ?? "main");
        if (!state) {
          return s.icicle_desktop_set_ime_state(ptr(idBuf), 0, 0, 0, 0, 0, 0) !== 0;
        }
        const [x = 0, y = 0, w = 0, h = 0] = state.rect ?? [];
        const cursor = state.selection?.[1] ?? 0;
        return (
          s.icicle_desktop_set_ime_state(
            ptr(idBuf),
            1,
            Math.trunc(x),
            Math.trunc(y),
            Math.trunc(w),
            Math.trunc(h),
            Math.trunc(cursor),
          ) !== 0
        );
      },
      setCursor(windowId, cursor) {
        const idBuf = cstr(windowId ?? "main");
        const curBuf = cstr(cursor ?? "default");
        return s.icicle_desktop_set_cursor(ptr(idBuf), ptr(curBuf)) !== 0;
      },
      setPointerLock(windowId, locked) {
        const idBuf = cstr(windowId ?? "main");
        return s.icicle_desktop_set_pointer_lock(ptr(idBuf), locked ? 1 : 0) !== 0;
      },
      createUpscalerContext(config) {
        if (!isPlainObject(config)) {
          throw new TypeError("createUpscalerContext requires a config object");
        }
        const rw = assertNonNegativeUint32(config.renderWidth, "renderWidth");
        const rh = assertNonNegativeUint32(config.renderHeight, "renderHeight");
        const dw = assertNonNegativeUint32(config.displayWidth, "displayWidth");
        const dh = assertNonNegativeUint32(config.displayHeight, "displayHeight");
        const vk = config.vulkan;
        if (vk !== undefined && vk !== null && !isPlainObject(vk)) {
          throw new TypeError("vulkan handles must be an object");
        }
        const qfi = vk ? assertNonNegativeUint32(vk.queueFamilyIndex, "queueFamilyIndex") : 0;
        const kindBuf = cstr(typeof config.kind === "string" ? config.kind : "");
        const qualBuf = cstr(typeof config.quality === "string" ? config.quality : "quality");
        syncUpscalerEnv();
        const id = s.icicle_desktop_create_upscaler_context(
          ptr(kindBuf),
          rw,
          rh,
          dw,
          dh,
          ptr(qualBuf),
          config.hdr === false ? 0 : 1,
          config.depthInverted === false ? 0 : 1,
          parseHexU64(vk?.instance),
          parseHexU64(vk?.physicalDevice),
          parseHexU64(vk?.device),
          parseHexU64(vk?.queue),
          qfi,
          parseHexU64(vk?.getInstanceProcAddr),
          parseHexU64(vk?.getDeviceProcAddr),
        );
        if (id === 0n) {
          throw new Error(lastError() || "createUpscalerContext failed");
        }
        return Number(id);
      },
      evaluateUpscaler(contextId, params) {
        if (!isPlainObject(params)) {
          throw new TypeError("evaluateUpscaler requires (contextId, params)");
        }
        const id = assertNonNegativeHandle(contextId, "evaluateUpscaler contextId");
        const rw = assertNonNegativeUint32(params.renderWidth, "renderWidth");
        const rh = assertNonNegativeUint32(params.renderHeight, "renderHeight");
        const dw = assertNonNegativeUint32(params.displayWidth, "displayWidth");
        const dh = assertNonNegativeUint32(params.displayHeight, "displayHeight");
        const vk = params.vulkan;
        if (vk !== undefined && vk !== null && !isPlainObject(vk)) {
          throw new TypeError("vulkan image handles must be an object");
        }
        const status = s.icicle_desktop_evaluate_upscaler(
          id,
          rw,
          rh,
          dw,
          dh,
          params.jitterX ?? 0,
          params.jitterY ?? 0,
          params.motionScaleX ?? 1,
          params.motionScaleY ?? 1,
          params.deltaTimeMs ?? 16.6667,
          params.preExposure ?? 1,
          params.exposureScale ?? 1,
          params.resetHistory ? 1 : 0,
          params.cameraNear ?? 0.1,
          params.cameraFar ?? 1000,
          params.cameraFovY ?? 0.785398,
          params.sharpness ?? 0,
          parseHexU64(vk?.colorImage),
          parseHexU64(vk?.colorView),
          parseHexU64(vk?.depthImage),
          parseHexU64(vk?.depthView),
          parseHexU64(vk?.motionImage),
          parseHexU64(vk?.motionView),
          parseHexU64(vk?.reactiveImage),
          parseHexU64(vk?.reactiveView),
          parseHexU64(vk?.outputImage),
          parseHexU64(vk?.outputView),
        );
        return {
          ok: status >= 0,
          executed: status === 1,
          reason: lastReason(),
        };
      },
      destroyUpscalerContext(contextId) {
        const id = assertNonNegativeHandle(contextId, "destroyUpscalerContext contextId");
        return s.icicle_desktop_destroy_upscaler_context(id) !== 0;
      },
      audioCreate(headlessNull) {
        return s.icicle_desktop_audio_create(headlessNull ? 1 : 0);
      },
      audioDestroy(handle) {
        s.icicle_desktop_audio_destroy(handle);
      },
      audioGetState(handle) {
        return s.icicle_desktop_audio_get_state(handle);
      },
      audioGetSampleRate(handle) {
        return s.icicle_desktop_audio_get_sample_rate(handle);
      },
      audioLoadClip(handle, clipId, data) {
        if (data.byteLength === 0) return false;
        return (
          s.icicle_desktop_audio_load_clip(
            handle,
            clipId >>> 0,
            ptr(data),
            data.byteLength >>> 0,
          ) !== 0
        );
      },
      audioUnloadClip(handle, clipId) {
        s.icicle_desktop_audio_unload_clip(handle, clipId >>> 0);
      },
      audioPlayVoice(
        handle,
        voiceId,
        clipId,
        gain,
        pitch,
        loop,
        offsetSeconds,
        spatial,
        posX,
        posY,
        posZ,
        refDistance,
        maxDistance,
        rolloff,
      ) {
        return (
          s.icicle_desktop_audio_play_voice(
            handle,
            voiceId >>> 0,
            clipId >>> 0,
            gain,
            pitch,
            loop ? 1 : 0,
            offsetSeconds,
            spatial ? 1 : 0,
            posX,
            posY,
            posZ,
            refDistance,
            maxDistance,
            rolloff,
          ) !== 0
        );
      },
      audioUpdateVoice(
        handle,
        voiceId,
        gain,
        pitch,
        loop,
        spatial,
        posX,
        posY,
        posZ,
        refDistance,
        maxDistance,
        rolloff,
      ) {
        s.icicle_desktop_audio_update_voice(
          handle,
          voiceId >>> 0,
          gain,
          pitch,
          loop ? 1 : 0,
          spatial ? 1 : 0,
          posX,
          posY,
          posZ,
          refDistance,
          maxDistance,
          rolloff,
        );
      },
      audioStopVoice(handle, voiceId) {
        s.icicle_desktop_audio_stop_voice(handle, voiceId >>> 0);
      },
      audioSetListener(handle, px, py, pz, fx, fy, fz, ux, uy, uz, gain) {
        s.icicle_desktop_audio_set_listener(handle, px, py, pz, fx, fy, fz, ux, uy, uz, gain);
      },
      pollGamepads(outIds, outButtons, outAxes, maxSlots) {
        return s.icicle_desktop_poll_gamepads(
          ptr(outIds),
          ptr(outButtons),
          ptr(outAxes),
          maxSlots >>> 0,
        );
      },
    };

    loadedAddons.set(addonPath, addon);
    return addon;
  } catch (e) {
    throw new IcicleError(
      "icicle.gpu",
      `Desktop native library failed to load from "${addonPath}": ${(e as Error).message}`,
    );
  }
}
