using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Icicle.Host.Browser;

namespace Icicle.Hosts.Tests;

/// <summary>
/// The browser bridge, answered by the shipped <c>icicle-browser.js</c> in a Node process. With <c>threaded</c> the game's half
/// of the module runs in a worker that the page gave its canvas to.
/// </summary>
internal sealed class NodeBridge : BrowserHostTests.FakeBrowserBridge, IBrowserBridge, IDisposable
{
    private readonly Process _process;
    private readonly Dictionary<int, TaskCompletionSource<string>> _lost = [];

    public NodeBridge(bool threaded = false)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "IcicleEngine.slnx"))) root = Path.GetDirectoryName(root)!;
        var rig = Path.Combine(root, "Tests", "Icicle.Hosts.Tests", "Fixtures", "BrowserRig.mjs");
        var module = new Uri(Path.Combine(root, "Src", "Icicle.Host.Browser", "wwwroot", "icicle-browser.js")).AbsoluteUri;
        try
        {
            _process = Process.Start(new ProcessStartInfo("node", [rig, module, threaded ? "worker" : "page"])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            })!;
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("These tests run icicle-browser.js in Node: install Node.js 22 or later and put \"node\" on the PATH.", ex);
        }
    }

    /// <summary>Calls a function of the module where the game runs. What it throws there is thrown here.</summary>
    public JsonNode? Call(string function, params JsonNode?[] args)
    {
        _process.StandardInput.WriteLine(new JsonArray([function, .. args]).ToJsonString());
        var answer = JsonNode.Parse(_process.StandardOutput.ReadLine() ?? throw new InvalidOperationException($"Node ended in {function}; its error is in the test output."))!;
        return answer["error"] is { } error ? throw new InvalidOperationException((string)error!) : answer["result"];
    }

    /// <summary>Runs code on the page, beside the objects that <c>BrowserRig.mjs</c> gives it.</summary>
    public JsonNode? Page(string code) => Call("page", code);

    // Node has settled the promise by the time it answers.
    private Task<T> Settled<T>(string function, params JsonNode?[] args)
    {
        try
        {
            return Task.FromResult(Call(function, args) is { } answer ? answer.GetValue<T>() : default!);
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    private int Make(string function, params JsonNode?[] args) => Call(function, args)!.GetValue<int>();

    bool IBrowserBridge.GpuHasNavigator() => (bool)Call("gpuHasNavigator")!;
    string IBrowserBridge.GpuGetPreferredCanvasFormat() => (string)Call("gpuGetPreferredCanvasFormat")!;
    Task<string> IBrowserBridge.GpuRequestAdapterAsync(bool forceFallback, string powerPreference) => Settled<string>("gpuRequestAdapter", forceFallback, powerPreference);
    Task<string> IBrowserBridge.GpuAdapterRequestDeviceAsync(int adapter, string descriptor) => Settled<string>("gpuAdapterRequestDevice", adapter, descriptor);
    // Node answers one call at a time, so it is asked how the device was lost only when that has happened.
    Task<string> IBrowserBridge.GpuDeviceAwaitLostAsync(int device) => (_lost[device] = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    void IBrowserBridge.GpuDeviceDestroy(int device)
    {
        Call("gpuDeviceDestroy", device);
        _lost[device].TrySetResult((string)Call("gpuDeviceAwaitLost", device)!);
    }
    string IBrowserBridge.GpuDeviceDrainErrors(int device) => (string)Call("gpuDeviceDrainErrors", device)!;
    void IBrowserBridge.GpuDevicePushErrorScope(int device, string filter) => Call("gpuDevicePushErrorScope", device, filter);
    Task<string> IBrowserBridge.GpuDevicePopErrorScopeAsync(int device) => Settled<string>("gpuDevicePopErrorScope", device);
    void IBrowserBridge.GpuSetLabel(int handle, string label) => Call("gpuSetLabel", handle, label);
    void IBrowserBridge.GpuRelease(int handle)
    {
        GpuRelease(handle);
        Call("gpuRelease", handle);
    }

    int IBrowserBridge.GpuDeviceCreateBuffer(int device, double size, double usage, bool mapped, string label) => Make("gpuDeviceCreateBuffer", device, size, usage, mapped, label);
    Task IBrowserBridge.GpuBufferMapAsync(int buffer, double mode, double offset, double size) => Settled<string>("gpuBufferMapAsync", buffer, mode, offset, size);
    byte[] IBrowserBridge.GpuBufferReadMappedRange(int buffer, double offset, double size) => Convert.FromBase64String((string)Call("gpuBufferReadMappedRange", buffer, offset, size)!);
    void IBrowserBridge.GpuBufferWriteMappedRange(int buffer, double offset, ReadOnlySpan<byte> data) => Call("gpuBufferWriteMappedRange", buffer, offset, Convert.ToBase64String(data));
    void IBrowserBridge.GpuBufferUnmap(int buffer) => Call("gpuBufferUnmap", buffer);
    void IBrowserBridge.GpuBufferDestroy(int buffer) => Call("gpuBufferDestroy", buffer);
    int IBrowserBridge.GpuDeviceCreateTexture(int device, string descriptor) => Make("gpuDeviceCreateTexture", device, descriptor);
    int IBrowserBridge.GpuTextureCreateView(int texture, string descriptor) => Make("gpuTextureCreateView", texture, descriptor);
    void IBrowserBridge.GpuTextureDestroy(int texture) => Call("gpuTextureDestroy", texture);
    int IBrowserBridge.GpuDeviceCreateSampler(int device, string descriptor) => Make("gpuDeviceCreateSampler", device, descriptor);
    int IBrowserBridge.GpuDeviceCreateBindGroupLayout(int device, string descriptor) => Make("gpuDeviceCreateBindGroupLayout", device, descriptor);
    int IBrowserBridge.GpuDeviceCreatePipelineLayout(int device, int[] layouts, string label) => Make("gpuDeviceCreatePipelineLayout", device, new JsonArray([.. layouts]), label);
    int IBrowserBridge.GpuDeviceCreateBindGroup(int device, string descriptor) => Make("gpuDeviceCreateBindGroup", device, descriptor);
    int IBrowserBridge.GpuDeviceCreateShaderModule(int device, string code, string label) => Make("gpuDeviceCreateShaderModule", device, code, label);
    Task<string> IBrowserBridge.GpuShaderGetCompilationInfoAsync(int module) => Settled<string>("gpuShaderGetCompilationInfo", module);
    int IBrowserBridge.GpuDeviceCreateComputePipeline(int device, string descriptor) => Make("gpuDeviceCreateComputePipeline", device, descriptor);
    Task<int> IBrowserBridge.GpuDeviceCreateComputePipelineAsync(int device, string descriptor) => Settled<int>("gpuDeviceCreateComputePipelineAsync", device, descriptor);
    int IBrowserBridge.GpuDeviceCreateRenderPipeline(int device, string descriptor) => Make("gpuDeviceCreateRenderPipeline", device, descriptor);
    Task<int> IBrowserBridge.GpuDeviceCreateRenderPipelineAsync(int device, string descriptor) => Settled<int>("gpuDeviceCreateRenderPipelineAsync", device, descriptor);
    int IBrowserBridge.GpuPipelineGetBindGroupLayout(int pipeline, int index) => Make("gpuPipelineGetBindGroupLayout", pipeline, index);
    int IBrowserBridge.GpuDeviceCreateQuerySet(int device, string type, int count, string label) => Make("gpuDeviceCreateQuerySet", device, type, count, label);
    void IBrowserBridge.GpuQuerySetDestroy(int querySet) => Call("gpuQuerySetDestroy", querySet);
    int IBrowserBridge.GpuDeviceCreateRenderBundleEncoder(int device, string descriptor) => Make("gpuDeviceCreateRenderBundleEncoder", device, descriptor);
    int IBrowserBridge.GpuRbeFinish(int encoder, string label) => Make("gpuRbeFinish", encoder, label);
    int IBrowserBridge.GpuDeviceCreateCommandEncoder(int device, string label) => Make("gpuDeviceCreateCommandEncoder", device, label);
    int IBrowserBridge.GpuEncoderFinish(int encoder, string label) => Make("gpuEncoderFinish", encoder, label);
    void IBrowserBridge.GpuReplayCommands(ReadOnlySpan<byte> commands) => Call("gpuReplayCommands", Convert.ToBase64String(commands));
    void IBrowserBridge.GpuQueueSubmit(int queue, int[] commandBuffers) => Call("gpuQueueSubmit", queue, new JsonArray([.. commandBuffers]));
    void IBrowserBridge.GpuQueueWriteBuffer(int queue, int buffer, double offset, ReadOnlySpan<byte> data) => Call("gpuQueueWriteBuffer", queue, buffer, offset, Convert.ToBase64String(data));
    void IBrowserBridge.GpuQueueWriteTexture(int queue, string descriptor, ReadOnlySpan<byte> data) => Call("gpuQueueWriteTexture", queue, descriptor, Convert.ToBase64String(data));
    Task IBrowserBridge.GpuQueueOnSubmittedWorkDoneAsync(int queue) => Settled<string>("gpuQueueOnSubmittedWorkDone", queue);

#pragma warning disable CA1416 // Reading the JSON needs no browser.
    BrowserCanvasMetrics IBrowserBridge.CanvasAttach(string windowId, string selectorOrId, bool syncDpr) =>
        BrowserInterop.ParseCanvasMetrics((string)Call("canvasAttach", windowId, selectorOrId, syncDpr)!);
    BrowserCanvasMetrics IBrowserBridge.CanvasGetMetrics(string windowId) =>
        BrowserInterop.ParseCanvasMetrics((string)Call("canvasGetMetrics", windowId)!);
#pragma warning restore CA1416
    void IBrowserBridge.CanvasSetSize(string windowId, int width, int height) => Call("canvasSetSize", windowId, width, height);

    void IBrowserBridge.InputAttach(string windowId, string selectorOrId) => Call("inputAttach", windowId, selectorOrId);
    void IBrowserBridge.InputDetach(string windowId) => Call("inputDetach", windowId);
    int IBrowserBridge.InputDrainBin(Span<byte> destination)
    {
        var answer = Call("inputDrainBin", destination.Length)!;
        Convert.FromBase64String((string)answer[1]!).CopyTo(destination);
        return (int)answer[0]!;
    }
    void IBrowserBridge.InputSetImeState(string windowId, bool active, float x, float y, float width, float height, bool latin) =>
        Call("inputSetImeState", windowId, active, x, y, width, height, latin);
    void IBrowserBridge.InputSetCursor(string windowId, string cursor) => Call("inputSetCursor", windowId, cursor);
    void IBrowserBridge.InputSetPointerLock(string windowId, bool locked) => Call("inputSetPointerLock", windowId, locked);
    string? IBrowserBridge.InputTakeRecentPaste() => (string?)Call("inputTakeRecentPaste");
    Task<string> IBrowserBridge.ClipboardReadTextAsync() => Task.Run(() => (string)Call("clipboardReadText")!);
    Task IBrowserBridge.ClipboardWriteTextAsync(string text) => Task.Run(() => Call("clipboardWriteText", text));

    int IBrowserBridge.AudioCreate() => Call("audioCreate")!.GetValue<int>();
    string IBrowserBridge.AudioGetState(int audioId) => Call("audioGetState", audioId)!.GetValue<string>();
    int IBrowserBridge.AudioGetSampleRate(int audioId) => Call("audioGetSampleRate", audioId)!.GetValue<int>();
    void IBrowserBridge.AudioLoadClip(int audioId, int clipId, ReadOnlySpan<byte> bytes) =>
        Call("audioLoadClip", audioId, clipId, Convert.ToBase64String(bytes));
    string? IBrowserBridge.AudioTakeClipFailure(int audioId) => Call("audioTakeClipFailure", audioId)?.GetValue<string>();
    void IBrowserBridge.AudioUnloadClip(int audioId, int clipId) => Call("audioUnloadClip", audioId, clipId);
    bool IBrowserBridge.AudioPlayVoice(
        int audioId, int voiceId, int clipId, float gain, float pitch, bool loop, float offset, bool spatial,
        float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) =>
        Call("audioPlayVoice", audioId, voiceId, clipId, gain, pitch, loop, offset, spatial, posX, posY, posZ, refDistance, maxDistance, rolloff)!.GetValue<bool>();
    void IBrowserBridge.AudioUpdateVoice(
        int audioId, int voiceId, float gain, float pitch, bool loop, bool spatial,
        float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) =>
        Call("audioUpdateVoice", audioId, voiceId, gain, pitch, loop, spatial, posX, posY, posZ, refDistance, maxDistance, rolloff);
    void IBrowserBridge.AudioStopVoice(int audioId, int voiceId) => Call("audioStopVoice", audioId, voiceId);
    void IBrowserBridge.AudioSetListener(
        int audioId, float px, float py, float pz, float fx, float fy, float fz, float ux, float uy, float uz, float gain) =>
        Call("audioSetListener", audioId, px, py, pz, fx, fy, fz, ux, uy, uz, gain);
    void IBrowserBridge.AudioResume(int audioId) => Call("audioResume", audioId);
    void IBrowserBridge.AudioDispose(int audioId) => Call("audioDispose", audioId);

    public void Dispose()
    {
        _process.StandardInput.Close();
        _process.WaitForExit();
        _process.Dispose();
    }
}
