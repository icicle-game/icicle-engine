using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Icicle.Host.Browser;

/// <summary>
/// Source-generated <c>[JSImport]</c> bindings for <c>icicle-browser.js</c>.
/// All members require the browser platform and compile cleanly with zero warnings on non-browser hosts.
/// </summary>
[SupportedOSPlatform("browser")]
public static partial class BrowserInterop
{
    public const string ModuleName = "icicle-browser";

    private static Task? s_importTask;
    private static string? s_importedUrl;

    /// <summary>Loads <c>icicle-browser.js</c> once via <see cref="JSHost.ImportAsync"/>.</summary>
    public static Task ImportAsync(string moduleUrl = "../icicle-browser.js")
    {
        if (s_importTask is { IsFaulted: false, IsCanceled: false } &&
            string.Equals(s_importedUrl, moduleUrl, StringComparison.Ordinal))
        {
            return s_importTask;
        }
        s_importedUrl = moduleUrl;
        s_importTask = JSHost.ImportAsync(ModuleName, moduleUrl);
        return s_importTask;
    }

    /// <summary>Imports the JS module if needed and returns the live <see cref="IBrowserBridge"/>.</summary>
    public static async Task<IBrowserBridge> CreateBridgeAsync(string moduleUrl = "../icicle-browser.js")
    {
        await ImportAsync(moduleUrl).ConfigureAwait(false);
        return DefaultBrowserBridge.Instance;
    }

    /// <summary>Returns the live <see cref="IBrowserBridge"/> after <see cref="ImportAsync"/> has completed.</summary>
    public static IBrowserBridge CreateBridge() => DefaultBrowserBridge.Instance;

    // Environment / Clock / Frame / PNG
    [JSImport("envInfo", ModuleName)]
    public static partial string EnvInfo();

    [JSImport("perfNow", ModuleName)]
    public static partial double PerfNow();

    [JSImport("requestFrame", ModuleName)]
    public static partial int RequestFrame([JSMarshalAs<JSType.Function<JSType.Number>>] Action<double> callback);

    [JSImport("requestFrameAsync", ModuleName)]
    public static partial Task<double> RequestFrameAsync(int token);

    [JSImport("cancelFrame", ModuleName)]
    public static partial void CancelFrame(int token);

    [JSImport("encodePngBegin", ModuleName)]
    public static partial Task<int> EncodePngBeginAsync(int width, int height, byte[] rgbaBytes);

    // WebGPU
    [JSImport("gpuHasNavigator", ModuleName)]
    public static partial bool GpuHasNavigator();

    [JSImport("gpuGetPreferredCanvasFormat", ModuleName)]
    public static partial string GpuGetPreferredCanvasFormat();

    [JSImport("gpuRequestAdapter", ModuleName)]
    public static partial Task<string> GpuRequestAdapterAsync(bool forceFallback, string powerPreference);

    [JSImport("gpuAdapterRequestDevice", ModuleName)]
    public static partial Task<string> GpuAdapterRequestDeviceAsync(int adapterHandle, string descriptorJson);

    [JSImport("gpuDeviceAwaitLost", ModuleName)]
    public static partial Task<string> GpuDeviceAwaitLostAsync(int deviceHandle);

    [JSImport("gpuDeviceDrainErrors", ModuleName)]
    public static partial string GpuDeviceDrainErrors(int deviceHandle);

    [JSImport("gpuDevicePushErrorScope", ModuleName)]
    public static partial void GpuDevicePushErrorScope(int deviceHandle, string filter);

    [JSImport("gpuDevicePopErrorScope", ModuleName)]
    public static partial Task<string> GpuDevicePopErrorScopeAsync(int deviceHandle);

    [JSImport("gpuDeviceDestroy", ModuleName)]
    public static partial void GpuDeviceDestroy(int deviceHandle);

    [JSImport("gpuSetLabel", ModuleName)]
    public static partial void GpuSetLabel(int handle, string label);

    [JSImport("gpuRelease", ModuleName)]
    public static partial void GpuRelease(int handle);

    [JSImport("gpuDeviceCreateBuffer", ModuleName)]
    public static partial int GpuDeviceCreateBuffer(int deviceHandle, double size, double usage, bool mappedAtCreation, string label);

    [JSImport("gpuBufferMapAsync", ModuleName)]
    public static partial Task GpuBufferMapAsync(int bufferHandle, double mode, double offset, double size);

    [JSImport("gpuBufferReadMappedRange", ModuleName)]
    public static partial byte[] GpuBufferReadMappedRange(int bufferHandle, double offset, double size);

