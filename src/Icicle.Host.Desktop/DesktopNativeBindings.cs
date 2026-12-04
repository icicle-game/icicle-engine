using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Native;

namespace Icicle.Host.Desktop;

/// <summary>Version and runtime metadata returned by <c>icicle_desktop_get_version</c>.</summary>
public sealed record DesktopAddonVersion(
    string AddonVersion,
    int FfiAbiVersion,
    string Platform,
    string Arch,
    bool GlfwLoaded,
    string GlfwVersion,
    string GlfwPlatform,
    string TextLocale);

public sealed record CooperativeMatrixConfig(
    int M,
    int N,
    int K,
    string AType,
    string BType,
    string CType,
    string ResultType,
    string Scope);

public sealed record VulkanDeviceProbe(
    int Index,
    uint VendorId,
    uint DeviceId,
    string DeviceName,
    string DeviceType,
    string ApiVersion,
    uint ApiVersionRaw,
    string DriverName,
    string DriverInfo,
    int ExtensionCount,
    bool CooperativeMatrix,
    IReadOnlyList<CooperativeMatrixConfig> CooperativeMatrixConfigs,
    bool Dp4a,
    bool ExternalMemoryFd,
    bool ExternalMemoryDmaBuf,
    bool ExternalSemaphoreFd,
    bool NvxBinaryImport,
    bool MutableDescriptorType,
    bool ShaderFloat16Int8);

public sealed record VulkanProbeResult(
    bool Available,
    string LoaderPath,
    string Error,
    IReadOnlyList<VulkanDeviceProbe> Devices);

public sealed record NativeUpscalerProbeEntry(
    UpscaleKind Kind,
    string KindName,
    string DisplayName,
    bool Available,
    string Reason,
    string LibraryName,
    string LibraryPath,
    bool HardwareMatch,
    int JitterSign,
    double MipBiasOffset,
    string MvScaleMode,
    bool Temporal,
    bool SupportsDynamicResolution,
    bool SupportsReactiveMask,
    bool SupportsExposureTexture,
    bool SupportsAutoExposure,
    bool SupportsSharpness,
    bool PreservesAlpha,
    bool RequiresCameraParams,
    string HardwareDetails);

public sealed record UpscalerProbeReport(
    string Platform,
    UpscaleKind? PreferredNative,
    IReadOnlyList<NativeUpscalerProbeEntry> Backends);

public sealed record NativeWindowHandleInfo(
    string Kind,
    string DisplayHandle,
    string WindowHandle,
    string MetalLayerHandle);

public sealed record CreatedWindowInfo(
    string Id,
    ulong WindowId,
    int Width,
    int Height,
    int PixelWidth,
    int PixelHeight,
    double ScaleFactor,
    NativeWindowHandleInfo NativeHandle);

public sealed record WindowMetricsInfo(
    int Width,
    int Height,
    int PixelWidth,
    int PixelHeight,
    double ScaleFactor);

public sealed record NativeWindowFlags(
    bool Maximized,
    bool Minimized,
    bool Fullscreen,
    bool Focused);

public sealed record WindowResizedEvent(
    string Window,
    int Width,
    int Height,
    int PixelWidth,
    int PixelHeight,
    double ScaleFactor);

public sealed record WindowDroppedFilesEvent(
    string Window,
    IReadOnlyList<string> Paths);

public sealed record PollEventsResult(
    IReadOnlyList<HostInputEvent> Events,
    IReadOnlyList<WindowResizedEvent> Resized,
    IReadOnlyList<WindowDroppedFilesEvent> DroppedFiles,
    IReadOnlyList<string> CloseRequested);

public sealed record UpscalerContextCreateRequest(
    string Kind,
    uint RenderWidth,
    uint RenderHeight,
    uint DisplayWidth,
    uint DisplayHeight,
    string Quality,
    bool Hdr,
    bool DepthInverted,
    NativeVulkanHandles? Vulkan = null);

public sealed record UpscalerEvaluateVulkanHandles(
    ulong ColorImage,
    ulong ColorView,
    ulong OutputImage,
    ulong OutputView,
    ulong DepthImage = 0,
    ulong DepthView = 0,
    ulong MotionImage = 0,
    ulong MotionView = 0,
    ulong ReactiveImage = 0,
    ulong ReactiveView = 0);

public sealed record UpscalerEvaluateRequest(
    uint RenderWidth,
    uint RenderHeight,
    uint DisplayWidth,
    uint DisplayHeight,
    float JitterX,
    float JitterY,
    float MotionScaleX,
    float MotionScaleY,
    float DeltaTimeMs,
    float PreExposure,
    float ExposureScale,
    bool ResetHistory,
    float CameraNear,
    float CameraFar,
    float CameraFovY,
    float Sharpness,
    UpscalerEvaluateVulkanHandles? Vulkan = null);

public sealed record UpscalerEvaluateResult(bool Ok, bool Executed, string Reason);

