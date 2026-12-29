namespace Icicle.Host.Browser;

public readonly record struct BrowserEnvironmentInfo(
    bool CrossOriginIsolated,
    int HardwareConcurrency,
    bool HasWorker,
    bool HasGpu,
    double TimeOrigin,
    double DevicePixelRatio,
    bool IsWorker = false);

public readonly record struct BrowserCanvasMetrics(
    int ContextHandle,
    uint Width,
    uint Height,
    double ShownWidth,
    float ScaleFactor,
    double DevicePixelRatio);

public readonly record struct BrowserFetchResult(
    int Status,
    string StatusText,
    string ContentType,
    byte[] Bytes);

public readonly record struct BrowserTextInitResult(
    string Version,
    string Sha256);

/// <summary>
/// Testable abstraction over the ES module bridge (<c>icicle-browser.js</c>).
/// In <c>browser-wasm</c> production runs, <see cref="BrowserInterop.CreateBridge"/> delegates to <c>[JSImport]</c>.
/// </summary>
public interface IBrowserBridge
{
    BrowserEnvironmentInfo GetEnvironmentInfo();
    double PerfNow();
    void RequestAnimationFrame(Action<double> callback);

    bool GpuHasNavigator();
    string GpuGetPreferredCanvasFormat();
    Task<string> GpuRequestAdapterAsync(bool forceFallback, string powerPreference);
    Task<string> GpuAdapterRequestDeviceAsync(int adapterHandle, string descriptorJson);
    Task<string> GpuDeviceAwaitLostAsync(int deviceHandle);
    string GpuDeviceDrainErrors(int deviceHandle);
    void GpuDevicePushErrorScope(int deviceHandle, string filter);
    Task<string> GpuDevicePopErrorScopeAsync(int deviceHandle);
    void GpuDeviceDestroy(int deviceHandle);
    void GpuSetLabel(int handle, string label);
    void GpuRelease(int handle);

    int GpuDeviceCreateBuffer(int deviceHandle, double size, double usage, bool mappedAtCreation, string label);
    Task GpuBufferMapAsync(int bufferHandle, double mode, double offset, double size);
    byte[] GpuBufferReadMappedRange(int bufferHandle, double offset, double size);
    void GpuBufferWriteMappedRange(int bufferHandle, double offset, ReadOnlySpan<byte> data);
    void GpuBufferUnmap(int bufferHandle);
    void GpuBufferDestroy(int bufferHandle);

    int GpuDeviceCreateTexture(int deviceHandle, string descriptorJson);
    int GpuTextureCreateView(int textureHandle, string descriptorJson);
    void GpuTextureDestroy(int textureHandle);
    int GpuDeviceCreateSampler(int deviceHandle, string descriptorJson);

    int GpuDeviceCreateBindGroupLayout(int deviceHandle, string descriptorJson);
    int GpuDeviceCreatePipelineLayout(int deviceHandle, int[] layoutHandles, string label);
    int GpuDeviceCreateBindGroup(int deviceHandle, string descriptorJson);
    int GpuDeviceCreateShaderModule(int deviceHandle, string code, string label);
    Task<string> GpuShaderGetCompilationInfoAsync(int moduleHandle);
    int GpuDeviceCreateComputePipeline(int deviceHandle, string descriptorJson);
    Task<int> GpuDeviceCreateComputePipelineAsync(int deviceHandle, string descriptorJson);
    int GpuDeviceCreateRenderPipeline(int deviceHandle, string descriptorJson);
    Task<int> GpuDeviceCreateRenderPipelineAsync(int deviceHandle, string descriptorJson);
    int GpuPipelineGetBindGroupLayout(int pipelineHandle, int index);
    int GpuDeviceCreateQuerySet(int deviceHandle, string type, int count, string label);
    void GpuQuerySetDestroy(int querySetHandle);
    int GpuDeviceCreateRenderBundleEncoder(int deviceHandle, string descriptorJson);
    int GpuRbeFinish(int rbeHandle, string label);

    int GpuDeviceCreateCommandEncoder(int deviceHandle, string label);
    int GpuEncoderFinish(int encoderHandle, string label);

    void GpuReplayCommands(ReadOnlySpan<byte> commands);

    void GpuQueueSubmit(int queueHandle, int[] commandBufferHandles);
    void GpuQueueWriteBuffer(int queueHandle, int bufferHandle, double bufferOffset, ReadOnlySpan<byte> data);
    void GpuQueueWriteTexture(int queueHandle, string descriptorJson, ReadOnlySpan<byte> data);
    Task GpuQueueOnSubmittedWorkDoneAsync(int queueHandle);

