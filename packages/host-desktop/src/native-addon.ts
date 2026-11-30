import { existsSync } from "node:fs";
import { createRequire } from "node:module";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";
import {
  type HostImeState,
  type HostInputEvent,
  type HostWindowResizeEdge,
  IcicleError,
  type Nullable,
  type Optional,
  type UpscaleQuality,
  type UpscalerKind,
} from "@icicle-engine/core";

export interface NativeAddonVersion {
  readonly addonVersion: string;
  readonly napiVersion: number;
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

export interface NativeWindowOptions {
  readonly id?: Optional<string>;
  readonly title?: Optional<string>;
  readonly width?: Optional<number>;
  readonly height?: Optional<number>;
  readonly resizable?: Optional<boolean>;
  readonly decorated?: Optional<boolean>;
  readonly highDpi?: Optional<boolean>;
  readonly hidden?: Optional<boolean>;
  readonly vulkan?: Optional<boolean>;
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
  readonly droppedFiles?: Optional<readonly NativeDroppedFiles[]>;
  readonly closeRequested: readonly string[];
  readonly quit: boolean;
}

export interface NativePresentInfo {
  readonly width: number;
  readonly height: number;
  readonly frameIndex: number;
  /** Optional RGBA8/BGRA8 pixel buffer copied from the WebGPU presentation texture. */
  readonly pixels?: Optional<Uint8Array>;
  /** Row stride in bytes (must be >= width * 4 when `pixels` is supplied). */
  readonly bytesPerRow?: Optional<number>;
  /** WebGPU texture format (`rgba8unorm`, `bgra8unorm`, etc.). */
  readonly format?: Optional<string>;
}

export interface NativePresentResult {
  readonly presented: boolean;
  readonly frameCount: number;
  readonly uploadedPixels?: Optional<boolean>;
  readonly uploadedFrames?: Optional<number>;
  readonly rendererName?: Optional<string>;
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
  /** Optional RGBA32F render-resolution input pixels for native compute dispatch. */
  readonly colorData?: Optional<Float32Array>;
  /** Optional RGBA32F display-resolution output buffer filled by native compute dispatch. */
  readonly outputData?: Optional<Float32Array>;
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
  createWindow(options?: NativeWindowOptions): NativeWindowInfo;
  destroyWindow(windowId: string): boolean;
  getWindowMetrics(windowId: string): NativeWindowMetrics;
  setWindowTitle?(windowId: string, title: string): boolean;
  setWindowSize?(windowId: string, width: number, height: number): boolean;
  focusWindow?(windowId: string): boolean;
  minimizeWindow?(windowId: string): boolean;
  toggleMaximizeWindow?(windowId: string): boolean;
  isWindowMaximized?(windowId: string): boolean;
  /** Restores a minimized or maximized window to its normal size. */
  restoreWindow?(windowId: string): boolean;
  /** Undefined for an unknown window id. */
  getWindowState?(windowId: string): Optional<NativeWindowState>;
  closeWindow?(windowId: string): boolean;
  startWindowDrag?(windowId: string, mode: "move" | HostWindowResizeEdge): boolean;
  getClipboardText?(windowId: string): string;
  setClipboardText?(windowId: string, text: string): boolean;
  pollEvents(): NativePollResult;
  setImeState(windowId: string, state: Nullable<HostImeState>): boolean;
  setCursor(windowId: string, cursor: string): boolean;
  setPointerLock?(windowId: string, locked: boolean): boolean;
  presentFrame(windowId: string, info: NativePresentInfo): NativePresentResult;
  createUpscalerContext(config: NativeUpscalerContextConfig): number;
  evaluateUpscaler(
    contextId: number,
    params: NativeUpscalerEvaluateParams,
  ): NativeUpscalerEvaluateResult;
  destroyUpscalerContext(contextId: number): boolean;
}

const require = createRequire(import.meta.url);

export const defaultNativeAddonPath: string = resolve(
  fileURLToPath(new URL("../native/build/icicle-desktop.node", import.meta.url)),
);

const loadedAddons = new Map<string, DesktopNativeAddon>();

/** Resolves the path of the compiled native desktop addon binary. */
export function resolveDesktopNativeAddonPath(customPath?: string): string {
  if (customPath) return resolve(customPath);
  const fromEnv = process.env.ICICLE_DESKTOP_ADDON;
  if (fromEnv) return resolve(fromEnv);
  return defaultNativeAddonPath;
}

/** Loads the compiled `icicle-desktop.node` N-API addon, caching per resolved path. */
export function loadDesktopNativeAddon(customPath?: string): DesktopNativeAddon {
  const addonPath = resolveDesktopNativeAddonPath(customPath);
  const cached = loadedAddons.get(addonPath);
  if (cached) return cached;
  if (!existsSync(addonPath)) {
    throw new IcicleError(
      "icicle.gpu",
      `Desktop native addon not found at "${addonPath}". Run "node packages/host-desktop/scripts/build-native.ts" to build it.`,
    );
  }
  try {
    const addon = require(addonPath) as DesktopNativeAddon;
    loadedAddons.set(addonPath, addon);
    return addon;
  } catch (e) {
    throw new IcicleError(
      "icicle.gpu",
      `Desktop native addon failed to load from "${addonPath}": ${(e as Error).message}`,
    );
  }
}

/** Attempts to load the desktop native addon, returning undefined if not yet built or unsupported. */
export function tryLoadDesktopNativeAddon(customPath?: string): Optional<DesktopNativeAddon> {
  try {
    return loadDesktopNativeAddon(customPath);
  } catch {
    return undefined;
  }
}