/// <summary>High-level interface wrapping the 36 <c>icicle_desktop_*</c> native addon exports.</summary>
public interface IDesktopNativeAddon
{
    void SetEnv(string name, string? value);
    void SyncUpscalerEnv(IReadOnlyDictionary<string, string?>? env = null);
    string LastError();
    string LastReason();
    DesktopAddonVersion GetVersion();
    VulkanProbeResult ProbeVulkan();
    UpscalerProbeReport ProbeUpscalers();

    CreatedWindowInfo CreateWindow(string id, string title, int width, int height, bool decorated, bool hidden);
    bool DestroyWindow(string windowId);
    WindowMetricsInfo GetWindowMetrics(string windowId);
    bool SetWindowSize(string windowId, int width, int height);
    bool MinimizeWindow(string windowId);
    bool ToggleMaximizeWindow(string windowId);
    bool RestoreWindow(string windowId);
    bool SetWindowFullscreen(string windowId, bool fullscreen);
    NativeWindowFlags GetWindowState(string windowId);
    bool StartWindowDrag(string windowId, string mode);
    string GetClipboardText(string windowId);
    bool SetClipboardText(string windowId, string text);
    PollEventsResult PollEvents();
    bool SetImeState(string windowId, HostImeState? state);
    bool SetCursor(string windowId, string cursor);
    bool SetPointerLock(string windowId, bool locked);
    uint PollGamepads(Span<int> outIds, Span<uint> outButtons, Span<float> outAxes);

    ulong CreateUpscalerContext(UpscalerContextCreateRequest request);
    UpscalerEvaluateResult EvaluateUpscaler(ulong contextId, UpscalerEvaluateRequest request);
    bool DestroyUpscalerContext(ulong contextId);

    ulong AudioCreate(bool headlessNull);
    void AudioDestroy(ulong handle);
    int AudioGetState(ulong handle);
    uint AudioGetSampleRate(ulong handle);
    bool AudioLoadClip(ulong handle, uint clipId, ReadOnlySpan<byte> data);
    void AudioUnloadClip(ulong handle, uint clipId);
    bool AudioPlayVoice(
        ulong handle,
        uint voiceId,
        uint clipId,
        float gain,
        float pitch,
        bool loop,
        float offsetSeconds,
        bool spatial,
        float posX,
        float posY,
        float posZ,
        float refDistance,
        float maxDistance,
        float rolloff);
    void AudioUpdateVoice(
        ulong handle,
        uint voiceId,
        float gain,
        float pitch,
        bool loop,
        bool spatial,
        float posX,
        float posY,
        float posZ,
        float refDistance,
        float maxDistance,
        float rolloff);
    void AudioStopVoice(ulong handle, uint voiceId);
    void AudioSetListener(
        ulong handle,
        float px, float py, float pz,
        float fx, float fy, float fz,
        float ux, float uy, float uz,
        float gain);
}

/// <summary><c>[LibraryImport]</c> bindings for all 36 <c>icicle_desktop_*</c> C ABI exports.</summary>
public static unsafe partial class DesktopNativeBindings
{
    public const string LibraryName = "icicle_desktop";
    public const string EnvVarName = "ICICLE_DESKTOP_ADDON";

    private static readonly Lock LoadGate = new();
    private static nint _loadedHandle;

    /// <summary>All 36 native C ABI symbol names exported by <c>libicicle_desktop</c>.</summary>
    public static IReadOnlyList<string> ExportedSymbols { get; } =
    [
        // General / Probe (6)
        "icicle_desktop_set_env",
        "icicle_desktop_last_error",
        "icicle_desktop_last_reason",
        "icicle_desktop_get_version",
        "icicle_desktop_probe_vulkan",
        "icicle_desktop_probe_upscalers",
        // Window / Input (16 + 1 gamepad)
        "icicle_desktop_create_window",
        "icicle_desktop_destroy_window",
        "icicle_desktop_get_window_metrics",
        "icicle_desktop_set_window_size",
        "icicle_desktop_minimize_window",
        "icicle_desktop_toggle_maximize_window",
        "icicle_desktop_restore_window",
        "icicle_desktop_set_window_fullscreen",
        "icicle_desktop_get_window_state",
        "icicle_desktop_start_window_drag",
        "icicle_desktop_get_clipboard_text",
        "icicle_desktop_set_clipboard_text",
        "icicle_desktop_poll_events",
        "icicle_desktop_set_ime_state",
        "icicle_desktop_set_cursor",
        "icicle_desktop_set_pointer_lock",
        "icicle_desktop_poll_gamepads",
        // Upscaler (3)
        "icicle_desktop_create_upscaler_context",
        "icicle_desktop_evaluate_upscaler",
        "icicle_desktop_destroy_upscaler_context",
        // Audio / miniaudio (10)
        "icicle_desktop_audio_create",
        "icicle_desktop_audio_destroy",
        "icicle_desktop_audio_get_state",
        "icicle_desktop_audio_get_sample_rate",
        "icicle_desktop_audio_load_clip",
        "icicle_desktop_audio_unload_clip",
        "icicle_desktop_audio_play_voice",
        "icicle_desktop_audio_update_voice",
        "icicle_desktop_audio_stop_voice",
        "icicle_desktop_audio_set_listener",
    ];

