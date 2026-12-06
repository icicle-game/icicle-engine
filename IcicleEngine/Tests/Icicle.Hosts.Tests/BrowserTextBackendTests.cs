using Icicle.Host.Browser;
using Icicle.Text;

namespace Icicle.Hosts.Tests;

public sealed class BrowserTextBackendTests
{
    [Fact]
    public async Task UnloadFaceForwardsNonNegativeHandleSkipsNegativeAndWrapsTrap()
    {
        var bridge = new RecordingTextBridge();
        ITextRasterBackend backend = await BrowserTextBackend.LoadAsync(bridge);

        backend.UnloadFace(-1);
        backend.UnloadFace(-42);
        Assert.Empty(bridge.UnloadedFaces);

        backend.UnloadFace(0);
        backend.UnloadFace(3);
        Assert.Equal([0, 3], bridge.UnloadedFaces);

        bridge.ThrowTrap = true;
        var ex = Assert.Throws<TextBackendTrapException>(() => backend.UnloadFace(1));
        Assert.Contains("unreachable", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShapeIntoWritesDirectBufferHandlesTruncationLargePoolAndDefaults()
    {
        var bridge = new RecordingTextBridge
        {
            ShapeRaw = [10, 0, 500, 1, -2, 20, 1, 600, 3, 4, 30, 2, 700, 0, 0],
        };
        ITextRasterBackend backend = await BrowserTextBackend.LoadAsync(bridge);

        // Empty text skips bridge entirely.
        var dst = new ShapedGlyph[4];
        Assert.Equal(0, backend.ShapeInto(7, ReadOnlySpan<char>.Empty, "kern", 0, "en", dst));
        Assert.Equal(0, bridge.ShapeIntoCalls);

        // Exact/oversized destination receives all 3 glyphs without invoking TextShape.
        var count = backend.ShapeInto(7, "abc", null!, 0x4C61746Eu, null!, dst);
        Assert.Equal(3, count);
        Assert.Equal(1, bridge.ShapeIntoCalls);
        Assert.Equal(0, bridge.ShapeCalls);
        Assert.Equal(string.Empty, bridge.LastFeatures);
        Assert.Equal("en", bridge.LastLang);
        Assert.Equal(new ShapedGlyph(7, 10, 0, 500, 1, -2), dst[0]);
        Assert.Equal(new ShapedGlyph(7, 20, 1, 600, 3, 4), dst[1]);
        Assert.Equal(new ShapedGlyph(7, 30, 2, 700, 0, 0), dst[2]);

        // Under-capacity destination receives prefix and returns total glyph count.
        var small = new ShapedGlyph[2];
        Assert.Equal(3, backend.ShapeInto(7, "abc", "tnum", 0, "fr", small));
        Assert.Equal(new ShapedGlyph(7, 10, 0, 500, 1, -2), small[0]);
        Assert.Equal(new ShapedGlyph(7, 20, 1, 600, 3, 4), small[1]);

        // Empty destination returns total glyph count without writing.
        Assert.Equal(3, backend.ShapeInto(7, "abc", "", 0, "en", Span<ShapedGlyph>.Empty));

        // Large destination exercises pooled backing buffer (> 256 glyphs).
        var large = new ShapedGlyph[300];
        Assert.Equal(3, backend.ShapeInto(7, "abc", "", 0, "en", large));
        Assert.Equal(new ShapedGlyph(7, 30, 2, 700, 0, 0), large[2]);

        // Negative bridge count maps to 0.
        bridge.ShapeIntoReturnOverride = -1;
        Assert.Equal(0, backend.ShapeInto(7, "abc", "", 0, "en", dst));
        bridge.ShapeIntoReturnOverride = null;

        bridge.ThrowTrap = true;
        Assert.Throws<TextBackendTrapException>(() => backend.ShapeInto(7, "abc", "", 0, "en", dst));
    }

    [Fact]
    public async Task AnalyzeCodePointsBatchesSingleCallSlicesOversizedSpansValidatesAndWrapsTrap()
    {
        var bridge = new RecordingTextBridge();
        ITextRasterBackend backend = await BrowserTextBackend.LoadAsync(bridge);

        uint[] cps = [0x41u, 0x03B1u, 0x4E2Du];
        int[] insts = [2, 5];

        // Empty codePoints is a no-op.
        backend.AnalyzeCodePoints([], insts, new uint[3], new byte[6]);
        Assert.Equal(0, bridge.AnalyzeCalls);

        // Short output spans fail eagerly before calling bridge.
        Assert.Throws<ArgumentException>(() => backend.AnalyzeCodePoints(cps, insts, new uint[2], []));
        Assert.Throws<ArgumentException>(() => backend.AnalyzeCodePoints(cps, insts, [], new byte[5]));
        Assert.Equal(0, bridge.AnalyzeCalls);

        // Oversized pooled spans are sliced to exact active length in a single bridge call.
        var scripts = new uint[8];
        var coverage = new byte[16];
        backend.AnalyzeCodePoints(cps, insts, scripts, coverage);
        Assert.Equal(1, bridge.AnalyzeCalls);
        Assert.Equal(3, bridge.LastAnalyzeScriptsLength);
        Assert.Equal(6, bridge.LastAnalyzeCoverageLength);
        Assert.Equal([0x1041u, 0x13B1u, 0x5E2Du], scripts[..3]);
        Assert.Equal([1, 0, 0, 1, 1, 1], coverage[..6]);

        // Scripts-only call passes empty coverage span.
        var scriptsOnly = new uint[3];
        backend.AnalyzeCodePoints(cps, [], scriptsOnly, []);
        Assert.Equal(3, bridge.LastAnalyzeScriptsLength);
        Assert.Equal(0, bridge.LastAnalyzeCoverageLength);

        // Coverage with empty instances passes empty coverage span.
        backend.AnalyzeCodePoints(cps, [], [], new byte[4]);
        Assert.Equal(0, bridge.LastAnalyzeCoverageLength);

        // Non-zero error code throws InvalidOperationException.
        bridge.AnalyzeReturnCode = -1;
        Assert.Throws<InvalidOperationException>(() => backend.AnalyzeCodePoints(cps, insts, scripts, coverage));
        bridge.AnalyzeReturnCode = 0;

        bridge.ThrowTrap = true;
        Assert.Throws<TextBackendTrapException>(() => backend.AnalyzeCodePoints(cps, insts, scripts, coverage));
    }

    [Fact]
    public async Task DefaultBridgeMethodsFallBackToLegacyTextMethods()
    {
        var bridge = new LegacyOnlyTextBridge();
        ITextRasterBackend backend = await BrowserTextBackend.LoadAsync(bridge);

        backend.UnloadFace(0); // default no-op

        var dst = new ShapedGlyph[1];
        var total = backend.ShapeInto(4, "xy", "kern", 0, "en", dst);
        Assert.Equal(2, total);
        Assert.Equal(new ShapedGlyph(4, 11, 0, 500, 0, 0), dst[0]);

        var scripts = new uint[2];
        var coverage = new byte[2];
        backend.AnalyzeCodePoints([0x41u, 0x0u], [4], scripts, coverage);
        Assert.Equal([0x4C61746Eu, 0x4C61746Eu], scripts);
        Assert.Equal([1, 0], coverage);
    }

    private sealed class RecordingTextBridge : BaseStubBridge, IBrowserBridge
    {
        public List<int> UnloadedFaces { get; } = [];
        public int[] ShapeRaw { get; set; } = [];
        public int? ShapeIntoReturnOverride { get; set; }
        public int ShapeCalls { get; private set; }
        public int ShapeIntoCalls { get; private set; }
        public string LastFeatures { get; private set; } = string.Empty;
        public string LastLang { get; private set; } = string.Empty;
        public int AnalyzeCalls { get; private set; }
        public int LastAnalyzeScriptsLength { get; private set; }
        public int LastAnalyzeCoverageLength { get; private set; }
        public int AnalyzeReturnCode { get; set; }
        public bool ThrowTrap { get; set; }

        public void TextUnloadFace(int face)
        {
            MaybeTrap();
            UnloadedFaces.Add(face);
        }

        public override int[] TextShape(int inst, ReadOnlySpan<char> text, string features, int script, string lang)
        {
            ShapeCalls++;
            MaybeTrap();
            return ShapeRaw;
        }

        public int TextShapeInto(int inst, ReadOnlySpan<char> text, string features, int script, string lang, Span<int> destination)
        {
            ShapeIntoCalls++;
            LastFeatures = features;
            LastLang = lang;
            MaybeTrap();
            if (ShapeIntoReturnOverride is { } forced)
                return forced;
            var total = ShapeRaw.Length / 5;
            var toCopy = Math.Min(total, destination.Length / 5) * 5;
            if (toCopy > 0)
                ShapeRaw.AsSpan(0, toCopy).CopyTo(destination);
            return total;
        }

        public int TextAnalyzeCodePoints(ReadOnlySpan<uint> codePoints, ReadOnlySpan<int> instances, Span<uint> scripts, Span<byte> coverage)
        {
            AnalyzeCalls++;
            LastAnalyzeScriptsLength = scripts.Length;
            LastAnalyzeCoverageLength = coverage.Length;
            MaybeTrap();
            if (AnalyzeReturnCode < 0)
                return AnalyzeReturnCode;
            for (var c = 0; c < codePoints.Length; c++)
            {
                if (!scripts.IsEmpty)
                    scripts[c] = codePoints[c] + 0x1000u;
                if (!coverage.IsEmpty && !instances.IsEmpty)
                {
                    var row = c * instances.Length;
                    for (var i = 0; i < instances.Length; i++)
                        coverage[row + i] = ((c == 2) || ((c + i) % 2 == 0)) ? (byte)1 : (byte)0;
                }
            }
            return 0;
        }

        private void MaybeTrap()
        {
            if (ThrowTrap)
                throw new InvalidOperationException("ICICLE_WASM_TRAP:unreachable");
        }
    }

    private sealed class LegacyOnlyTextBridge : BaseStubBridge
    {
        public override int TextGetInstance(int face, float wght, float opsz) => 4;
        public override int[] TextShape(int inst, ReadOnlySpan<char> text, string features, int script, string lang) =>
            [11, 0, 500, 0, 0, 12, 1, 520, 0, 0];
        public override int TextGlyphFor(int inst, int codePoint) => codePoint == 0 ? 0 : 11;
        public override int TextScriptFor(int codePoint) => 0x4C61746E;
    }

    private abstract class BaseStubBridge : IBrowserBridge
    {
        public Task<BrowserTextInitResult> TextInitAsync(string wasmUrl) =>
            Task.FromResult(new BrowserTextInitResult("freetype 2.15.0; harfbuzz 15.1.0", "abc"));
        public Task<BrowserTextInitResult> TextInitBytesAsync(byte[] wasmBytes) => TextInitAsync(string.Empty);
        public string TextVersion() => "freetype 2.15.0; harfbuzz 15.1.0";
        public int TextLoadFace(ReadOnlySpan<byte> bytes, int index, int hinting) => 0;
        public virtual int TextGetInstance(int face, float wght, float opsz) => 0;
        public abstract int[] TextShape(int inst, ReadOnlySpan<char> text, string features, int script, string lang);
        public virtual int TextGlyphFor(int inst, int codePoint) => 0;
        public virtual int TextScriptFor(int codePoint) => 0;
        public int[] TextMetrics(int inst) => [2048, 1984, -494, 0, 1118, 1490];
        public byte[] TextRasterize(int inst, int glyphId, int size26_6, int bin) => new byte[16];
        public int TextProbeFace(ReadOnlySpan<byte> bytes, int index, int hinting, int testCodePoint) => 0;
        public void TextRebuild(bool replay) { }

        public BrowserEnvironmentInfo GetEnvironmentInfo() => throw new NotSupportedException();
        public double PerfNow() => throw new NotSupportedException();
        public int RequestAnimationFrame(Action<double> callback) => throw new NotSupportedException();
        public void CancelAnimationFrame(int token) => throw new NotSupportedException();
        public Task<byte[]> EncodePngAsync(int width, int height, byte[] rgbaBytes) => throw new NotSupportedException();
        public bool GpuHasNavigator() => throw new NotSupportedException();
        public string GpuGetPreferredCanvasFormat() => throw new NotSupportedException();
        public Task<string> GpuRequestAdapterAsync(bool forceFallback, string powerPreference) => throw new NotSupportedException();
        public Task<string> GpuAdapterRequestDeviceAsync(int adapterHandle, string descriptorJson) => throw new NotSupportedException();
        public Task<string> GpuDeviceAwaitLostAsync(int deviceHandle) => throw new NotSupportedException();
        public string GpuDeviceDrainErrors(int deviceHandle) => throw new NotSupportedException();
        public void GpuDevicePushErrorScope(int deviceHandle, string filter) => throw new NotSupportedException();
        public Task<string> GpuDevicePopErrorScopeAsync(int deviceHandle) => throw new NotSupportedException();
        public void GpuDeviceDestroy(int deviceHandle) => throw new NotSupportedException();
        public void GpuSetLabel(int handle, string label) => throw new NotSupportedException();
        public void GpuRelease(int handle) => throw new NotSupportedException();
        public int GpuDeviceCreateBuffer(int deviceHandle, double size, double usage, bool mappedAtCreation, string label) => throw new NotSupportedException();
        public Task GpuBufferMapAsync(int bufferHandle, double mode, double offset, double size) => throw new NotSupportedException();
        public byte[] GpuBufferReadMappedRange(int bufferHandle, double offset, double size) => throw new NotSupportedException();
        public void GpuBufferWriteMappedRange(int bufferHandle, double offset, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public void GpuBufferUnmap(int bufferHandle) => throw new NotSupportedException();
        public void GpuBufferDestroy(int bufferHandle) => throw new NotSupportedException();
        public int GpuDeviceCreateTexture(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuTextureCreateView(int textureHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuTextureDestroy(int textureHandle) => throw new NotSupportedException();
        public int GpuDeviceCreateSampler(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuDeviceCreateBindGroupLayout(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuDeviceCreatePipelineLayout(int deviceHandle, int[] layoutHandles, string label) => throw new NotSupportedException();
        public int GpuDeviceCreateBindGroup(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuDeviceCreateShaderModule(int deviceHandle, string code, string label) => throw new NotSupportedException();
        public Task<string> GpuShaderGetCompilationInfoAsync(int moduleHandle) => throw new NotSupportedException();
        public int GpuDeviceCreateComputePipeline(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public Task<int> GpuDeviceCreateComputePipelineAsync(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuDeviceCreateRenderPipeline(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public Task<int> GpuDeviceCreateRenderPipelineAsync(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuPipelineGetBindGroupLayout(int pipelineHandle, int index) => throw new NotSupportedException();
        public int GpuDeviceCreateQuerySet(int deviceHandle, string type, int count, string label) => throw new NotSupportedException();
        public void GpuQuerySetDestroy(int querySetHandle) => throw new NotSupportedException();
        public int GpuDeviceCreateRenderBundleEncoder(int deviceHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuRbeFinish(int rbeHandle, string label) => throw new NotSupportedException();
        public int GpuDeviceCreateCommandEncoder(int deviceHandle, string label) => throw new NotSupportedException();
        public int GpuEncoderBeginRenderPass(int encoderHandle, string descriptorJson) => throw new NotSupportedException();
        public int GpuEncoderBeginComputePass(int encoderHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuEncoderCopyBufferToBuffer(int encoderHandle, int src, double srcOffset, int dst, double dstOffset, double size) => throw new NotSupportedException();
        public void GpuEncoderCopyBufferToTexture(int encoderHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuEncoderCopyTextureToBuffer(int encoderHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuEncoderCopyTextureToTexture(int encoderHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuEncoderClearBuffer(int encoderHandle, int bufferHandle, double offset, double size) => throw new NotSupportedException();
        public void GpuEncoderResolveQuerySet(int encoderHandle, int querySetHandle, int firstQuery, int queryCount, int destination, double destinationOffset) => throw new NotSupportedException();
        public void GpuEncoderPushDebugGroup(int encoderHandle, string label) => throw new NotSupportedException();
        public void GpuEncoderPopDebugGroup(int encoderHandle) => throw new NotSupportedException();
        public void GpuEncoderInsertDebugMarker(int encoderHandle, string label) => throw new NotSupportedException();
        public int GpuEncoderFinish(int encoderHandle, string label) => throw new NotSupportedException();
        public void GpuPassSetPipeline(int passHandle, int pipelineHandle) => throw new NotSupportedException();
        public void GpuPassSetBindGroup(int passHandle, int index, int bindGroupHandle, ReadOnlySpan<uint> dynamicOffsets) => throw new NotSupportedException();
        public void GpuPassSetVertexBuffer(int passHandle, int slot, int bufferHandle, double offset, double size) => throw new NotSupportedException();
        public void GpuPassSetIndexBuffer(int passHandle, int bufferHandle, string format, double offset, double size) => throw new NotSupportedException();
        public void GpuRpSetViewport(int passHandle, float x, float y, float width, float height, float minDepth, float maxDepth) => throw new NotSupportedException();
        public void GpuRpSetScissorRect(int passHandle, int x, int y, int width, int height) => throw new NotSupportedException();
        public void GpuRpSetBlendConstant(int passHandle, double r, double g, double b, double a) => throw new NotSupportedException();
        public void GpuRpSetStencilReference(int passHandle, int reference) => throw new NotSupportedException();
        public void GpuPassDraw(int passHandle, int vertexCount, int instanceCount, int firstVertex, int firstInstance) => throw new NotSupportedException();
        public void GpuPassDrawIndexed(int passHandle, int indexCount, int instanceCount, int firstIndex, int baseVertex, int firstInstance) => throw new NotSupportedException();
        public void GpuRpDrawIndirect(int passHandle, int bufferHandle, double offset) => throw new NotSupportedException();
        public void GpuRpDrawIndexedIndirect(int passHandle, int bufferHandle, double offset) => throw new NotSupportedException();
        public void GpuRpMultiDrawIndirect(int passHandle, int bufferHandle, double offset, int maxCount, int countBufferHandle, double countOffset) => throw new NotSupportedException();
        public void GpuRpMultiDrawIndexedIndirect(int passHandle, int bufferHandle, double offset, int maxCount, int countBufferHandle, double countOffset) => throw new NotSupportedException();
        public void GpuRpExecuteBundles(int passHandle, int[] bundleHandles) => throw new NotSupportedException();
        public void GpuRpBeginOcclusionQuery(int passHandle, int queryIndex) => throw new NotSupportedException();
        public void GpuRpEndOcclusionQuery(int passHandle) => throw new NotSupportedException();
        public void GpuCpDispatch(int passHandle, int x, int y, int z) => throw new NotSupportedException();
        public void GpuCpDispatchIndirect(int passHandle, int bufferHandle, double offset) => throw new NotSupportedException();
        public void GpuPassEnd(int passHandle) => throw new NotSupportedException();
        public void GpuReplayCommands(ReadOnlySpan<byte> commands) => throw new NotSupportedException();
        public void GpuQueueSubmit(int queueHandle, int[] commandBufferHandles) => throw new NotSupportedException();
        public void GpuQueueWriteBuffer(int queueHandle, int bufferHandle, double bufferOffset, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public void GpuQueueWriteTexture(int queueHandle, string descriptorJson, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public Task GpuQueueOnSubmittedWorkDoneAsync(int queueHandle) => throw new NotSupportedException();
        public BrowserCanvasMetrics CanvasAttach(string windowId, string selectorOrId, bool syncDpr) => throw new NotSupportedException();
        public BrowserCanvasMetrics CanvasGetMetrics(string windowId) => throw new NotSupportedException();
        public void CanvasSetSize(string windowId, int width, int height) => throw new NotSupportedException();
        public void CanvasDetach(string windowId) => throw new NotSupportedException();
        public void GpuCanvasConfigure(int contextHandle, string descriptorJson) => throw new NotSupportedException();
        public void GpuCanvasUnconfigure(int contextHandle) => throw new NotSupportedException();
        public string GpuCanvasGetCurrentTexture(int contextHandle) => throw new NotSupportedException();
        public void InputAttach(string windowId, string selectorOrId) => throw new NotSupportedException();
        public void InputDetach(string windowId) => throw new NotSupportedException();
        public string InputDrainJson() => throw new NotSupportedException();
        public void InputSetImeState(string windowId, bool active, float x, float y, float width, float height) => throw new NotSupportedException();
        public void InputSetCursor(string windowId, string cursor) => throw new NotSupportedException();
        public void InputSetPointerLock(string windowId, bool locked) => throw new NotSupportedException();
        public string? InputTakeRecentPaste(double maxAgeMs) => throw new NotSupportedException();
        public Task<string> ClipboardReadTextAsync() => throw new NotSupportedException();
        public Task ClipboardWriteTextAsync(string text) => throw new NotSupportedException();
        public int AudioCreate() => throw new NotSupportedException();
        public string AudioGetState(int audioId) => throw new NotSupportedException();
        public int AudioGetSampleRate(int audioId) => throw new NotSupportedException();
        public void AudioLoadClip(int audioId, int clipId, ReadOnlySpan<byte> bytes) => throw new NotSupportedException();
        public void AudioUnloadClip(int audioId, int clipId) => throw new NotSupportedException();
        public void AudioPlayVoice(int audioId, int voiceId, int clipId, float gain, float pitch, bool loop, float offset, bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) => throw new NotSupportedException();
        public void AudioUpdateVoice(int audioId, int voiceId, float gain, float pitch, bool loop, bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) => throw new NotSupportedException();
        public void AudioStopVoice(int audioId, int voiceId) => throw new NotSupportedException();
        public void AudioSetListener(int audioId, float px, float py, float pz, float fx, float fy, float fz, float ux, float uy, float uz, float gain) => throw new NotSupportedException();
        public void AudioResume(int audioId) => throw new NotSupportedException();
        public void AudioDispose(int audioId) => throw new NotSupportedException();
        public Task<string?> StorageGetAsync(string key) => throw new NotSupportedException();
        public Task StorageSetAsync(string key, string value) => throw new NotSupportedException();
        public Task StorageRemoveAsync(string key) => throw new NotSupportedException();
        public Task<string> StorageKeysJsonAsync(string prefix) => throw new NotSupportedException();
        public Task<BrowserFetchResult> FetchAsync(string url, bool noStore, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public int RelayConnect(string url, Action<string> onMessage, Action<string> onState) => throw new NotSupportedException();
        public bool RelaySend(int relayId, string json) => throw new NotSupportedException();
        public void RelayClose(int relayId) => throw new NotSupportedException();
    }
}