    [JSImport("gpuBufferWriteMappedRange", ModuleName)]
    public static partial void GpuBufferWriteMappedRange(int bufferHandle, double offset, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

    [JSImport("gpuBufferUnmap", ModuleName)]
    public static partial void GpuBufferUnmap(int bufferHandle);

    [JSImport("gpuBufferDestroy", ModuleName)]
    public static partial void GpuBufferDestroy(int bufferHandle);

    [JSImport("gpuDeviceCreateTexture", ModuleName)]
    public static partial int GpuDeviceCreateTexture(int deviceHandle, string descriptorJson);

    [JSImport("gpuTextureCreateView", ModuleName)]
    public static partial int GpuTextureCreateView(int textureHandle, string descriptorJson);

    [JSImport("gpuTextureDestroy", ModuleName)]
    public static partial void GpuTextureDestroy(int textureHandle);

    [JSImport("gpuDeviceCreateSampler", ModuleName)]
    public static partial int GpuDeviceCreateSampler(int deviceHandle, string descriptorJson);

    [JSImport("gpuDeviceCreateBindGroupLayout", ModuleName)]
    public static partial int GpuDeviceCreateBindGroupLayout(int deviceHandle, string descriptorJson);

    [JSImport("gpuDeviceCreatePipelineLayout", ModuleName)]
    public static partial int GpuDeviceCreatePipelineLayout(int deviceHandle, int[] layoutHandles, string label);

    [JSImport("gpuDeviceCreateBindGroup", ModuleName)]
    public static partial int GpuDeviceCreateBindGroup(int deviceHandle, string descriptorJson);

    [JSImport("gpuDeviceCreateShaderModule", ModuleName)]
    public static partial int GpuDeviceCreateShaderModule(int deviceHandle, string code, string label);

    [JSImport("gpuShaderGetCompilationInfo", ModuleName)]
    public static partial Task<string> GpuShaderGetCompilationInfoAsync(int moduleHandle);

    [JSImport("gpuDeviceCreateComputePipeline", ModuleName)]
    public static partial int GpuDeviceCreateComputePipeline(int deviceHandle, string descriptorJson);

    [JSImport("gpuDeviceCreateComputePipelineAsync", ModuleName)]
    public static partial Task<int> GpuDeviceCreateComputePipelineAsync(int deviceHandle, string descriptorJson);

    [JSImport("gpuDeviceCreateRenderPipeline", ModuleName)]
    public static partial int GpuDeviceCreateRenderPipeline(int deviceHandle, string descriptorJson);

    [JSImport("gpuDeviceCreateRenderPipelineAsync", ModuleName)]
    public static partial Task<int> GpuDeviceCreateRenderPipelineAsync(int deviceHandle, string descriptorJson);

    [JSImport("gpuPipelineGetBindGroupLayout", ModuleName)]
    public static partial int GpuPipelineGetBindGroupLayout(int pipelineHandle, int index);

    [JSImport("gpuDeviceCreateQuerySet", ModuleName)]
    public static partial int GpuDeviceCreateQuerySet(int deviceHandle, string type, int count, string label);

    [JSImport("gpuQuerySetDestroy", ModuleName)]
    public static partial void GpuQuerySetDestroy(int querySetHandle);

    [JSImport("gpuDeviceCreateRenderBundleEncoder", ModuleName)]
    public static partial int GpuDeviceCreateRenderBundleEncoder(int deviceHandle, string descriptorJson);

    [JSImport("gpuRbeFinish", ModuleName)]
    public static partial int GpuRbeFinish(int rbeHandle, string label);

    [JSImport("gpuDeviceCreateCommandEncoder", ModuleName)]
    public static partial int GpuDeviceCreateCommandEncoder(int deviceHandle, string label);

    [JSImport("gpuEncoderBeginRenderPass", ModuleName)]
    public static partial int GpuEncoderBeginRenderPass(int encoderHandle, string descriptorJson);

    [JSImport("gpuEncoderBeginComputePass", ModuleName)]
    public static partial int GpuEncoderBeginComputePass(int encoderHandle, string descriptorJson);

    [JSImport("gpuEncoderCopyBufferToBuffer", ModuleName)]
    public static partial void GpuEncoderCopyBufferToBuffer(int encoderHandle, int src, double srcOffset, int dst, double dstOffset, double size);

    [JSImport("gpuEncoderCopyBufferToTexture", ModuleName)]
    public static partial void GpuEncoderCopyBufferToTexture(int encoderHandle, string descriptorJson);

    [JSImport("gpuEncoderCopyTextureToBuffer", ModuleName)]
    public static partial void GpuEncoderCopyTextureToBuffer(int encoderHandle, string descriptorJson);

    [JSImport("gpuEncoderCopyTextureToTexture", ModuleName)]
    public static partial void GpuEncoderCopyTextureToTexture(int encoderHandle, string descriptorJson);

    [JSImport("gpuEncoderClearBuffer", ModuleName)]
    public static partial void GpuEncoderClearBuffer(int encoderHandle, int bufferHandle, double offset, double size);

    [JSImport("gpuEncoderResolveQuerySet", ModuleName)]
    public static partial void GpuEncoderResolveQuerySet(int encoderHandle, int querySetHandle, int firstQuery, int queryCount, int destination, double destinationOffset);

    [JSImport("gpuEncoderPushDebugGroup", ModuleName)]
    public static partial void GpuEncoderPushDebugGroup(int encoderHandle, string label);

    [JSImport("gpuEncoderPopDebugGroup", ModuleName)]
    public static partial void GpuEncoderPopDebugGroup(int encoderHandle);

    [JSImport("gpuEncoderInsertDebugMarker", ModuleName)]
    public static partial void GpuEncoderInsertDebugMarker(int encoderHandle, string label);

    [JSImport("gpuEncoderFinish", ModuleName)]
    public static partial int GpuEncoderFinish(int encoderHandle, string label);

    [JSImport("gpuPassSetPipeline", ModuleName)]
    public static partial void GpuPassSetPipeline(int passHandle, int pipelineHandle);

    [JSImport("gpuPassSetBindGroup", ModuleName)]
    public static partial void GpuPassSetBindGroup(int passHandle, int index, int bindGroupHandle, [JSMarshalAs<JSType.MemoryView>] Span<byte> dynamicOffsets);

    [JSImport("gpuPassSetVertexBuffer", ModuleName)]
    public static partial void GpuPassSetVertexBuffer(int passHandle, int slot, int bufferHandle, double offset, double size);

    [JSImport("gpuPassSetIndexBuffer", ModuleName)]
    public static partial void GpuPassSetIndexBuffer(int passHandle, int bufferHandle, string format, double offset, double size);

    [JSImport("gpuRpSetViewport", ModuleName)]
    public static partial void GpuRpSetViewport(int passHandle, float x, float y, float width, float height, float minDepth, float maxDepth);

    [JSImport("gpuRpSetScissorRect", ModuleName)]
    public static partial void GpuRpSetScissorRect(int passHandle, int x, int y, int width, int height);

    [JSImport("gpuRpSetBlendConstant", ModuleName)]
    public static partial void GpuRpSetBlendConstant(int passHandle, double r, double g, double b, double a);

    [JSImport("gpuRpSetStencilReference", ModuleName)]
    public static partial void GpuRpSetStencilReference(int passHandle, int reference);

    [JSImport("gpuPassDraw", ModuleName)]
    public static partial void GpuPassDraw(int passHandle, int vertexCount, int instanceCount, int firstVertex, int firstInstance);

    [JSImport("gpuPassDrawIndexed", ModuleName)]
    public static partial void GpuPassDrawIndexed(int passHandle, int indexCount, int instanceCount, int firstIndex, int baseVertex, int firstInstance);

    [JSImport("gpuRpDrawIndirect", ModuleName)]
    public static partial void GpuRpDrawIndirect(int passHandle, int bufferHandle, double offset);

    [JSImport("gpuRpDrawIndexedIndirect", ModuleName)]
    public static partial void GpuRpDrawIndexedIndirect(int passHandle, int bufferHandle, double offset);

    [JSImport("gpuRpMultiDrawIndirect", ModuleName)]
    public static partial void GpuRpMultiDrawIndirect(int passHandle, int bufferHandle, double offset, int maxCount, int countBufferHandle, double countOffset);

    [JSImport("gpuRpMultiDrawIndexedIndirect", ModuleName)]
    public static partial void GpuRpMultiDrawIndexedIndirect(int passHandle, int bufferHandle, double offset, int maxCount, int countBufferHandle, double countOffset);

    [JSImport("gpuRpExecuteBundles", ModuleName)]
    public static partial void GpuRpExecuteBundles(int passHandle, int[] bundleHandles);

    [JSImport("gpuRpBeginOcclusionQuery", ModuleName)]
    public static partial void GpuRpBeginOcclusionQuery(int passHandle, int queryIndex);

    [JSImport("gpuRpEndOcclusionQuery", ModuleName)]
    public static partial void GpuRpEndOcclusionQuery(int passHandle);

    [JSImport("gpuCpDispatch", ModuleName)]
    public static partial void GpuCpDispatch(int passHandle, int x, int y, int z);

    [JSImport("gpuCpDispatchIndirect", ModuleName)]
    public static partial void GpuCpDispatchIndirect(int passHandle, int bufferHandle, double offset);

    [JSImport("gpuPassEnd", ModuleName)]
    public static partial void GpuPassEnd(int passHandle);

    [JSImport("gpuReplayCommands", ModuleName)]
    public static partial void GpuReplayCommands([JSMarshalAs<JSType.MemoryView>] Span<byte> commands);

    [JSImport("gpuQueueSubmit", ModuleName)]
    public static partial void GpuQueueSubmit(int queueHandle, int[] commandBufferHandles);

    [JSImport("gpuQueueWriteBuffer", ModuleName)]
    public static partial void GpuQueueWriteBuffer(int queueHandle, int bufferHandle, double bufferOffset, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

    [JSImport("gpuQueueWriteTexture", ModuleName)]
    public static partial void GpuQueueWriteTexture(int queueHandle, string descriptorJson, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

    [JSImport("gpuQueueOnSubmittedWorkDone", ModuleName)]
    public static partial Task GpuQueueOnSubmittedWorkDoneAsync(int queueHandle);

    // Canvas
    [JSImport("canvasAttach", ModuleName)]
    public static partial string CanvasAttach(string windowId, string selectorOrId, bool syncDpr);

    [JSImport("canvasGetMetrics", ModuleName)]
    public static partial string CanvasGetMetrics(string windowId);

    [JSImport("canvasSetResizeCallback", ModuleName)]
    public static partial void CanvasSetResizeCallback(
        string windowId,
        [JSMarshalAs<JSType.Function<JSType.String>>] Action<string>? callback);

    [JSImport("canvasSetSize", ModuleName)]
    public static partial void CanvasSetSize(string windowId, int width, int height);

    [JSImport("canvasDetach", ModuleName)]
    public static partial void CanvasDetach(string windowId);

    [JSImport("gpuCanvasConfigure", ModuleName)]
    public static partial void GpuCanvasConfigure(int contextHandle, string descriptorJson);

    [JSImport("gpuCanvasUnconfigure", ModuleName)]
    public static partial void GpuCanvasUnconfigure(int contextHandle);

    [JSImport("gpuCanvasGetCurrentTexture", ModuleName)]
    public static partial string GpuCanvasGetCurrentTexture(int contextHandle);

    [JSImport("gpuCanvasPresent", ModuleName)]
    public static partial void GpuCanvasPresent(int contextHandle);

    // Input / Clipboard
    [JSImport("inputAttach", ModuleName)]
    public static partial void InputAttach(string windowId, string selectorOrId);

    [JSImport("inputDetach", ModuleName)]
    public static partial void InputDetach(string windowId);

    [JSImport("inputDrainJson", ModuleName)]
    public static partial string InputDrainJson();

    [JSImport("inputDrainBin", ModuleName)]
    public static partial int InputDrainBin([JSMarshalAs<JSType.MemoryView>] Span<byte> destination);

    [JSImport("inputSetImeState", ModuleName)]
    public static partial void InputSetImeState(string windowId, bool active, float x, float y, float width, float height);

    [JSImport("inputSetCursor", ModuleName)]
    public static partial void InputSetCursor(string windowId, string cursor);

    [JSImport("inputSetPointerLock", ModuleName)]
    public static partial void InputSetPointerLock(string windowId, bool locked);

    [JSImport("inputTakeRecentPaste", ModuleName)]
    public static partial string? InputTakeRecentPaste(double maxAgeMs);

    [JSImport("clipboardReadText", ModuleName)]
    public static partial Task<string> ClipboardReadTextAsync();

    [JSImport("clipboardWriteText", ModuleName)]
    public static partial Task ClipboardWriteTextAsync(string text);

    // Web Audio
    [JSImport("audioCreate", ModuleName)]
    public static partial int AudioCreate();

    [JSImport("audioGetState", ModuleName)]
    public static partial string AudioGetState(int audioId);

    [JSImport("audioGetSampleRate", ModuleName)]
    public static partial int AudioGetSampleRate(int audioId);

    [JSImport("audioLoadClip", ModuleName)]
    public static partial void AudioLoadClip(int audioId, int clipId, [JSMarshalAs<JSType.MemoryView>] Span<byte> bytes);

    [JSImport("audioUnloadClip", ModuleName)]
    public static partial void AudioUnloadClip(int audioId, int clipId);

    [JSImport("audioPlayVoice", ModuleName)]
    public static partial void AudioPlayVoice(
        int audioId,
        int voiceId,
        int clipId,
        float gain,
        float pitch,
        bool loop,
        float offset,
        bool spatial,
        float posX,
        float posY,
        float posZ,
        float refDistance,
        float maxDistance,
        float rolloff);

    [JSImport("audioUpdateVoice", ModuleName)]
    public static partial void AudioUpdateVoice(
        int audioId,
        int voiceId,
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

    [JSImport("audioStopVoice", ModuleName)]
    public static partial void AudioStopVoice(int audioId, int voiceId);

    [JSImport("audioSetListener", ModuleName)]
    public static partial void AudioSetListener(
        int audioId,
        float px, float py, float pz,
        float fx, float fy, float fz,
        float ux, float uy, float uz,
        float gain);

    [JSImport("audioResume", ModuleName)]
    public static partial void AudioResume(int audioId);

    [JSImport("audioDispose", ModuleName)]
    public static partial void AudioDispose(int audioId);

    // Storage
    [JSImport("storageGet", ModuleName)]
    public static partial Task<string?> StorageGetAsync(string key);

    [JSImport("storageSet", ModuleName)]
    public static partial Task StorageSetAsync(string key, string value);

    [JSImport("storageRemove", ModuleName)]
    public static partial Task StorageRemoveAsync(string key);

    [JSImport("storageKeys", ModuleName)]
    public static partial Task<string> StorageKeysAsync(string prefix);

    // HTTP Fetch
    [JSImport("fetchBegin", ModuleName)]
    public static partial Task<string> FetchBeginAsync(string url, bool noStore);

    [JSImport("fetchRangeBegin", ModuleName)]
    public static partial Task<string> FetchRangeBeginAsync(string url, bool noStore, double start, double endInclusive);

    [JSImport("fetchTakeBytes", ModuleName)]
    public static partial byte[] FetchTakeBytes(int token);

    // Text WASM Sandbox
    [JSImport("textInit", ModuleName)]
    public static partial Task<string> TextInitAsync(string wasmUrl);

    [JSImport("textInitBytes", ModuleName)]
    public static partial Task<string> TextInitBytesAsync(byte[] wasmBytes);

    [JSImport("textVersion", ModuleName)]
    public static partial string TextVersion();

    [JSImport("textLoadFace", ModuleName)]
    public static partial int TextLoadFace([JSMarshalAs<JSType.MemoryView>] Span<byte> bytes, int index, int hinting);

    [JSImport("textFaceUnload", ModuleName)]
    public static partial int TextFaceUnload(int faceHandle);

    [JSImport("textGetInstance", ModuleName)]
    public static partial int TextGetInstance(int face, float wght, float opsz);

    [JSImport("textShape", ModuleName)]
    public static partial int[] TextShape(int inst, [JSMarshalAs<JSType.MemoryView>] Span<byte> utf16Bytes, string features, int script, string lang);

    [JSImport("textShapeInto", ModuleName)]
    public static partial int TextShapeInto(
        int inst,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> utf16Bytes,
        string features,
        int script,
        string lang,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> destination);

    [JSImport("textGlyphFor", ModuleName)]
    public static partial int TextGlyphFor(int inst, int codePoint);

    [JSImport("textScriptFor", ModuleName)]
    public static partial int TextScriptFor(int codePoint);

    [JSImport("textAnalyzeCodepoints", ModuleName)]
    public static partial int TextAnalyzeCodepoints(
        [JSMarshalAs<JSType.MemoryView>] Span<byte> codePointBytes,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> instanceBytes,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> scriptBytes,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> coverageBytes);

    [JSImport("textMetrics", ModuleName)]
    public static partial int[] TextMetrics(int inst);

    [JSImport("textRasterize", ModuleName)]
    public static partial byte[] TextRasterize(int inst, int glyphId, int size26_6, int bin);

    [JSImport("textProbeFace", ModuleName)]
    public static partial int TextProbeFace([JSMarshalAs<JSType.MemoryView>] Span<byte> bytes, int index, int hinting, int testCodePoint);

    [JSImport("textRebuild", ModuleName)]
    public static partial void TextRebuild(bool replay);

    // WebSocket Relay
    [JSImport("relayConnect", ModuleName)]
    public static partial int RelayConnect(
        string url,
        [JSMarshalAs<JSType.Function<JSType.String>>] Action<string> onMessage,
        [JSMarshalAs<JSType.Function<JSType.String>>] Action<string> onState);

    [JSImport("relaySend", ModuleName)]
    public static partial bool RelaySend(int relayId, string json);

    [JSImport("relayClose", ModuleName)]
    public static partial void RelayClose(int relayId);

    // Synchronous JSImport MemoryView calls only read from the caller's span and never mutate it.
    private static Span<byte> AsReadOnlyView(ReadOnlySpan<byte> data) =>
        MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(data), data.Length);

    internal static BrowserEnvironmentInfo ParseEnvInfo(string json) =>
        BrowserHost.ParseEnvironmentInfo(json);

    internal static BrowserCanvasMetrics ParseCanvasMetrics(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new BrowserCanvasMetrics(
            ContextHandle: r.TryGetProperty("contextHandle", out var ch) && ch.TryGetInt32(out var chv) ? chv : 0,
            Width: r.TryGetProperty("width", out var w) && w.TryGetUInt32(out var wv) ? wv : 0,
            Height: r.TryGetProperty("height", out var h) && h.TryGetUInt32(out var hv) ? hv : 0,
            ShownWidth: r.TryGetProperty("shownWidth", out var sw) && sw.TryGetDouble(out var swv) ? swv : 0,
            ScaleFactor: r.TryGetProperty("scaleFactor", out var sf) && sf.TryGetSingle(out var sfv) ? sfv : 1f,
            DevicePixelRatio: r.TryGetProperty("devicePixelRatio", out var dpr) && dpr.TryGetDouble(out var dprv) ? dprv : 1);
    }

    internal static BrowserTextInitResult ParseTextInit(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var version = r.TryGetProperty("version", out var v) ? v.GetString() ?? string.Empty : string.Empty;
        var sha = r.TryGetProperty("sha256", out var s) ? s.GetString() ?? string.Empty : string.Empty;
        return new BrowserTextInitResult(version, sha);
    }

    private static int s_asyncFrameToken;

    /// <summary>
    /// Awaits a Promise-backed rAF timestamp on multithreaded WebAssembly so frame stepping
    /// never runs inside a synchronous JS->C# transition where re-entrant <c>[JSImport]</c> calls fail.
    /// Negative timestamps indicate cancellation via <see cref="CancelFrame"/>.
    /// </summary>
    internal static async Task DispatchFramePromiseAsync(Task<double> frameTask, Action<double> callback)
    {
        try
        {
            var ts = await frameTask.ConfigureAwait(false);
            if (ts >= 0.0) callback(ts);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[icicle] async frame callback failed: {ex.Message}");
        }
    }

    private sealed class DefaultBrowserBridge : IBrowserBridge
    {
        public static readonly DefaultBrowserBridge Instance = new();

        public BrowserEnvironmentInfo GetEnvironmentInfo() => ParseEnvInfo(EnvInfo());
        public double PerfNow() => BrowserInterop.PerfNow();
        public int RequestAnimationFrame(Action<double> callback)
        {
            if (!System.Runtime.CompilerServices.RuntimeFeature.IsMultithreadingSupported)
                return RequestFrame(callback);
            var token = Interlocked.Decrement(ref s_asyncFrameToken);
            if (token >= 0) token = Interlocked.Exchange(ref s_asyncFrameToken, -1);
            _ = DispatchFramePromiseAsync(RequestFrameAsync(token), callback);
            return token;
        }
        public void CancelAnimationFrame(int token) => CancelFrame(token);
        public async Task<byte[]> EncodePngAsync(int width, int height, byte[] rgbaBytes)
        {
            var token = await EncodePngBeginAsync(width, height, rgbaBytes).ConfigureAwait(false);
            return token != 0 ? FetchTakeBytes(token) : [];
        }

        public bool GpuHasNavigator() => BrowserInterop.GpuHasNavigator();
        public string GpuGetPreferredCanvasFormat() => BrowserInterop.GpuGetPreferredCanvasFormat();
        public Task<string> GpuRequestAdapterAsync(bool forceFallback, string powerPreference) =>
            BrowserInterop.GpuRequestAdapterAsync(forceFallback, powerPreference);
        public Task<string> GpuAdapterRequestDeviceAsync(int adapterHandle, string descriptorJson) =>
            BrowserInterop.GpuAdapterRequestDeviceAsync(adapterHandle, descriptorJson);
        public Task<string> GpuDeviceAwaitLostAsync(int deviceHandle) =>
            BrowserInterop.GpuDeviceAwaitLostAsync(deviceHandle);
        public string GpuDeviceDrainErrors(int deviceHandle) => BrowserInterop.GpuDeviceDrainErrors(deviceHandle);
        public void GpuDevicePushErrorScope(int deviceHandle, string filter) =>
            BrowserInterop.GpuDevicePushErrorScope(deviceHandle, filter);
        public Task<string> GpuDevicePopErrorScopeAsync(int deviceHandle) =>
            BrowserInterop.GpuDevicePopErrorScopeAsync(deviceHandle);
        public void GpuDeviceDestroy(int deviceHandle) => BrowserInterop.GpuDeviceDestroy(deviceHandle);
        public void GpuSetLabel(int handle, string label) => BrowserInterop.GpuSetLabel(handle, label);
        public void GpuRelease(int handle) => BrowserInterop.GpuRelease(handle);

        public int GpuDeviceCreateBuffer(int deviceHandle, double size, double usage, bool mappedAtCreation, string label) =>
            BrowserInterop.GpuDeviceCreateBuffer(deviceHandle, size, usage, mappedAtCreation, label);
        public Task GpuBufferMapAsync(int bufferHandle, double mode, double offset, double size) =>
            BrowserInterop.GpuBufferMapAsync(bufferHandle, mode, offset, size);
        public byte[] GpuBufferReadMappedRange(int bufferHandle, double offset, double size) =>
            BrowserInterop.GpuBufferReadMappedRange(bufferHandle, offset, size);
        public void GpuBufferWriteMappedRange(int bufferHandle, double offset, ReadOnlySpan<byte> data) =>
            BrowserInterop.GpuBufferWriteMappedRange(bufferHandle, offset, AsReadOnlyView(data));
        public void GpuBufferUnmap(int bufferHandle) => BrowserInterop.GpuBufferUnmap(bufferHandle);
        public void GpuBufferDestroy(int bufferHandle) => BrowserInterop.GpuBufferDestroy(bufferHandle);

        public int GpuDeviceCreateTexture(int deviceHandle, string descriptorJson) =>
            BrowserInterop.GpuDeviceCreateTexture(deviceHandle, descriptorJson);
        public int GpuTextureCreateView(int textureHandle, string descriptorJson) =>
            BrowserInterop.GpuTextureCreateView(textureHandle, descriptorJson);
        public void GpuTextureDestroy(int textureHandle) => BrowserInterop.GpuTextureDestroy(textureHandle);
        public int GpuDeviceCreateSampler(int deviceHandle, string descriptorJson) =>
            BrowserInterop.GpuDeviceCreateSampler(deviceHandle, descriptorJson);

        public int GpuDeviceCreateBindGroupLayout(int deviceHandle, string descriptorJson) =>
            BrowserInterop.GpuDeviceCreateBindGroupLayout(deviceHandle, descriptorJson);
        public int GpuDeviceCreatePipelineLayout(int deviceHandle, int[] layoutHandles, string label) =>
            BrowserInterop.GpuDeviceCreatePipelineLayout(deviceHandle, layoutHandles, label);
        public int GpuDeviceCreateBindGroup(int deviceHandle, string descriptorJson) =>
            BrowserInterop.GpuDeviceCreateBindGroup(deviceHandle, descriptorJson);
        public int GpuDeviceCreateShaderModule(int deviceHandle, string code, string label) =>
            BrowserInterop.GpuDeviceCreateShaderModule(deviceHandle, code, label);
        public Task<string> GpuShaderGetCompilationInfoAsync(int moduleHandle) =>
            BrowserInterop.GpuShaderGetCompilationInfoAsync(moduleHandle);
        public int GpuDeviceCreateComputePipeline(int deviceHandle, string descriptorJson) =>
            BrowserInterop.GpuDeviceCreateComputePipeline(deviceHandle, descriptorJson);
        public Task<int> GpuDeviceCreateComputePipelineAsync(int deviceHandle, string descriptorJson) =>
            BrowserInterop.GpuDeviceCreateComputePipelineAsync(deviceHandle, descriptorJson);
        public int GpuDeviceCreateRenderPipeline(int deviceHandle, string descriptorJson) =>
            BrowserInterop.GpuDeviceCreateRenderPipeline(deviceHandle, descriptorJson);
        public Task<int> GpuDeviceCreateRenderPipelineAsync(int deviceHandle, string descriptorJson) =>
            BrowserInterop.GpuDeviceCreateRenderPipelineAsync(deviceHandle, descriptorJson);
        public int GpuPipelineGetBindGroupLayout(int pipelineHandle, int index) =>
            BrowserInterop.GpuPipelineGetBindGroupLayout(pipelineHandle, index);
        public int GpuDeviceCreateQuerySet(int deviceHandle, string type, int count, string label) =>
            BrowserInterop.GpuDeviceCreateQuerySet(deviceHandle, type, count, label);
        public void GpuQuerySetDestroy(int querySetHandle) => BrowserInterop.GpuQuerySetDestroy(querySetHandle);
        public int GpuDeviceCreateRenderBundleEncoder(int deviceHandle, string descriptorJson) =>
            BrowserInterop.GpuDeviceCreateRenderBundleEncoder(deviceHandle, descriptorJson);
        public int GpuRbeFinish(int rbeHandle, string label) => BrowserInterop.GpuRbeFinish(rbeHandle, label);

        public int GpuDeviceCreateCommandEncoder(int deviceHandle, string label) =>
            BrowserInterop.GpuDeviceCreateCommandEncoder(deviceHandle, label);
        public int GpuEncoderBeginRenderPass(int encoderHandle, string descriptorJson) =>
            BrowserInterop.GpuEncoderBeginRenderPass(encoderHandle, descriptorJson);
        public int GpuEncoderBeginComputePass(int encoderHandle, string descriptorJson) =>
            BrowserInterop.GpuEncoderBeginComputePass(encoderHandle, descriptorJson);
        public void GpuEncoderCopyBufferToBuffer(int encoderHandle, int src, double srcOffset, int dst, double dstOffset, double size) =>
            BrowserInterop.GpuEncoderCopyBufferToBuffer(encoderHandle, src, srcOffset, dst, dstOffset, size);
        public void GpuEncoderCopyBufferToTexture(int encoderHandle, string descriptorJson) =>
            BrowserInterop.GpuEncoderCopyBufferToTexture(encoderHandle, descriptorJson);
        public void GpuEncoderCopyTextureToBuffer(int encoderHandle, string descriptorJson) =>
            BrowserInterop.GpuEncoderCopyTextureToBuffer(encoderHandle, descriptorJson);
        public void GpuEncoderCopyTextureToTexture(int encoderHandle, string descriptorJson) =>
            BrowserInterop.GpuEncoderCopyTextureToTexture(encoderHandle, descriptorJson);
        public void GpuEncoderClearBuffer(int encoderHandle, int bufferHandle, double offset, double size) =>
            BrowserInterop.GpuEncoderClearBuffer(encoderHandle, bufferHandle, offset, size);
        public void GpuEncoderResolveQuerySet(int encoderHandle, int querySetHandle, int firstQuery, int queryCount, int destination, double destinationOffset) =>
            BrowserInterop.GpuEncoderResolveQuerySet(encoderHandle, querySetHandle, firstQuery, queryCount, destination, destinationOffset);
        public void GpuEncoderPushDebugGroup(int encoderHandle, string label) =>
            BrowserInterop.GpuEncoderPushDebugGroup(encoderHandle, label);
        public void GpuEncoderPopDebugGroup(int encoderHandle) => BrowserInterop.GpuEncoderPopDebugGroup(encoderHandle);
        public void GpuEncoderInsertDebugMarker(int encoderHandle, string label) =>
            BrowserInterop.GpuEncoderInsertDebugMarker(encoderHandle, label);
        public int GpuEncoderFinish(int encoderHandle, string label) =>
            BrowserInterop.GpuEncoderFinish(encoderHandle, label);

        public void GpuPassSetPipeline(int passHandle, int pipelineHandle) =>
            BrowserInterop.GpuPassSetPipeline(passHandle, pipelineHandle);
        public void GpuPassSetBindGroup(int passHandle, int index, int bindGroupHandle, ReadOnlySpan<uint> dynamicOffsets) =>
            BrowserInterop.GpuPassSetBindGroup(passHandle, index, bindGroupHandle, AsReadOnlyView(MemoryMarshal.AsBytes(dynamicOffsets)));
        public void GpuPassSetVertexBuffer(int passHandle, int slot, int bufferHandle, double offset, double size) =>
            BrowserInterop.GpuPassSetVertexBuffer(passHandle, slot, bufferHandle, offset, size);
        public void GpuPassSetIndexBuffer(int passHandle, int bufferHandle, string format, double offset, double size) =>
            BrowserInterop.GpuPassSetIndexBuffer(passHandle, bufferHandle, format, offset, size);
        public void GpuRpSetViewport(int passHandle, float x, float y, float width, float height, float minDepth, float maxDepth) =>
            BrowserInterop.GpuRpSetViewport(passHandle, x, y, width, height, minDepth, maxDepth);
        public void GpuRpSetScissorRect(int passHandle, int x, int y, int width, int height) =>
            BrowserInterop.GpuRpSetScissorRect(passHandle, x, y, width, height);
        public void GpuRpSetBlendConstant(int passHandle, double r, double g, double b, double a) =>
            BrowserInterop.GpuRpSetBlendConstant(passHandle, r, g, b, a);
        public void GpuRpSetStencilReference(int passHandle, int reference) =>
            BrowserInterop.GpuRpSetStencilReference(passHandle, reference);
        public void GpuPassDraw(int passHandle, int vertexCount, int instanceCount, int firstVertex, int firstInstance) =>
            BrowserInterop.GpuPassDraw(passHandle, vertexCount, instanceCount, firstVertex, firstInstance);
        public void GpuPassDrawIndexed(int passHandle, int indexCount, int instanceCount, int firstIndex, int baseVertex, int firstInstance) =>
            BrowserInterop.GpuPassDrawIndexed(passHandle, indexCount, instanceCount, firstIndex, baseVertex, firstInstance);
        public void GpuRpDrawIndirect(int passHandle, int bufferHandle, double offset) =>
            BrowserInterop.GpuRpDrawIndirect(passHandle, bufferHandle, offset);
        public void GpuRpDrawIndexedIndirect(int passHandle, int bufferHandle, double offset) =>
            BrowserInterop.GpuRpDrawIndexedIndirect(passHandle, bufferHandle, offset);
        public void GpuRpMultiDrawIndirect(int passHandle, int bufferHandle, double offset, int maxCount, int countBufferHandle, double countOffset) =>
            BrowserInterop.GpuRpMultiDrawIndirect(passHandle, bufferHandle, offset, maxCount, countBufferHandle, countOffset);
        public void GpuRpMultiDrawIndexedIndirect(int passHandle, int bufferHandle, double offset, int maxCount, int countBufferHandle, double countOffset) =>
            BrowserInterop.GpuRpMultiDrawIndexedIndirect(passHandle, bufferHandle, offset, maxCount, countBufferHandle, countOffset);
        public void GpuRpExecuteBundles(int passHandle, int[] bundleHandles) =>
            BrowserInterop.GpuRpExecuteBundles(passHandle, bundleHandles);
        public void GpuRpBeginOcclusionQuery(int passHandle, int queryIndex) =>
            BrowserInterop.GpuRpBeginOcclusionQuery(passHandle, queryIndex);
        public void GpuRpEndOcclusionQuery(int passHandle) => BrowserInterop.GpuRpEndOcclusionQuery(passHandle);
        public void GpuCpDispatch(int passHandle, int x, int y, int z) =>
            BrowserInterop.GpuCpDispatch(passHandle, x, y, z);
        public void GpuCpDispatchIndirect(int passHandle, int bufferHandle, double offset) =>
            BrowserInterop.GpuCpDispatchIndirect(passHandle, bufferHandle, offset);
        public void GpuPassEnd(int passHandle) => BrowserInterop.GpuPassEnd(passHandle);

        public void GpuReplayCommands(ReadOnlySpan<byte> commands) =>
            BrowserInterop.GpuReplayCommands(AsReadOnlyView(commands));

        public void GpuQueueSubmit(int queueHandle, int[] commandBufferHandles) =>
            BrowserInterop.GpuQueueSubmit(queueHandle, commandBufferHandles);
        public void GpuQueueWriteBuffer(int queueHandle, int bufferHandle, double bufferOffset, ReadOnlySpan<byte> data) =>
            BrowserInterop.GpuQueueWriteBuffer(queueHandle, bufferHandle, bufferOffset, AsReadOnlyView(data));
        public void GpuQueueWriteTexture(int queueHandle, string descriptorJson, ReadOnlySpan<byte> data) =>
            BrowserInterop.GpuQueueWriteTexture(queueHandle, descriptorJson, AsReadOnlyView(data));
        public Task GpuQueueOnSubmittedWorkDoneAsync(int queueHandle) =>
            BrowserInterop.GpuQueueOnSubmittedWorkDoneAsync(queueHandle);

        public BrowserCanvasMetrics CanvasAttach(string windowId, string selectorOrId, bool syncDpr) =>
            ParseCanvasMetrics(BrowserInterop.CanvasAttach(windowId, selectorOrId, syncDpr));
        public BrowserCanvasMetrics CanvasGetMetrics(string windowId) =>
            ParseCanvasMetrics(BrowserInterop.CanvasGetMetrics(windowId));
        public void CanvasSetResizeCallback(string windowId, Action<BrowserCanvasMetrics>? onResize) =>
            BrowserInterop.CanvasSetResizeCallback(windowId, onResize is null ? null : json => onResize(ParseCanvasMetrics(json)));
        public void CanvasSetSize(string windowId, int width, int height) =>
            BrowserInterop.CanvasSetSize(windowId, width, height);
        public void CanvasDetach(string windowId) => BrowserInterop.CanvasDetach(windowId);
        public void GpuCanvasConfigure(int contextHandle, string descriptorJson) =>
            BrowserInterop.GpuCanvasConfigure(contextHandle, descriptorJson);
        public void GpuCanvasUnconfigure(int contextHandle) => BrowserInterop.GpuCanvasUnconfigure(contextHandle);
        public string GpuCanvasGetCurrentTexture(int contextHandle) =>
            BrowserInterop.GpuCanvasGetCurrentTexture(contextHandle);
        public void GpuCanvasPresent(int contextHandle) => BrowserInterop.GpuCanvasPresent(contextHandle);

        public void InputAttach(string windowId, string selectorOrId) =>
            BrowserInterop.InputAttach(windowId, selectorOrId);
        public void InputDetach(string windowId) => BrowserInterop.InputDetach(windowId);
        public string InputDrainJson() => BrowserInterop.InputDrainJson();
        public int InputDrainBin(Span<byte> destination) => BrowserInterop.InputDrainBin(destination);
        public void InputSetImeState(string windowId, bool active, float x, float y, float width, float height) =>
            BrowserInterop.InputSetImeState(windowId, active, x, y, width, height);
        public void InputSetCursor(string windowId, string cursor) => BrowserInterop.InputSetCursor(windowId, cursor);
        public void InputSetPointerLock(string windowId, bool locked) =>
            BrowserInterop.InputSetPointerLock(windowId, locked);
        public string? InputTakeRecentPaste(double maxAgeMs) => BrowserInterop.InputTakeRecentPaste(maxAgeMs);
        public Task<string> ClipboardReadTextAsync() => BrowserInterop.ClipboardReadTextAsync();
        public Task ClipboardWriteTextAsync(string text) => BrowserInterop.ClipboardWriteTextAsync(text);

        public int AudioCreate() => BrowserInterop.AudioCreate();
        public string AudioGetState(int audioId) => BrowserInterop.AudioGetState(audioId);
        public int AudioGetSampleRate(int audioId) => BrowserInterop.AudioGetSampleRate(audioId);
        public void AudioLoadClip(int audioId, int clipId, ReadOnlySpan<byte> bytes) =>
            BrowserInterop.AudioLoadClip(audioId, clipId, AsReadOnlyView(bytes));
        public void AudioUnloadClip(int audioId, int clipId) => BrowserInterop.AudioUnloadClip(audioId, clipId);
        public void AudioPlayVoice(
            int audioId, int voiceId, int clipId, float gain, float pitch, bool loop, float offset, bool spatial,
            float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) =>
            BrowserInterop.AudioPlayVoice(
                audioId, voiceId, clipId, gain, pitch, loop, offset, spatial,
                posX, posY, posZ, refDistance, maxDistance, rolloff);
        public void AudioUpdateVoice(
            int audioId, int voiceId, float gain, float pitch, bool loop, bool spatial,
            float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) =>
            BrowserInterop.AudioUpdateVoice(
                audioId, voiceId, gain, pitch, loop, spatial,
                posX, posY, posZ, refDistance, maxDistance, rolloff);
        public void AudioStopVoice(int audioId, int voiceId) => BrowserInterop.AudioStopVoice(audioId, voiceId);
        public void AudioSetListener(
            int audioId,
            float px, float py, float pz,
            float fx, float fy, float fz,
            float ux, float uy, float uz,
            float gain) =>
            BrowserInterop.AudioSetListener(audioId, px, py, pz, fx, fy, fz, ux, uy, uz, gain);
        public void AudioResume(int audioId) => BrowserInterop.AudioResume(audioId);
        public void AudioDispose(int audioId) => BrowserInterop.AudioDispose(audioId);

        public Task<string?> StorageGetAsync(string key) => BrowserInterop.StorageGetAsync(key);
        public Task StorageSetAsync(string key, string value) => BrowserInterop.StorageSetAsync(key, value);
        public Task StorageRemoveAsync(string key) => BrowserInterop.StorageRemoveAsync(key);
        public Task<string> StorageKeysJsonAsync(string prefix) => BrowserInterop.StorageKeysAsync(prefix);

        public async Task<BrowserFetchResult> FetchAsync(string url, bool noStore, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return FinishFetch(await FetchBeginAsync(url, noStore).ConfigureAwait(false), cancellationToken);
        }

        public async Task<BrowserFetchResult> FetchRangeAsync(
            string url,
            long start,
            long endInclusive,
            bool noStore = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return FinishFetch(await FetchRangeBeginAsync(url, noStore, start, endInclusive).ConfigureAwait(false), cancellationToken);
        }

        private static BrowserFetchResult FinishFetch(string metaJson, CancellationToken cancellationToken)
        {
            int status;
            string statusText;
            string contentType;
            int token;
            using (var doc = JsonDocument.Parse(metaJson))
            {
                var r = doc.RootElement;
                status = r.GetProperty("status").GetInt32();
                statusText = r.TryGetProperty("statusText", out var st) ? st.GetString() ?? string.Empty : string.Empty;
                contentType = r.TryGetProperty("contentType", out var ct) ? ct.GetString() ?? string.Empty : string.Empty;
                token = r.TryGetProperty("token", out var tk) ? tk.GetInt32() : 0;
            }
            var bytes = token != 0 ? FetchTakeBytes(token) : [];
            cancellationToken.ThrowIfCancellationRequested();
            return new BrowserFetchResult(status, statusText, contentType, bytes);
        }

        public async Task<BrowserTextInitResult> TextInitAsync(string wasmUrl) =>
            ParseTextInit(await BrowserInterop.TextInitAsync(wasmUrl).ConfigureAwait(false));
        public async Task<BrowserTextInitResult> TextInitBytesAsync(byte[] wasmBytes) =>
            ParseTextInit(await BrowserInterop.TextInitBytesAsync(wasmBytes).ConfigureAwait(false));
        public string TextVersion() => BrowserInterop.TextVersion();
        public int TextLoadFace(ReadOnlySpan<byte> bytes, int index, int hinting) =>
            BrowserInterop.TextLoadFace(AsReadOnlyView(bytes), index, hinting);
        public void TextUnloadFace(int face) => _ = BrowserInterop.TextFaceUnload(face);
        public int TextGetInstance(int face, float wght, float opsz) =>
            BrowserInterop.TextGetInstance(face, wght, opsz);
        public int[] TextShape(int inst, ReadOnlySpan<char> text, string features, int script, string lang) =>
            BrowserInterop.TextShape(inst, AsReadOnlyView(MemoryMarshal.AsBytes(text)), features, script, lang);
        public int TextShapeInto(int inst, ReadOnlySpan<char> text, string features, int script, string lang, Span<int> destination) =>
            BrowserInterop.TextShapeInto(
                inst,
                AsReadOnlyView(MemoryMarshal.AsBytes(text)),
                features,
                script,
                lang,
                MemoryMarshal.AsBytes(destination));
        public int TextGlyphFor(int inst, int codePoint) => BrowserInterop.TextGlyphFor(inst, codePoint);
        public int TextScriptFor(int codePoint) => BrowserInterop.TextScriptFor(codePoint);
        public int TextAnalyzeCodePoints(ReadOnlySpan<uint> codePoints, ReadOnlySpan<int> instances, Span<uint> scripts, Span<byte> coverage) =>
            BrowserInterop.TextAnalyzeCodepoints(
                AsReadOnlyView(MemoryMarshal.AsBytes(codePoints)),
                AsReadOnlyView(MemoryMarshal.AsBytes(instances)),
                MemoryMarshal.AsBytes(scripts),
                coverage);
        public int[] TextMetrics(int inst) => BrowserInterop.TextMetrics(inst);
        public byte[] TextRasterize(int inst, int glyphId, int size26_6, int bin) =>
            BrowserInterop.TextRasterize(inst, glyphId, size26_6, bin);
        public int TextProbeFace(ReadOnlySpan<byte> bytes, int index, int hinting, int testCodePoint) =>
            BrowserInterop.TextProbeFace(AsReadOnlyView(bytes), index, hinting, testCodePoint);
        public void TextRebuild(bool replay) => BrowserInterop.TextRebuild(replay);

        public int RelayConnect(string url, Action<string> onMessage, Action<string> onState) =>
            BrowserInterop.RelayConnect(url, onMessage, onState);
        public bool RelaySend(int relayId, string json) => BrowserInterop.RelaySend(relayId, json);
        public void RelayClose(int relayId) => BrowserInterop.RelayClose(relayId);
    }
}