    /// <summary>Environment variables mirrored to native CRT before upscaler probe/init (includes both ICICLE_FSR_DLL and ICICLE_FSR3_DLL).</summary>
    public static IReadOnlyList<string> UpscalerEnvKeys { get; } =
    [
        "ICICLE_FSR_DLL",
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
    ];

    static DesktopNativeBindings()
    {
        NativeLibrary.SetDllImportResolver(typeof(DesktopNativeBindings).Assembly, ResolveLibrary);
    }

    public static string? ResolveLibraryPath() =>
        NativeLibSearch.ResolvePath(LibraryName, EnvVarName, "host-desktop");

    public static nint EnsureLoaded()
    {
        lock (LoadGate)
        {
            if (_loadedHandle == 0)
                _loadedHandle = NativeLibSearch.Load(LibraryName, EnvVarName, "host-desktop");
            return _loadedHandle;
        }
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
        string.Equals(libraryName, LibraryName, StringComparison.Ordinal) ? EnsureLoaded() : 0;

    /// <summary>Copies a C++ thread_local UTF-8 buffer immediately without freeing it.</summary>
    public static string ReadTlsString(nint ptr) =>
        ptr == 0 ? string.Empty : Marshal.PtrToStringUTF8(ptr) ?? string.Empty;

    /// <summary>Synchronizes upscaler environment variables via <paramref name="setter"/>, keeping <c>ICICLE_FSR_DLL</c> and <c>ICICLE_FSR3_DLL</c> in sync.</summary>
    public static void SyncUpscalerEnvWith(
        Action<string, string?> setter,
        IReadOnlyDictionary<string, string?>? env = null)
    {
        ArgumentNullException.ThrowIfNull(setter);
        string? Read(string key) => env is not null
            ? (env.TryGetValue(key, out var v) ? v : null)
            : Environment.GetEnvironmentVariable(key);

        var fsrDll = Read("ICICLE_FSR_DLL");
        var fsr3Dll = Read("ICICLE_FSR3_DLL");
        foreach (var key in UpscalerEnvKeys)
        {
            var value = key == "ICICLE_FSR_DLL" ? (fsrDll ?? fsr3Dll) : Read(key);
            setter(key, value);
        }
    }

    // --- General / Probe (6) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void icicle_desktop_set_env(string name, string? value);

    [LibraryImport(LibraryName)]
    public static partial nint icicle_desktop_last_error();

    [LibraryImport(LibraryName)]
    public static partial nint icicle_desktop_last_reason();

    [LibraryImport(LibraryName)]
    public static partial nint icicle_desktop_get_version();

    [LibraryImport(LibraryName)]
    public static partial nint icicle_desktop_probe_vulkan();

    [LibraryImport(LibraryName)]
    public static partial nint icicle_desktop_probe_upscalers();

    // --- Window / Input (16 + 1 gamepad) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint icicle_desktop_create_window(
        string id, string title, int width, int height, int decorated, int hidden);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_destroy_window(string windowId);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint icicle_desktop_get_window_metrics(string windowId);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_set_window_size(string windowId, int width, int height);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_minimize_window(string windowId);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_toggle_maximize_window(string windowId);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_restore_window(string windowId);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_set_window_fullscreen(string windowId, int fullscreen);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint icicle_desktop_get_window_state(string windowId);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_start_window_drag(string windowId, string mode);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint icicle_desktop_get_clipboard_text(string windowId);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_set_clipboard_text(string windowId, string text);

    [LibraryImport(LibraryName)]
    public static partial nint icicle_desktop_poll_events();

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_set_ime_state(
        string windowId, int active, int x, int y, int w, int h, int cursor);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_set_cursor(string windowId, string cursor);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int icicle_desktop_set_pointer_lock(string windowId, int locked);

    [LibraryImport(LibraryName)]
    public static partial uint icicle_desktop_poll_gamepads(
        int* outIds, uint* outButtons, float* outAxes, uint maxSlots);

