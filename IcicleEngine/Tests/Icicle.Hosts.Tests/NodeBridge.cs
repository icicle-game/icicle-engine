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
    void IBrowserBridge.InputSetImeState(string windowId, bool active, float x, float y, float width, float height) =>
        Call("inputSetImeState", windowId, active, x, y, width, height);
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
