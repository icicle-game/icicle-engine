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
    int RequestAnimationFrame(Action<double> callback);
    void CancelAnimationFrame(int token);
    Task<byte[]> EncodePngAsync(int width, int height, byte[] rgbaBytes);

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
    int GpuEncoderBeginRenderPass(int encoderHandle, string descriptorJson);
    int GpuEncoderBeginComputePass(int encoderHandle, string descriptorJson);
    void GpuEncoderCopyBufferToBuffer(int encoderHandle, int src, double srcOffset, int dst, double dstOffset, double size);
    void GpuEncoderCopyBufferToTexture(int encoderHandle, string descriptorJson);
    void GpuEncoderCopyTextureToBuffer(int encoderHandle, string descriptorJson);
    void GpuEncoderCopyTextureToTexture(int encoderHandle, string descriptorJson);
    void GpuEncoderClearBuffer(int encoderHandle, int bufferHandle, double offset, double size);
    void GpuEncoderResolveQuerySet(int encoderHandle, int querySetHandle, int firstQuery, int queryCount, int destination, double destinationOffset);
    void GpuEncoderPushDebugGroup(int encoderHandle, string label);
    void GpuEncoderPopDebugGroup(int encoderHandle);
    void GpuEncoderInsertDebugMarker(int encoderHandle, string label);
    int GpuEncoderFinish(int encoderHandle, string label);

    void GpuPassSetPipeline(int passHandle, int pipelineHandle);
    void GpuPassSetBindGroup(int passHandle, int index, int bindGroupHandle, ReadOnlySpan<uint> dynamicOffsets);
    void GpuPassSetVertexBuffer(int passHandle, int slot, int bufferHandle, double offset, double size);
    void GpuPassSetIndexBuffer(int passHandle, int bufferHandle, string format, double offset, double size);
    void GpuRpSetViewport(int passHandle, float x, float y, float width, float height, float minDepth, float maxDepth);
    void GpuRpSetScissorRect(int passHandle, int x, int y, int width, int height);
    void GpuRpSetBlendConstant(int passHandle, double r, double g, double b, double a);
    void GpuRpSetStencilReference(int passHandle, int reference);
    void GpuPassDraw(int passHandle, int vertexCount, int instanceCount, int firstVertex, int firstInstance);
    void GpuPassDrawIndexed(int passHandle, int indexCount, int instanceCount, int firstIndex, int baseVertex, int firstInstance);
    void GpuRpDrawIndirect(int passHandle, int bufferHandle, double offset);
    void GpuRpDrawIndexedIndirect(int passHandle, int bufferHandle, double offset);
    void GpuRpMultiDrawIndirect(int passHandle, int bufferHandle, double offset, int maxCount, int countBufferHandle, double countOffset);
    void GpuRpMultiDrawIndexedIndirect(int passHandle, int bufferHandle, double offset, int maxCount, int countBufferHandle, double countOffset);
    void GpuRpExecuteBundles(int passHandle, int[] bundleHandles);
    void GpuRpBeginOcclusionQuery(int passHandle, int queryIndex);
    void GpuRpEndOcclusionQuery(int passHandle);
    void GpuCpDispatch(int passHandle, int x, int y, int z);
    void GpuCpDispatchIndirect(int passHandle, int bufferHandle, double offset);
    void GpuPassEnd(int passHandle);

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
    string InputDrainJson();
    int InputDrainBin(Span<byte> destination) => int.MinValue;
    void InputSetImeState(string windowId, bool active, float x, float y, float width, float height);
    void InputSetCursor(string windowId, string cursor);
    void InputSetPointerLock(string windowId, bool locked);
    string? InputTakeRecentPaste(double maxAgeMs);
    Task<string> ClipboardReadTextAsync();
    Task ClipboardWriteTextAsync(string text);

    int AudioCreate();
    string AudioGetState(int audioId);
    int AudioGetSampleRate(int audioId);
    void AudioLoadClip(int audioId, int clipId, ReadOnlySpan<byte> bytes);
    void AudioUnloadClip(int audioId, int clipId);
    void AudioPlayVoice(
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
    Task StorageRemoveAsync(string key);
    Task<string> StorageKeysJsonAsync(string prefix);

    Task<BrowserFetchResult> FetchAsync(string url, bool noStore, CancellationToken cancellationToken = default);
    Task<BrowserFetchResult> FetchRangeAsync(
        string url,
        long start,
        long endInclusive,
        bool noStore = false,
        CancellationToken cancellationToken = default) =>
        FetchAsync(url, noStore, cancellationToken);

    Task<BrowserTextInitResult> TextInitAsync(string wasmUrl);
    Task<BrowserTextInitResult> TextInitBytesAsync(byte[] wasmBytes);
    string TextVersion();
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

    int RelayConnect(string url, Action<string> onMessage, Action<string> onState);
    bool RelaySend(int relayId, string json);
    void RelayClose(int relayId);
}