    // --- Upscaler (3) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial ulong icicle_desktop_create_upscaler_context(
        string kind,
        uint renderWidth,
        uint renderHeight,
        uint displayWidth,
        uint displayHeight,
        string quality,
        int hdr,
        int depthInverted,
        ulong vkInstance,
        ulong vkPhysicalDevice,
        ulong vkDevice,
        ulong vkQueue,
        uint vkQueueFamilyIndex,
        ulong vkGetInstanceProcAddr,
        ulong vkGetDeviceProcAddr);

    [LibraryImport(LibraryName)]
    public static partial int icicle_desktop_evaluate_upscaler(
        ulong contextId,
        uint renderWidth,
        uint renderHeight,
        uint displayWidth,
        uint displayHeight,
        float jitterX,
        float jitterY,
        float motionScaleX,
        float motionScaleY,
        float deltaTimeMs,
        float preExposure,
        float exposureScale,
        int resetHistory,
        float cameraNear,
        float cameraFar,
        float cameraFovY,
        float sharpness,
        ulong colorImage,
        ulong colorView,
        ulong depthImage,
        ulong depthView,
        ulong motionImage,
        ulong motionView,
        ulong reactiveImage,
        ulong reactiveView,
        ulong outputImage,
        ulong outputView);

    [LibraryImport(LibraryName)]
    public static partial int icicle_desktop_destroy_upscaler_context(ulong contextId);

    // --- Audio / miniaudio (10) ---

    [LibraryImport(LibraryName)]
    public static partial ulong icicle_desktop_audio_create(int headlessNull);

    [LibraryImport(LibraryName)]
    public static partial void icicle_desktop_audio_destroy(ulong handle);

    [LibraryImport(LibraryName)]
    public static partial int icicle_desktop_audio_get_state(ulong handle);

    [LibraryImport(LibraryName)]
    public static partial uint icicle_desktop_audio_get_sample_rate(ulong handle);

    [LibraryImport(LibraryName)]
    public static partial int icicle_desktop_audio_load_clip(
        ulong handle, uint clipId, byte* data, uint size);

    [LibraryImport(LibraryName)]
    public static partial void icicle_desktop_audio_unload_clip(ulong handle, uint clipId);

    [LibraryImport(LibraryName)]
    public static partial int icicle_desktop_audio_play_voice(
        ulong handle,
        uint voiceId,
        uint clipId,
        float gain,
        float pitch,
        int loop,
        float offsetSeconds,
        int spatial,
        float posX,
        float posY,
        float posZ,
        float refDistance,
        float maxDistance,
        float rolloff);

    [LibraryImport(LibraryName)]
    public static partial void icicle_desktop_audio_update_voice(
        ulong handle,
        uint voiceId,
        float gain,
        float pitch,
        int loop,
        int spatial,
        float posX,
        float posY,
        float posZ,
        float refDistance,
        float maxDistance,
        float rolloff);

    [LibraryImport(LibraryName)]
    public static partial void icicle_desktop_audio_stop_voice(ulong handle, uint voiceId);

    [LibraryImport(LibraryName)]
    public static partial void icicle_desktop_audio_set_listener(
        ulong handle,
        float px, float py, float pz,
        float fx, float fy, float fz,
        float ux, float uy, float uz,
        float gain);
}

/// <summary>Reflection-free managed wrapper over <see cref="DesktopNativeBindings"/>.</summary>
public sealed unsafe class DesktopNativeAddon : IDesktopNativeAddon
{
    private static readonly Lazy<DesktopNativeAddon> Shared = new(() =>
    {
        DesktopNativeBindings.EnsureLoaded();
        return new DesktopNativeAddon();
    });

    public static DesktopNativeAddon Load() => Shared.Value;

    public void SetEnv(string name, string? value) =>
        DesktopNativeBindings.icicle_desktop_set_env(name, value);

    public void SyncUpscalerEnv(IReadOnlyDictionary<string, string?>? env = null) =>
        DesktopNativeBindings.SyncUpscalerEnvWith(SetEnv, env);

    public string LastError() =>
        DesktopNativeBindings.ReadTlsString(DesktopNativeBindings.icicle_desktop_last_error());

    public string LastReason() =>
        DesktopNativeBindings.ReadTlsString(DesktopNativeBindings.icicle_desktop_last_reason());

    public DesktopAddonVersion GetVersion()
    {
        if (Environment.GetEnvironmentVariable("ICICLE_GLFW_PLATFORM") is { Length: > 0 } plat)
            SetEnv("ICICLE_GLFW_PLATFORM", plat);
        var raw = DesktopNativeBindings.ReadTlsString(DesktopNativeBindings.icicle_desktop_get_version());
        using var doc = JsonDocument.Parse(raw);
        var r = doc.RootElement;
        return new DesktopAddonVersion(
            Str(r, "addonVersion"),
            Int(r, "ffiAbiVersion"),
            Str(r, "platform"),
            Str(r, "arch"),
            Bool(r, "glfwLoaded"),
            Str(r, "glfwVersion"),
            Str(r, "glfwPlatform"),
            Str(r, "textLocale"));
    }