    BrowserCanvasMetrics CanvasAttach(string windowId, string selectorOrId, bool syncDpr);
    BrowserCanvasMetrics CanvasGetMetrics(string windowId);
    void CanvasSetResizeCallback(string windowId, Action<BrowserCanvasMetrics>? onResize) { }
    void CanvasSetSize(string windowId, int width, int height);
    void CanvasDetach(string windowId);
    void GpuCanvasConfigure(int contextHandle, string descriptorJson);
    void GpuCanvasUnconfigure(int contextHandle);
    string GpuCanvasGetCurrentTexture(int contextHandle);
    void GpuCanvasPresent(int contextHandle) { }

    void InputAttach(string windowId, string selectorOrId);
    void InputDetach(string windowId);
    /// <summary>
    /// Moves the queued input records to <paramref name="destination"/> and returns their length in bytes. When they do not
    /// fit it keeps them and returns the negated length they need.
    /// </summary>
    int InputDrainBin(Span<byte> destination);
    /// <param name="latin">Typed on the canvas, without an input method.</param>
    void InputSetImeState(string windowId, bool active, float x, float y, float width, float height, bool latin);
    void InputSetCursor(string windowId, string cursor);
    void InputSetPointerLock(string windowId, bool locked);
    /// <summary>The text of a Ctrl+V pressed just now, once, or null.</summary>
    string? InputTakeRecentPaste();
    Task<string> ClipboardReadTextAsync();
    Task ClipboardWriteTextAsync(string text);

    int AudioCreate();
    string AudioGetState(int audioId);
    int AudioGetSampleRate(int audioId);
    void AudioLoadClip(int audioId, int clipId, ReadOnlySpan<byte> bytes);

    /// <summary>The next failed decode as "clipId error", or null.</summary>
    string? AudioTakeClipFailure(int audioId);
    void AudioUnloadClip(int audioId, int clipId);

    /// <summary>False when the clip is not loaded.</summary>
    bool AudioPlayVoice(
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
    void AudioUpdateVoice(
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
    void AudioStopVoice(int audioId, int voiceId);
    void AudioSetListener(
        int audioId,
        float px, float py, float pz,
        float fx, float fy, float fz,
        float ux, float uy, float uz,
        float gain);
    void AudioResume(int audioId);
    void AudioDispose(int audioId);

    Task<string?> StorageGetAsync(string key);
    Task StorageSetAsync(string key, string value);
    async Task<bool> StorageTryReplaceAsync(string key, string? expected, string value, string? backupKey)
    {
        if (await StorageGetAsync(key).ConfigureAwait(false) != expected) return false;
        if (backupKey is not null && expected is not null) await StorageSetAsync(backupKey, expected).ConfigureAwait(false);
        await StorageSetAsync(key, value).ConfigureAwait(false);
        return true;
    }
    Task StorageRemoveAsync(string key);
    Task<string> StorageKeysJsonAsync(string prefix);

    Task<BrowserFetchResult> FetchAsync(string url, CancellationToken cancellationToken = default);
    Task<BrowserFetchResult> FetchRangeAsync(
        string url,
        long start,
        long endInclusive,
        CancellationToken cancellationToken = default) =>
        FetchAsync(url, cancellationToken);

    Task<BrowserTextInitResult> TextInitAsync(string wasmUrl);
    Task<BrowserTextInitResult> TextInitBytesAsync(byte[] wasmBytes);
    int TextLoadFace(ReadOnlySpan<byte> bytes, int index, int hinting);
    void TextUnloadFace(int face) { }
    int TextGetInstance(int face, float wght, float opsz);
    int[] TextShape(int inst, ReadOnlySpan<char> text, string features, int script, string lang);
    int TextShapeInto(int inst, ReadOnlySpan<char> text, string features, int script, string lang, Span<int> destination)
    {
        var raw = TextShape(inst, text, features, script, lang);
        var count = raw.Length / 5;
        var toCopy = Math.Min(count, destination.Length / 5) * 5;
        if (toCopy > 0)
            raw.AsSpan(0, toCopy).CopyTo(destination);
        return count;
    }
    int TextGlyphFor(int inst, int codePoint);
    int TextScriptFor(int codePoint);
    int TextAnalyzeCodePoints(ReadOnlySpan<uint> codePoints, ReadOnlySpan<int> instances, Span<uint> scripts, Span<byte> coverage)
    {
        for (var c = 0; c < codePoints.Length; c++)
        {
            var cp = unchecked((int)codePoints[c]);
            if (!scripts.IsEmpty)
                scripts[c] = unchecked((uint)TextScriptFor(cp));
            if (!coverage.IsEmpty && !instances.IsEmpty)
            {
                var row = c * instances.Length;
                for (var i = 0; i < instances.Length; i++)
                    coverage[row + i] = TextGlyphFor(instances[i], cp) != 0 ? (byte)1 : (byte)0;
            }
        }
        return 0;
    }
    int[] TextMetrics(int inst);
    byte[] TextRasterize(int inst, int glyphId, int size26_6, int bin);
    int TextProbeFace(ReadOnlySpan<byte> bytes, int index, int hinting, int testCodePoint);
    void TextRebuild(bool replay);
}