    public VulkanProbeResult ProbeVulkan()
    {
        var raw = DesktopNativeBindings.ReadTlsString(DesktopNativeBindings.icicle_desktop_probe_vulkan());
        using var doc = JsonDocument.Parse(raw);
        var r = doc.RootElement;
        var devices = new List<VulkanDeviceProbe>();
        if (r.TryGetProperty("devices", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in arr.EnumerateArray())
            {
                var cfgs = new List<CooperativeMatrixConfig>();
                if (d.TryGetProperty("cooperativeMatrixConfigs", out var ca) && ca.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in ca.EnumerateArray())
                    {
                        cfgs.Add(new CooperativeMatrixConfig(
                            Int(c, "m"), Int(c, "n"), Int(c, "k"),
                            Str(c, "aType"), Str(c, "bType"), Str(c, "cType"),
                            Str(c, "resultType"), Str(c, "scope")));
                    }
                }
                devices.Add(new VulkanDeviceProbe(
                    Int(d, "index"),
                    UInt(d, "vendorId"),
                    UInt(d, "deviceId"),
                    Str(d, "deviceName"),
                    Str(d, "deviceType"),
                    Str(d, "apiVersion"),
                    UInt(d, "apiVersionRaw"),
                    Str(d, "driverName"),
                    Str(d, "driverInfo"),
                    Int(d, "extensionCount"),
                    Bool(d, "cooperativeMatrix"),
                    cfgs,
                    Bool(d, "dp4a"),
                    Bool(d, "externalMemoryFd"),
                    Bool(d, "externalMemoryDmaBuf"),
                    Bool(d, "externalSemaphoreFd"),
                    Bool(d, "nvxBinaryImport"),
                    Bool(d, "mutableDescriptorType"),
                    Bool(d, "shaderFloat16Int8")));
            }
        }
        return new VulkanProbeResult(Bool(r, "available"), Str(r, "loaderPath"), Str(r, "error"), devices);
    }

    public UpscalerProbeReport ProbeUpscalers()
    {
        SyncUpscalerEnv();
        var raw = DesktopNativeBindings.ReadTlsString(DesktopNativeBindings.icicle_desktop_probe_upscalers());
        using var doc = JsonDocument.Parse(raw);
        var r = doc.RootElement;
        UpscaleKind? preferred = null;
        if (r.TryGetProperty("preferredNative", out var pn) && pn.ValueKind == JsonValueKind.String &&
            TryParseUpscaleKind(pn.GetString(), out var pk))
        {
            preferred = pk;
        }

        var backends = new List<NativeUpscalerProbeEntry>();
        if (r.TryGetProperty("backends", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in arr.EnumerateArray())
            {
                var kindName = Str(b, "kind");
                var kind = TryParseUpscaleKind(kindName, out var parsed) ? parsed : UpscaleKind.None;
                backends.Add(new NativeUpscalerProbeEntry(
                    kind,
                    kindName,
                    Str(b, "displayName"),
                    Bool(b, "available"),
                    Str(b, "reason"),
                    Str(b, "libraryName"),
                    Str(b, "libraryPath"),
                    Bool(b, "hardwareMatch"),
                    Int(b, "jitterSign", 1),
                    Double(b, "mipBiasOffset"),
                    Str(b, "mvScaleMode", "pixels"),
                    Bool(b, "temporal"),
                    Bool(b, "supportsDynamicResolution"),
                    Bool(b, "supportsReactiveMask"),
                    Bool(b, "supportsExposureTexture"),
                    Bool(b, "supportsAutoExposure"),
                    Bool(b, "supportsSharpness"),
                    Bool(b, "preservesAlpha"),
                    Bool(b, "requiresCameraParams"),
                    Str(b, "hardwareDetails")));
            }
        }

        return new UpscalerProbeReport(Str(r, "platform"), preferred, backends);
    }

    public CreatedWindowInfo CreateWindow(string id, string title, int width, int height, bool decorated, bool hidden)
    {
        var ptr = DesktopNativeBindings.icicle_desktop_create_window(
            id, title, width, height, decorated ? 1 : 0, hidden ? 1 : 0);
        if (ptr == 0)
        {
            var err = LastError();
            throw new IcicleError(
                IcicleErrorCodes.Gpu,
                string.IsNullOrEmpty(err) ? $"Failed to create desktop window \"{id}\"." : err);
        }

        var raw = DesktopNativeBindings.ReadTlsString(ptr);
        using var doc = JsonDocument.Parse(raw);
        var r = doc.RootElement;
        var nh = r.GetProperty("nativeHandle");
        return new CreatedWindowInfo(
            Str(r, "id", id),
            ULong(r, "windowId"),
            Int(r, "width"),
            Int(r, "height"),
            Int(r, "pixelWidth"),
            Int(r, "pixelHeight"),
            Double(r, "scaleFactor", 1.0),
            new NativeWindowHandleInfo(
                Str(nh, "kind"),
                Str(nh, "displayHandle"),
                Str(nh, "windowHandle"),
                Str(nh, "metalLayerHandle")));
    }

    public bool DestroyWindow(string windowId) =>
        DesktopNativeBindings.icicle_desktop_destroy_window(windowId) != 0;

    public WindowMetricsInfo GetWindowMetrics(string windowId)
    {
        var ptr = DesktopNativeBindings.icicle_desktop_get_window_metrics(windowId);
        if (ptr == 0)
            throw new InvalidOperationException(LastError());
        var raw = DesktopNativeBindings.ReadTlsString(ptr);
        using var doc = JsonDocument.Parse(raw);
        var r = doc.RootElement;
        return new WindowMetricsInfo(
            Int(r, "width"),
            Int(r, "height"),
            Int(r, "pixelWidth"),
            Int(r, "pixelHeight"),
            Double(r, "scaleFactor", 1.0));
    }

    public bool SetWindowSize(string windowId, int width, int height) =>
        DesktopNativeBindings.icicle_desktop_set_window_size(windowId, width, height) != 0;

    public bool MinimizeWindow(string windowId) =>
        DesktopNativeBindings.icicle_desktop_minimize_window(windowId) != 0;

    public bool ToggleMaximizeWindow(string windowId) =>
        DesktopNativeBindings.icicle_desktop_toggle_maximize_window(windowId) != 0;

    public bool RestoreWindow(string windowId) =>
        DesktopNativeBindings.icicle_desktop_restore_window(windowId) != 0;

    public bool SetWindowFullscreen(string windowId, bool fullscreen) =>
        DesktopNativeBindings.icicle_desktop_set_window_fullscreen(windowId, fullscreen ? 1 : 0) != 0;

    public NativeWindowFlags GetWindowState(string windowId)
    {
        var ptr = DesktopNativeBindings.icicle_desktop_get_window_state(windowId);
        if (ptr == 0)
            throw new InvalidOperationException(LastError());
        var raw = DesktopNativeBindings.ReadTlsString(ptr);
        using var doc = JsonDocument.Parse(raw);
        var r = doc.RootElement;
        return new NativeWindowFlags(
            Bool(r, "maximized"),
            Bool(r, "minimized"),
            Bool(r, "fullscreen"),
            Bool(r, "focused"));
    }

    public bool StartWindowDrag(string windowId, string mode) =>
        DesktopNativeBindings.icicle_desktop_start_window_drag(windowId, mode) != 0;

    public string GetClipboardText(string windowId) =>
        DesktopNativeBindings.ReadTlsString(DesktopNativeBindings.icicle_desktop_get_clipboard_text(windowId));

    public bool SetClipboardText(string windowId, string text) =>
        DesktopNativeBindings.icicle_desktop_set_clipboard_text(windowId, text) != 0;

    public PollEventsResult PollEvents()
    {
        var raw = DesktopNativeBindings.ReadTlsString(DesktopNativeBindings.icicle_desktop_poll_events());
        using var doc = JsonDocument.Parse(raw);
        var r = doc.RootElement;

        var events = new List<HostInputEvent>();
        if (r.TryGetProperty("events", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in evArr.EnumerateArray())
            {
                var parsed = ParseInputEvent(e);
                if (parsed is not null) events.Add(parsed);
            }
        }

        var resized = new List<WindowResizedEvent>();
        if (r.TryGetProperty("resized", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in resArr.EnumerateArray())
            {
                resized.Add(new WindowResizedEvent(
                    Str(item, "window"),
                    Int(item, "width"),
                    Int(item, "height"),
                    Int(item, "pixelWidth"),
                    Int(item, "pixelHeight"),
                    Double(item, "scaleFactor", 1.0)));
            }
        }

        var dropped = new List<WindowDroppedFilesEvent>();
        if (r.TryGetProperty("droppedFiles", out var dropArr) && dropArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dropArr.EnumerateArray())
            {
                var paths = new List<string>();
                if (item.TryGetProperty("paths", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in pArr.EnumerateArray())
                    {
                        if (p.ValueKind == JsonValueKind.String && p.GetString() is { } s)
                            paths.Add(s);
                    }
                }
                dropped.Add(new WindowDroppedFilesEvent(Str(item, "window"), paths));
            }
        }

        var closeReq = new List<string>();
        if (r.TryGetProperty("closeRequested", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in cArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                    closeReq.Add(s);
            }
        }

        return new PollEventsResult(events, resized, dropped, closeReq);
    }

    public bool SetImeState(string windowId, HostImeState? state)
    {
        if (state is null)
            return DesktopNativeBindings.icicle_desktop_set_ime_state(windowId, 0, 0, 0, 0, 0, 0) != 0;

        var cursor = state.Selection?.End ?? 0;
        return DesktopNativeBindings.icicle_desktop_set_ime_state(
            windowId,
            1,
            (int)MathF.Round(state.Rect.X),
            (int)MathF.Round(state.Rect.Y),
            (int)MathF.Round(state.Rect.Width),
            (int)MathF.Round(state.Rect.Height),
            cursor) != 0;
    }

    public bool SetCursor(string windowId, string cursor) =>
        DesktopNativeBindings.icicle_desktop_set_cursor(windowId, cursor) != 0;

    public bool SetPointerLock(string windowId, bool locked) =>
        DesktopNativeBindings.icicle_desktop_set_pointer_lock(windowId, locked ? 1 : 0) != 0;

    public uint PollGamepads(Span<int> outIds, Span<uint> outButtons, Span<float> outAxes)
    {
        var slots = (uint)Math.Min(Math.Min(outIds.Length, outButtons.Length), outAxes.Length / 6);
        if (slots == 0) return 0;
        fixed (int* pIds = outIds)
        fixed (uint* pBtns = outButtons)
        fixed (float* pAxes = outAxes)
        {
            return DesktopNativeBindings.icicle_desktop_poll_gamepads(pIds, pBtns, pAxes, slots);
        }
    }

    public ulong CreateUpscalerContext(UpscalerContextCreateRequest req)
    {
        ArgumentNullException.ThrowIfNull(req);
        SyncUpscalerEnv();
        var vk = req.Vulkan;
        var id = DesktopNativeBindings.icicle_desktop_create_upscaler_context(
            req.Kind,
            req.RenderWidth,
            req.RenderHeight,
            req.DisplayWidth,
            req.DisplayHeight,
            req.Quality,
            req.Hdr ? 1 : 0,
            req.DepthInverted ? 1 : 0,
            ParseHexHandle(vk?.Instance),
            ParseHexHandle(vk?.PhysicalDevice),
            ParseHexHandle(vk?.Device),
            ParseHexHandle(vk?.Queue),
            vk?.QueueFamilyIndex ?? 0u,
            ParseHexHandle(vk?.GetInstanceProcAddr),
            ParseHexHandle(vk?.GetDeviceProcAddr));
        if (id == 0)
        {
            var err = LastError();
            throw new IcicleError(
                IcicleErrorCodes.Gpu,
                string.IsNullOrEmpty(err) ? $"Failed to create upscaler context for \"{req.Kind}\"." : err);
        }
        return id;
    }

    public UpscalerEvaluateResult EvaluateUpscaler(ulong contextId, UpscalerEvaluateRequest req)
    {
        ArgumentNullException.ThrowIfNull(req);
        var vk = req.Vulkan;
        var rc = DesktopNativeBindings.icicle_desktop_evaluate_upscaler(
            contextId,
            req.RenderWidth,
            req.RenderHeight,
            req.DisplayWidth,
            req.DisplayHeight,
            req.JitterX,
            req.JitterY,
            req.MotionScaleX,
            req.MotionScaleY,
            req.DeltaTimeMs,
            req.PreExposure,
            req.ExposureScale,
            req.ResetHistory ? 1 : 0,
            req.CameraNear,
            req.CameraFar,
            req.CameraFovY,
            req.Sharpness,
            vk?.ColorImage ?? 0UL,
            vk?.ColorView ?? 0UL,
            vk?.DepthImage ?? 0UL,
            vk?.DepthView ?? 0UL,
            vk?.MotionImage ?? 0UL,
            vk?.MotionView ?? 0UL,
            vk?.ReactiveImage ?? 0UL,
            vk?.ReactiveView ?? 0UL,
            vk?.OutputImage ?? 0UL,
            vk?.OutputView ?? 0UL);
        var reason = LastReason();
        return rc < 0
            ? new UpscalerEvaluateResult(false, false, reason)
            : new UpscalerEvaluateResult(true, rc > 0, reason);
    }

    public bool DestroyUpscalerContext(ulong contextId) =>
        DesktopNativeBindings.icicle_desktop_destroy_upscaler_context(contextId) != 0;

    public ulong AudioCreate(bool headlessNull) =>
        DesktopNativeBindings.icicle_desktop_audio_create(headlessNull ? 1 : 0);

    public void AudioDestroy(ulong handle) =>
        DesktopNativeBindings.icicle_desktop_audio_destroy(handle);

    public int AudioGetState(ulong handle) =>
        DesktopNativeBindings.icicle_desktop_audio_get_state(handle);

    public uint AudioGetSampleRate(ulong handle) =>
        DesktopNativeBindings.icicle_desktop_audio_get_sample_rate(handle);

    public bool AudioLoadClip(ulong handle, uint clipId, ReadOnlySpan<byte> data)
    {
        fixed (byte* ptr = data)
        {
            return DesktopNativeBindings.icicle_desktop_audio_load_clip(handle, clipId, ptr, (uint)data.Length) != 0;
        }
    }

    public void AudioUnloadClip(ulong handle, uint clipId) =>
        DesktopNativeBindings.icicle_desktop_audio_unload_clip(handle, clipId);

    public bool AudioPlayVoice(
        ulong handle, uint voiceId, uint clipId, float gain, float pitch, bool loop, float offsetSeconds,
        bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) =>
        DesktopNativeBindings.icicle_desktop_audio_play_voice(
            handle, voiceId, clipId, gain, pitch, loop ? 1 : 0, offsetSeconds,
            spatial ? 1 : 0, posX, posY, posZ, refDistance, maxDistance, rolloff) != 0;

    public void AudioUpdateVoice(
        ulong handle, uint voiceId, float gain, float pitch, bool loop,
        bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) =>
        DesktopNativeBindings.icicle_desktop_audio_update_voice(
            handle, voiceId, gain, pitch, loop ? 1 : 0,
            spatial ? 1 : 0, posX, posY, posZ, refDistance, maxDistance, rolloff);

    public void AudioStopVoice(ulong handle, uint voiceId) =>
        DesktopNativeBindings.icicle_desktop_audio_stop_voice(handle, voiceId);

    public void AudioSetListener(
        ulong handle,
        float px, float py, float pz,
        float fx, float fy, float fz,
        float ux, float uy, float uz,
        float gain) =>
        DesktopNativeBindings.icicle_desktop_audio_set_listener(handle, px, py, pz, fx, fy, fz, ux, uy, uz, gain);

    internal static ulong ParseHexHandle(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return 0UL;
        var span = hex.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            span = span[2..];
        return ulong.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? value : 0UL;
    }

    internal static bool TryParseUpscaleKind(string? name, out UpscaleKind kind)
    {
        kind = name switch
        {
            "none" => UpscaleKind.None,
            "tsr" => UpscaleKind.Tsr,
            "wgsl-fsr1" => UpscaleKind.WgslFsr1,
            "wgsl-fsr" => UpscaleKind.WgslFsr,
            "dlss" => UpscaleKind.Dlss,
            "fsr3" => UpscaleKind.Fsr3,
            "fsr4" => UpscaleKind.Fsr4,
            "xess" => UpscaleKind.Xess,
            "directsr" => UpscaleKind.DirectSr,
            "metalfx" => UpscaleKind.MetalFx,
            _ => (UpscaleKind)(-1),
        };
        return (int)kind >= 0;
    }

    private static HostInputEvent? ParseInputEvent(JsonElement e)
    {
        var kind = Str(e, "kind");
        var window = Str(e, "window", "main");
        switch (kind)
        {
            case "pointer":
                var pPhase = Str(e, "phase") switch
                {
                    "down" => PointerPhase.Down,
                    "up" => PointerPhase.Up,
                    "cancel" => PointerPhase.Cancel,
                    _ => PointerPhase.Move,
                };
                double? dx = e.TryGetProperty("dx", out var dxEl) && dxEl.ValueKind == JsonValueKind.Number ? dxEl.GetDouble() : null;
                double? dy = e.TryGetProperty("dy", out var dyEl) && dyEl.ValueKind == JsonValueKind.Number ? dyEl.GetDouble() : null;
                return new PointerInputEvent(
                    window, pPhase, Int(e, "pointerId"),
                    Double(e, "x"), Double(e, "y"),
                    Int(e, "button"), Int(e, "buttons"),
                    (InputModifier)Int(e, "modifiers"),
                    dx, dy);
            case "wheel":
                return new WheelInputEvent(
                    window,
                    Double(e, "x"), Double(e, "y"),
                    Double(e, "dx"), Double(e, "dy"),
                    (InputModifier)Int(e, "modifiers"));
            case "key":
                var kPhase = Str(e, "phase") == "up" ? KeyPhase.Up : KeyPhase.Down;
                return new KeyInputEvent(
                    window, kPhase, Str(e, "code"), Str(e, "key"),
                    Bool(e, "repeat"), (InputModifier)Int(e, "modifiers"));
            case "text":
                return new TextInputEvent(window, Str(e, "text"));
            case "ime":
                var iPhase = Str(e, "phase") switch
                {
                    "start" => ImePhase.Start,
                    "update" => ImePhase.Update,
                    "commit" => ImePhase.Commit,
                    _ => ImePhase.Cancel,
                };
                int? cursor = e.TryGetProperty("cursor", out var curEl) && curEl.ValueKind == JsonValueKind.Number ? curEl.GetInt32() : null;
                return new ImeInputEvent(window, iPhase, Str(e, "text"), cursor);
            case "focus":
                return new FocusInputEvent(window, Bool(e, "focused"));
            default:
                return null;
        }
    }

    private static string Str(JsonElement e, string name, string fallback = "") =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? fallback) : fallback;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static int Int(JsonElement e, string name, int fallback = 0) =>
        e.TryGetProperty(name, out var p) && p.TryGetInt32(out var v) ? v : fallback;

    private static uint UInt(JsonElement e, string name, uint fallback = 0u) =>
        e.TryGetProperty(name, out var p) && p.TryGetUInt32(out var v) ? v : fallback;

    private static ulong ULong(JsonElement e, string name, ulong fallback = 0UL) =>
        e.TryGetProperty(name, out var p) && p.TryGetUInt64(out var v) ? v : fallback;

    private static double Double(JsonElement e, string name, double fallback = 0.0) =>
        e.TryGetProperty(name, out var p) && p.TryGetDouble(out var v) ? v : fallback;
}
