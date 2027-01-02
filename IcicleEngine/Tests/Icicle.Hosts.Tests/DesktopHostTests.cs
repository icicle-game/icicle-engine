using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Host.Native;
using Icicle.Render;
using Icicle.Render.Upscale;

namespace Icicle.Hosts.Tests;

/// <summary>The test classes that open real windows. Each window has its own thread, and GLFW must not be initialized from two at once.</summary>
[CollectionDefinition(Name)]
public sealed class NativeWindowCollection
{
    public const string Name = "NativeWindow";
}

[Collection(NativeWindowCollection.Name)]
public sealed class DesktopHostTests
{
    private static byte[] MakeSilentPcmWav(int sampleRate = 48000, short channels = 2, int frames = 480)
    {
        const short bitsPerSample = 16;
        var blockAlign = (short)(channels * (bitsPerSample / 8));
        var byteRate = sampleRate * blockAlign;
        var dataSize = frames * blockAlign;
        var wav = new byte[44 + dataSize];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataSize);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), bitsPerSample);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataSize);
        return wav;
    }

    private static NativeUpscalerProbeEntry MakeBackend(
        UpscaleKind kind,
        bool available,
        bool hwMatch,
        string libraryName,
        string reason = "") =>
        new(
            kind,
            kind.ToWireName(),
            kind.ToWireName().ToUpperInvariant(),
            available,
            reason,
            libraryName,
            string.Empty,
            hwMatch,
            JitterSign: kind is UpscaleKind.Dlss or UpscaleKind.DirectSr ? -1 : 1,
            MipBiasOffset: kind is UpscaleKind.Xess or UpscaleKind.MetalFx ? 0.0 : -1.0,
            MvScaleMode: kind == UpscaleKind.Dlss ? "normalized" : "pixels",
            Temporal: true,
            SupportsDynamicResolution: true,
            SupportsReactiveMask: true,
            SupportsExposureTexture: true,
            SupportsAutoExposure: false,
            SupportsSharpness: kind is UpscaleKind.Fsr3 or UpscaleKind.Fsr4,
            PreservesAlpha: false,
            RequiresCameraParams: kind is not (UpscaleKind.Xess or UpscaleKind.MetalFx),
            HardwareDetails: string.Empty);

    [Fact]
    public void NativeAddon_WaitEvents_WaitsOutTheTimeoutWithoutAnEventSource()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");
        using var win = DesktopWindow.Create(addon, new DesktopWindowOptions { Width = 64, Height = 64, Headless = true });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        addon.WaitEvents(0.05);
        Assert.InRange(sw.ElapsedMilliseconds, 40, 2000);
    }

    [Fact]
    public async Task NativeAddon_PostEmptyEvent_EndsAWaitFromAnotherThread()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");
        using var win = DesktopWindow.Create(addon, new DesktopWindowOptions { Width = 64, Height = 64, Headless = true });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var wait = Task.Run(() => addon.WaitEvents(10));
        await Task.Delay(50);
        addon.PostEmptyEvent();
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"The wait ran {sw.Elapsed} after the wake.");
    }

    [Fact]
    public void NativeAddon_WindowDamage_ReportsAResizeWithCurrentMetrics()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");
        using var win = DesktopWindow.Create(addon, new DesktopWindowOptions { Width = 64, Height = 64, Headless = true });
        _ = addon.PollEvents();

        // GLFW's null platform damages the window only together with a size change, which reports its own resize.
        Assert.True(addon.SetWindowSize("main", 80, 72));
        var resized = addon.PollEvents().Resized.Where(static r => r.Window == "main").ToArray();

        Assert.Equal(2, resized.Length);
        Assert.All(resized, r => Assert.Equal((80, 72), (r.PixelWidth, r.PixelHeight)));
    }

    [Fact]
    public void NativeAddon_TellsItsVersionVulkanAndUpscalers()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        var version = addon.GetVersion();
        Assert.Equal(2, version.FfiAbiVersion);
        Assert.False(string.IsNullOrEmpty(version.AddonVersion));
        Assert.False(string.IsNullOrEmpty(version.Platform));
        Assert.False(string.IsNullOrEmpty(version.Arch));

        var vulkan = addon.ProbeVulkan();
        Assert.NotNull(vulkan.Devices);

        var upscalers = addon.ProbeUpscalers();
        Assert.Equal(
            [UpscaleKind.Dlss, UpscaleKind.Xess, UpscaleKind.Fsr4, UpscaleKind.Fsr3, UpscaleKind.DirectSr, UpscaleKind.MetalFx],
            upscalers.Backends.Select(b => b.Kind).ToArray());
    }

    [Fact]
    public unsafe void BlittableDesktopAbi_StructSizesLivePollAndDecodeRoundTrip()
    {
        Assert.Equal(20, sizeof(IcicleWindowMetrics));
        Assert.Equal(152, sizeof(IcicleUpscalerEval));
        Assert.Equal(80, sizeof(IcicleDesktopEvent));

        // Live binary ABI calls against rebuilt libicicle_desktop.so.
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");

        // EvaluateUpscaler uses icicle_desktop_evaluate_upscaler_bin cleanly on an unknown context handle.
        var badEval = addon.EvaluateUpscaler(0UL, new UpscalerEvaluateRequest(
            640, 360, 1280, 720, 0f, 0f, 1f, 1f, 16f, 1f, 1f, true, 0.1f, 100f, 1f, 0f));
        Assert.False(badEval.Ok);

        // Create a headless null window, verify metrics + idle poll reuse + live pointer-cancel event overflow retry.
        using var win = DesktopWindow.Create(addon, new DesktopWindowOptions
        {
            Title = "Bin ABI Test",
            Width = 320,
            Height = 200,
            Headless = true,
        });
        var metrics = addon.GetWindowMetrics("main");
        Assert.Equal(320, metrics.Width);
        Assert.Equal(200, metrics.Height);

        _ = addon.PollEvents();
        var idle1 = addon.PollEvents();
        var idle2 = addon.PollEvents();
        Assert.Same(idle1, idle2);
        Assert.Empty(idle1.Events);

        // GLFW null start_move queues a native pointer cancel event; test 0-capacity stash & retry directly!
        Assert.True(addon.StartWindowDrag("main", "move"));
        int textLen = 0, totalEv = 0;
        var rcOverflow = DesktopNativeBindings.icicle_desktop_poll_events_bin(null, 0, null, 0, &textLen, &totalEv);
        Assert.Equal(-1, rcOverflow);
        Assert.True(totalEv >= 1);
        Assert.True(textLen >= 4);
        var drained = addon.PollEvents();
        var cancel = Assert.Single(drained.Events.OfType<PointerInputEvent>());
        Assert.Same("main", cancel.Window);
        Assert.Equal(PointerPhase.Cancel, cancel.Phase);

        // DecodeBinaryEvents handles all 9 kinds including UTF-8 text, IME cursor, multi-file drop groups, resize, close.
        var pool = new MemoryStream();
        (int Off, int Len) AddStr(string s)
        {
            var off = (int)pool.Position;
            var b = System.Text.Encoding.UTF8.GetBytes(s);
            pool.Write(b);
            return (off, b.Length);
        }
        var wMain = AddStr("main");
        var layoutName = AddStr("ß");
        var txt = AddStr("你好");
        var imeTxt = AddStr("ni");
        var p1 = AddStr("/tmp/1.glb");
        var p2 = AddStr("/tmp/2.glb");

        IcicleDesktopEvent[] recs =
        [
            new() { Kind = (byte)IcicleDesktopEventKind.Pointer, Phase = 1, Flags = 1, PointerId = 2, Button = 0, Buttons = 1, Modifiers = 3, WindowOffset = wMain.Off, WindowLength = wMain.Len, X = 10, Y = 20, Dx = 1.5, Dy = -2.5 },
            new() { Kind = (byte)IcicleDesktopEventKind.Wheel, Modifiers = 2, WindowOffset = wMain.Off, WindowLength = wMain.Len, X = 5, Y = 6, Dx = 0, Dy = 1.25 },
            new() { Kind = (byte)IcicleDesktopEventKind.Key, Phase = 0, Flags = 1, PointerId = 65, Button = 38, Modifiers = 1, WindowOffset = wMain.Off, WindowLength = wMain.Len, Str1Offset = layoutName.Off, Str1Length = layoutName.Len },
            new() { Kind = (byte)IcicleDesktopEventKind.Text, WindowOffset = wMain.Off, WindowLength = wMain.Len, Str1Offset = txt.Off, Str1Length = txt.Len },
            new() { Kind = (byte)IcicleDesktopEventKind.Ime, Phase = 1, Flags = 2, PointerId = 2, WindowOffset = wMain.Off, WindowLength = wMain.Len, Str1Offset = imeTxt.Off, Str1Length = imeTxt.Len },
            new() { Kind = (byte)IcicleDesktopEventKind.Focus, Flags = 0, WindowOffset = wMain.Off, WindowLength = wMain.Len },
            new() { Kind = (byte)IcicleDesktopEventKind.Resize, PointerId = 800, Button = 600, Buttons = 1600, Modifiers = 1200, X = 2.0, WindowOffset = wMain.Off, WindowLength = wMain.Len },
            new() { Kind = (byte)IcicleDesktopEventKind.DropPath, PointerId = 0, WindowOffset = wMain.Off, WindowLength = wMain.Len, Str1Offset = p1.Off, Str1Length = p1.Len },
            new() { Kind = (byte)IcicleDesktopEventKind.DropPath, PointerId = 0, WindowOffset = wMain.Off, WindowLength = wMain.Len, Str1Offset = p2.Off, Str1Length = p2.Len },
            new() { Kind = (byte)IcicleDesktopEventKind.Close, WindowOffset = wMain.Off, WindowLength = wMain.Len },
        ];
        var decoded = DesktopNativeAddon.DecodeBinaryEvents(recs, pool.ToArray());
        Assert.Equal(6, decoded.Events.Count);
        var ptr = Assert.IsType<PointerInputEvent>(decoded.Events[0]);
        Assert.Same("main", ptr.Window);
        Assert.Equal((1.5, -2.5), (ptr.Dx, ptr.Dy));
        Assert.Equal(1.25, Assert.IsType<WheelInputEvent>(decoded.Events[1]).Dy);
        var key = Assert.IsType<KeyInputEvent>(decoded.Events[2]);
        Assert.Equal(("KeyA", "a", true), (key.Code, key.Key, key.Repeat));
        Assert.Equal("你好", Assert.IsType<TextInputEvent>(decoded.Events[3]).Text);
        var ime = Assert.IsType<ImeInputEvent>(decoded.Events[4]);
        Assert.Equal((ImePhase.Update, "ni", (int?)2), (ime.Phase, ime.Text, ime.Cursor));
        Assert.False(Assert.IsType<FocusInputEvent>(decoded.Events[5]).Focused);
        var res = Assert.Single(decoded.Resized);
        Assert.Equal((800, 600, 1600, 1200, 2.0), (res.Width, res.Height, res.PixelWidth, res.PixelHeight, res.ScaleFactor));
        var drop = Assert.Single(decoded.DroppedFiles);
        Assert.Equal(["/tmp/1.glb", "/tmp/2.glb"], drop.Paths);
        Assert.Equal(["main"], decoded.CloseRequested);
    }

    [Fact]
    public void BinaryImeEvents_DecodeAllPhasesWithUtf8CjkEmojiAndUtf16CursorFlag()
    {
        var pool = new MemoryStream();
        (int Off, int Len) AddStr(string s)
        {
            var off = (int)pool.Position;
            var b = System.Text.Encoding.UTF8.GetBytes(s);
            pool.Write(b);
            return (off, b.Length);
        }

        var wMain = AddStr("main");
        var preedit = AddStr("a中\U0001F600b");
        var committed = AddStr("你好\U0001F680");

        IcicleDesktopEvent[] recs =
        [
            new() { Kind = (byte)IcicleDesktopEventKind.Ime, Phase = 0, Flags = 0, PointerId = 0, WindowOffset = wMain.Off, WindowLength = wMain.Len },
            new() { Kind = (byte)IcicleDesktopEventKind.Ime, Phase = 1, Flags = 2, PointerId = 4, WindowOffset = wMain.Off, WindowLength = wMain.Len, Str1Offset = preedit.Off, Str1Length = preedit.Len },
            new() { Kind = (byte)IcicleDesktopEventKind.Ime, Phase = 2, Flags = 0, PointerId = 0, WindowOffset = wMain.Off, WindowLength = wMain.Len, Str1Offset = committed.Off, Str1Length = committed.Len },
            new() { Kind = (byte)IcicleDesktopEventKind.Ime, Phase = 3, Flags = 0, PointerId = 0, WindowOffset = wMain.Off, WindowLength = wMain.Len },
        ];

        var decoded = DesktopNativeAddon.DecodeBinaryEvents(recs, pool.ToArray());
        Assert.Equal(4, decoded.Events.Count);

        var start = Assert.IsType<ImeInputEvent>(decoded.Events[0]);
        Assert.Equal((ImePhase.Start, "", (int?)null), (start.Phase, start.Text, start.Cursor));

        var update = Assert.IsType<ImeInputEvent>(decoded.Events[1]);
        Assert.Equal((ImePhase.Update, "a中\U0001F600b", (int?)4), (update.Phase, update.Text, update.Cursor));

        var commit = Assert.IsType<ImeInputEvent>(decoded.Events[2]);
        Assert.Equal((ImePhase.Commit, "你好\U0001F680", (int?)null), (commit.Phase, commit.Text, commit.Cursor));

        var cancel = Assert.IsType<ImeInputEvent>(decoded.Events[3]);
        Assert.Equal((ImePhase.Cancel, "", (int?)null), (cancel.Phase, cancel.Text, cancel.Cursor));

        // Verify live rebuilt native addon accepts IME enable/move/disable calls with the desktop ABI.
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");
        using var win = DesktopWindow.Create(addon, new DesktopWindowOptions { Width = 320, Height = 200, Headless = true });
        Assert.True(addon.SetImeState("main", new HostImeState((12, 24, 100, 20), "hi", (2, 2))));
        Assert.True(addon.SetImeState("main", new HostImeState((20, 24, 100, 20), "hi", (2, 2))));
        Assert.True(addon.SetImeState("main", null));
    }

    [Fact]
    public void SyncUpscalerEnv_IncludesIcicleFsrDll_AndMirrorsFsr3DllWhenUnset()
    {
        Assert.Contains("ICICLE_FSR_DLL", DesktopNativeBindings.UpscalerEnvKeys);
        Assert.Contains("ICICLE_FSR3_DLL", DesktopNativeBindings.UpscalerEnvKeys);

        // Explicit ICICLE_FSR_DLL takes precedence over ICICLE_FSR3_DLL.
        var explicitSynced = new Dictionary<string, string?>(StringComparer.Ordinal);
        DesktopNativeBindings.SyncUpscalerEnvWith(
            (k, v) => explicitSynced[k] = v,
            new Dictionary<string, string?>
            {
                ["ICICLE_FSR_DLL"] = @"C:\sdk\amd_fidelityfx_loader_vk.dll",
                ["ICICLE_FSR3_DLL"] = @"C:\legacy\fsr3.dll",
            });
        Assert.Equal(@"C:\sdk\amd_fidelityfx_loader_vk.dll", explicitSynced["ICICLE_FSR_DLL"]);
        Assert.Equal(@"C:\legacy\fsr3.dll", explicitSynced["ICICLE_FSR3_DLL"]);

        // When only ICICLE_FSR3_DLL is provided, it is also synced to ICICLE_FSR_DLL.
        var mirrored = new Dictionary<string, string?>(StringComparer.Ordinal);
        DesktopNativeBindings.SyncUpscalerEnvWith(
            (k, v) => mirrored[k] = v,
            new Dictionary<string, string?>
            {
                ["ICICLE_FSR3_DLL"] = @"C:\legacy\fsr3.dll",
            });
        Assert.Equal(@"C:\legacy\fsr3.dll", mirrored["ICICLE_FSR_DLL"]);
        Assert.Equal(@"C:\legacy\fsr3.dll", mirrored["ICICLE_FSR3_DLL"]);

        // Verify real native icicle_desktop_set_env updates libc getenv() cleanly (managed Environment caches env on Unix).
        var addon = DesktopNativeAddon.Load();
        const string probeKey = "ICICLE_FSR_DLL";
        var saved = Environment.GetEnvironmentVariable(probeKey);
        try
        {
            addon.SetEnv(probeKey, "/opt/fake/fsr.dll");
            if (OperatingSystem.IsLinux())
                Assert.Equal("/opt/fake/fsr.dll", ReadNativeEnvLinux(probeKey));
            addon.SetEnv(probeKey, null);
            if (OperatingSystem.IsLinux())
                Assert.Null(ReadNativeEnvLinux(probeKey));
        }
        finally
        {
            addon.SetEnv(probeKey, saved);
        }
    }

    private static unsafe string? ReadNativeEnvLinux(string name)
    {
        var main = NativeLibrary.GetMainProgramHandle();
        var fn = (delegate* unmanaged[Cdecl]<byte*, nint>)NativeLibrary.GetExport(main, "getenv");
        var utf8 = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* p = utf8)
        {
            var res = fn(p);
            return res == 0 ? null : Marshal.PtrToStringUTF8(res);
        }
    }

    [Fact]
    public void DesktopAudio_HeadlessNull_LoadsWavPlaysUpdatesAndStops()
    {
        var addon = DesktopNativeAddon.Load();
        using var audio = DesktopAudio.Create(addon, headlessNull: true);
        Assert.NotNull(audio);
        Assert.Equal("miniaudio", audio.Backend);
        Assert.Equal(AudioBackendState.Headless, audio.State);
        Assert.Equal(48000, audio.SampleRate);

        var wav = MakeSilentPcmWav(sampleRate: 48000, channels: 2, frames: 480);
        Assert.True(audio.TryLoadClip(1, wav, AudioFormat.Wav));
        Assert.True(audio.TryPlayVoice(10, 1, 0f, new AudioVoiceMix(0.75f, 0.25f, 0f, 20_000f, 1f, Loop: true, Spatial: true)));

        audio.UpdateVoices([new AudioVoiceChange(10, new AudioVoiceMix(0.5f, 0.5f, 0f, 20_000f, 1.25f, Loop: false, Spatial: true))]);
        audio.StopVoice(10);
        audio.UnloadClip(1);

        // Missing clip fails playback cleanly without throwing.
        Assert.False(audio.TryPlayVoice(11, 999, 0f, new AudioVoiceMix(1f, 1f, 0f, 20_000f, 1f, false, false)));

        audio.Dispose();
        Assert.Equal(AudioBackendState.Closed, audio.State);
        Assert.Equal(0, audio.SampleRate);
    }

    [Fact]
    public void DesktopAudio_HeadlessNull_DecodesOggVorbis()
    {
        using var audio = DesktopAudio.Create(DesktopNativeAddon.Load(), headlessNull: true)!;
        audio.LoadClip(1, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Tone.ogg")), AudioFormat.Ogg);
        audio.PlayVoice(10, 1, 0f, new AudioVoiceMix(1f, 1f, 0f, 20_000f, 1f, false, false));
    }

    [Fact]
    public async Task DesktopWindow_HeadlessNull_LifecycleMetricsStateControlsAndDispose()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");

        using var win = DesktopWindow.Create(addon, new DesktopWindowOptions
        {
            Title = "Headless Test",
            Width = 640,
            Height = 360,
            Decorated = false,
            Headless = true,
        });

        Assert.Equal("main", win.Created.Id);
        Assert.Equal("headless", win.Presentation.Mode);
        Assert.False(win.CloseRequested);

        var state = win.State();
        Assert.True(state.Width > 0);
        Assert.True(state.Height > 0);
        Assert.True(state.ScaleFactor > 0);

        Assert.True(win.Control(new WindowControlParams("resize", Width: 800, Height: 600)));
        Assert.Throws<IcicleError>(() => win.Control(new WindowControlParams("resize", Width: 0, Height: 600)));

        // Drag/resize require an active pointer button press; start_resize requires edge.
        Assert.False(win.Control(new WindowControlParams("start_move")));
        Assert.Throws<IcicleError>(() => win.Control(new WindowControlParams("start_resize")));
        Assert.False(win.Control(new WindowControlParams("start_resize", Edge: "se")));

        _ = win.Control(new WindowControlParams("minimize"));
        _ = win.Control(new WindowControlParams("maximize"));
        _ = win.Control(new WindowControlParams("fullscreen"));
        _ = win.Control(new WindowControlParams("restore"));

        win.Input.SetCursor("main", "pointer");
        win.Input.SetPointerLock("main", false);
        win.Input.SetImeState("main", new HostImeState((10, 20, 100, 24)));
        win.Input.SetImeState("main", null);
        await win.Input.WriteClipboardAsync("hello");
        _ = await win.Input.ReadClipboardAsync();
        _ = win.Input.Drain();

        Assert.True(win.Control(new WindowControlParams("close")));
        Assert.True(win.CloseRequested);

        Assert.True(DesktopWindow.SupportsSurface(new NativeWindowHandleInfo("x11", "0x1", "0x2", "")));
        Assert.True(DesktopWindow.SupportsSurface(new NativeWindowHandleInfo("win32", "", "0x2", "")));
        Assert.False(DesktopWindow.SupportsSurface(new NativeWindowHandleInfo("null", "", "", "")));
        Assert.False(DesktopWindow.SupportsSurface(new NativeWindowHandleInfo("cocoa", "", "0x2", "")));
    }

    [Fact]
    public void DesktopWindow_AttachesPointerCoordsToDrops_DiffsGamepads_AndRetriesSurfaceResize()
    {
        var fakeAddon = new FakeDesktopAddon();
        var fakeSurface = new FakeCanvasContext(failFirstAcquire: true);
        var fakeDev = new FakeVulkanDevice();

        using var win = DesktopWindow.Create(fakeAddon, new DesktopWindowOptions
        {
            Width = 100,
            Height = 100,
            Headless = false,
            CreateSurface = _ => fakeSurface,
        });
        Assert.Equal("surface", win.Presentation.Mode);

        // Pointer move + drop attaches last pointer position; gamepad diff emits connect event.
        fakeAddon.NextPoll = new PollEventsResult(
            [new PointerInputEvent("main", PointerPhase.Down, 1, 42, 84, 0, 1)],
            [],
            [new WindowDroppedFilesEvent("main", ["/tmp/a.png"])],
            []);
        fakeAddon.GamepadCount = 1;
        fakeAddon.GamepadButtons[0] = (uint)GamepadButton.A;
        fakeAddon.GamepadAxes[0] = 0.5f;

        var drained = win.Input.Drain();
        var drop = Assert.Single(drained.OfType<DropInputEvent>());
        Assert.Equal(42, drop.X);
        Assert.Equal(84, drop.Y);
        Assert.Equal(["/tmp/a.png"], drop.Paths);

        var gp = Assert.Single(drained.OfType<GamepadInputEvent>());
        Assert.True(gp.Connected);
        Assert.Equal(GamepadButton.A, gp.Buttons);
        Assert.Equal(0.5f, gp.Axes[0]);

        // Now that pointer.buttons != 0, start_move and start_resize succeed.
        Assert.True(win.Control(new WindowControlParams("start_move")));
        Assert.True(win.Control(new WindowControlParams("start_resize", Edge: "nw")));

        // Surface acquire retries once after resyncing metrics on live resize race.
        fakeAddon.Metrics = new WindowMetricsInfo(200, 150, 200, 150, 1.0);
        win.Target.Configure(fakeDev);
        var tex = win.Target.GetCurrentTexture();
        Assert.NotNull(tex);
        Assert.Equal(2, fakeSurface.ConfigureCount);
        win.Target.Present();
        Assert.Equal(1, win.Presentation.PresentedFrames);

        // Minimizing to 0x0 automatically unconfigures surface.
        fakeAddon.NextPoll = new PollEventsResult([], [new WindowResizedEvent("main", 0, 0, 0, 0, 1.0)], [], []);
        _ = win.Input.Drain();
        Assert.Equal(1, fakeSurface.UnconfigureCount);
    }

    [Fact]
    public void DesktopWindow_Drain_SteadyGamepadAllocatesNothing()
    {
        var fakeAddon = new FakeDesktopAddon { GamepadCount = 1 };
        fakeAddon.GamepadButtons[0] = (uint)GamepadButton.A;
        fakeAddon.GamepadAxes[0] = 0.5f;
        using var win = DesktopWindow.Create(fakeAddon, new DesktopWindowOptions { Width = 100, Height = 100, Headless = true });
        Assert.Single(win.Input.Drain().OfType<GamepadInputEvent>());
        for (var i = 0; i < 10; i++) Assert.Empty(win.Input.Drain());

        var allocated = Allocations.Measure(() =>
        {
            for (var i = 0; i < 1000; i++) win.Input.Drain();
        });

        Assert.True(allocated < 1024, $"1000 steady gamepad polls allocated {allocated} bytes.");
    }

    [Fact]
    public async Task InputFocusRouter_ScalesCoords_SwallowsShiftF1_ReturnsOnOutsideClickAndDispose()
    {
        var native = new HostInputQueue();
        var router = new InputFocusRouter(
            "editor",
            native,
            (appId, win) => appId == "main" && win == "viewport" ? (800u, 600u) : null);

        var editorIn = router.InputFor("editor");
        var mainIn = router.InputFor("main");
        router.Retain([("editor", "i-ed"), ("main", "i-1")]);

        // Per-app output caching + IME clear on focus switch.
        var imeState = new HostImeState((1, 2, 3, 4));
        editorIn.SetCursor("main", "text");
        mainIn.SetCursor("viewport", "crosshair");
        mainIn.SetImeState("viewport", imeState);
        Assert.Equal("text", native.Cursors["main"]);

        var rect = new InputFocusRect(100, 50, 400, 300);
        router.SetFocus(new InputFocus("main", "viewport", rect));
        Assert.Equal("crosshair", native.Cursors["main"]);
        Assert.Equal(imeState, native.ImeStates["main"]);
        _ = editorIn.Drain();
        _ = mainIn.Drain();

        // Pointer, wheel, and drop coordinates scale by (800/400 = 2, 600/300 = 2).
        router.Route(
        [
            new PointerInputEvent("main", PointerPhase.Down, 1, 150, 100, 0, 1),
            new WheelInputEvent("main", 200, 150, 0, -1),
            new DropInputEvent("main", 300, 200, ["/tmp/x"]),
            new KeyInputEvent("main", KeyPhase.Down, "KeyW", "w"),
        ]);
        var mainEvents = mainIn.Drain();
        var ptr = Assert.Single(mainEvents.OfType<PointerInputEvent>());
        Assert.Equal("viewport", ptr.Window);
        Assert.Equal(100, ptr.X, 3);
        Assert.Equal(100, ptr.Y, 3);
        var wh = Assert.Single(mainEvents.OfType<WheelInputEvent>());
        Assert.Equal(200, wh.X, 3);
        Assert.Equal(200, wh.Y, 3);
        var dr = Assert.Single(mainEvents.OfType<DropInputEvent>());
        Assert.Equal(400, dr.X, 3);
        Assert.Equal(300, dr.Y, 3);

        // Shift+F1 is swallowed (neither App receives it), returns focus home, lifts held inputs, restores editor cursor & clears IME.
        router.Route([new KeyInputEvent("main", KeyPhase.Down, "F1", "F1", Modifiers: InputModifier.Shift)]);
        Assert.Equal("editor", router.Focus.AppId);
        Assert.Equal("text", native.Cursors["main"]);
        Assert.Null(native.ImeStates["main"]);

        var blurred = mainIn.Drain();
        Assert.DoesNotContain(blurred, e => e is KeyInputEvent { Code: "F1" });
        Assert.Contains(blurred, e => e is KeyInputEvent { Code: "KeyW", Phase: KeyPhase.Up });
        Assert.Contains(blurred, e => e is PointerInputEvent { Phase: PointerPhase.Cancel });
        Assert.Contains(blurred, e => e is FocusInputEvent { Focused: false });

        var editorAfterHandback = editorIn.Drain();
        Assert.DoesNotContain(editorAfterHandback, e => e is KeyInputEvent { Code: "F1" });
        Assert.Contains(editorAfterHandback, e => e is FocusInputEvent { Focused: true });

        // Clicking outside rect hands focus back home and delivers the click to editor.
        router.SetFocus(new InputFocus("main", "viewport", rect));
        _ = editorIn.Drain();
        _ = mainIn.Drain();
        router.Route([new PointerInputEvent("main", PointerPhase.Down, 1, 10, 10, 0, 1)]);
        Assert.Equal("editor", router.Focus.AppId);
        Assert.Contains(editorIn.Drain(), e => e is PointerInputEvent { Phase: PointerPhase.Down, X: 10, Y: 10 });

        // Disposing focused App via Retain returns focus home.
        router.SetFocus(new InputFocus("main", "viewport", rect));
        router.Retain([("editor", "i-ed")]);
        Assert.Equal("editor", router.Focus.AppId);

        // Clipboard is shared across Apps.
        Assert.Equal(string.Empty, await mainIn.ReadClipboardAsync());
    }

    /// <summary>A gamepad says nothing by itself while nothing changes on it.</summary>
    [Fact]
    public void AnAppThatGetsTheFocusKnowsTheGamepadsAndWhatIsHeldOnThemCountsOnceItWasLetGo()
    {
        var router = new InputFocusRouter("main", new HostInputQueue(), static (_, _) => null);
        var input = router.InputFor("main");
        router.Retain([("main", "first")]);
        Assert.Equal((GamepadButton.A, 1f), Heard(GamepadButton.A, 1f));

        router.Retain([("main", "again")]);
        Assert.Equal((GamepadButton.None, 0f), Told());
        Assert.Equal((GamepadButton.None, 0f), Heard(GamepadButton.A, 0.9f));
        Assert.Equal((GamepadButton.B, 0f), Heard(GamepadButton.A | GamepadButton.B, 0.8f));
        Assert.Equal((GamepadButton.None, 0f), Heard(GamepadButton.None, 0f));
        Assert.Equal((GamepadButton.A, 1f), Heard(GamepadButton.A, 1f));

        router.Route([new GamepadInputEvent("main", 1, false, GamepadButton.None, new float[6])]);
        _ = input.Drain();
        router.Retain([("main", "once more")]);
        Assert.Empty(input.Drain().OfType<GamepadInputEvent>());

        // The one before lost the focus with the window, and the next one hears of it as well.
        router.Route([new FocusInputEvent("main", false)]);
        router.Retain([("main", "unseen")]);
        Assert.False(Assert.IsType<FocusInputEvent>(Assert.Single(input.Drain())).Focused);

        (GamepadButton, float) Heard(GamepadButton buttons, float axis)
        {
            router.Route([new GamepadInputEvent("main", 1, true, buttons, [axis, 0, 0, 0, 0, 0])]);
            return Told();
        }
        (GamepadButton, float) Told()
        {
            var pad = Assert.Single(input.Drain().OfType<GamepadInputEvent>());
            Assert.Equal((1, true), (pad.GamepadId, pad.Connected));
            return (pad.Buttons, pad.Axes[0]);
        }
    }

    [Fact]
    public void DesktopUpscaler_AutoSkipsBuiltinVulkanCompute_ExplicitNeverSilentDowngrades_AndVulkanInterop()
    {
        var probeBuiltinOnly = new DesktopUpscalerProbeSummary(
            new VulkanProbeResult(true, "libvulkan.so.1", "", []),
            new UpscalerProbeReport("linux", UpscaleKind.Fsr3,
            [
                MakeBackend(UpscaleKind.Dlss, false, false, "libnvidia-ngx-dlss.so", "missing"),
                MakeBackend(UpscaleKind.Xess, false, false, "libxess.dll", "windows only"),
                MakeBackend(UpscaleKind.Fsr4, false, false, "amd_fidelityfx_loader_vk.dll", "windows only"),
                MakeBackend(UpscaleKind.Fsr3, true, true, DesktopUpscaler.BuiltinVulkanComputeLib),
                MakeBackend(UpscaleKind.DirectSr, false, false, "DirectSR.dll", "windows only"),
                MakeBackend(UpscaleKind.MetalFx, false, false, "MetalFX.framework", "macos only"),
            ]));

        // auto MUST skip builtin-vulkan-compute and fall back to tsr!
        var autoDiag = DesktopUpscaler.Diagnose("auto", probeBuiltinOnly, GpuAdapterPreference.Hardware);
        Assert.True(autoDiag.Available);
        Assert.Equal(UpscaleKind.Tsr, autoDiag.Resolved);

        // Explicit fsr3 on hardware succeeds (builtin-vulkan-compute is allowed when explicitly chosen).
        var explicitFsr = DesktopUpscaler.Diagnose("fsr3", probeBuiltinOnly, GpuAdapterPreference.Hardware);
        Assert.True(explicitFsr.Available);
        Assert.Equal(UpscaleKind.Fsr3, explicitFsr.Resolved);

        // Explicit fsr3 on software adapter MUST fail without silent fallback.
        var explicitSoft = DesktopUpscaler.Diagnose("fsr3", probeBuiltinOnly, GpuAdapterPreference.Software);
        Assert.False(explicitSoft.Available);
        Assert.Null(explicitSoft.Resolved);
        Assert.Contains("software", explicitSoft.Reason);

        // Explicit unavailable backend fails without silent fallback.
        var explicitDlss = DesktopUpscaler.Diagnose("dlss", probeBuiltinOnly, GpuAdapterPreference.Hardware);
        Assert.False(explicitDlss.Available);
        Assert.Contains("dlss", explicitDlss.Reason);

        // auto picks highest-priority external vendor SDK (dlss > xess > fsr4 > fsr3 > directsr > metalfx).
        var probeExternal = new DesktopUpscalerProbeSummary(
            new VulkanProbeResult(true, "libvulkan.so.1", "", []),
            new UpscalerProbeReport("linux", null,
            [
                MakeBackend(UpscaleKind.Fsr3, true, true, "libffx_fsr3.so"),
                MakeBackend(UpscaleKind.Xess, true, true, "libxess.dll"),
            ]));
        var autoExt = DesktopUpscaler.Diagnose("auto", probeExternal, GpuAdapterPreference.Hardware);
        Assert.Equal(UpscaleKind.Xess, autoExt.Resolved);

        // Zero-copy Vulkan interop: rejects non-rgba16float, clears first-use output once, transitions textures, destroys on device.Lost.
        var fakeAddon = new FakeDesktopAddon { UpscalerReport = probeBuiltinOnly.Upscalers };
        var upscaler = DesktopUpscaler.Create("fsr3", fakeAddon);
        var dev = new FakeVulkanDevice();
        using var ctx = upscaler.CreateContext(dev, new NativeUpscalerConfig((640, 360), (1280, 720), GpuTextureFormat.Rgba16Float, GpuTextureFormat.Depth32Float, GpuTextureFormat.Rg16Float, UpscaleQuality.Quality, Hdr: true, DepthInverted: false));

        var badFmt = new FakeVulkanTexture(GpuTextureFormat.Rgba8Unorm, GpuTextureUsage.TextureBinding, 100);
        var color = new FakeVulkanTexture(GpuTextureFormat.Rgba16Float, GpuTextureUsage.TextureBinding, 101);
        var output = new FakeVulkanTexture(GpuTextureFormat.Rgba16Float, GpuTextureUsage.RenderAttachment | GpuTextureUsage.StorageBinding, 102);
        var depth = new FakeVulkanTexture(GpuTextureFormat.Depth32Float, GpuTextureUsage.TextureBinding, 103);
        var motion = new FakeVulkanTexture(GpuTextureFormat.Rg16Float, GpuTextureUsage.TextureBinding, 104);
        NativeUpscalerDispatchInputs Inputs(IGpuTexture from, bool reset) =>
            new(from, depth, motion, null, output, (640, 360), (1280, 720), (0, 0), (1, 1), 16, 1f, 1f, reset, 0.1f, 100f, 1f, 0f);

        Assert.False(ctx.Evaluate(Inputs(badFmt, reset: false)));
        Assert.True(ctx.Evaluate(Inputs(color, reset: true)));
        Assert.True(ctx.Evaluate(Inputs(color, reset: false)));
        Assert.Equal(1, dev.ClearPassCount); // initialized only once
        Assert.Equal(2, dev.TransitionCount);

        dev.TriggerLost();
        Assert.True(ctx.IsDisposed);
        Assert.Equal(1, fakeAddon.DestroyedUpscalerContexts);
    }

    [Fact]
    public void NativeDlss_WithLoadableLibrary_IsUnavailableAndRefusesContextBecauseDispatchIsNotImplemented()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var addon = DesktopNativeAddon.Load();
        var saved = Environment.GetEnvironmentVariable("ICICLE_DLSS_SO");
        try
        {
            // Any loadable shared library stands in for the NGX runtime.
            Environment.SetEnvironmentVariable("ICICLE_DLSS_SO", "libc.so.6");
            addon.SyncUpscalerEnv();

            var dlss = Assert.Single(addon.ProbeUpscalers().Backends, b => b.Kind == UpscaleKind.Dlss);
            Assert.False(dlss.Available);
            Assert.Contains("not implemented", dlss.Reason, StringComparison.Ordinal);

            var err = Assert.Throws<IcicleError>(() => addon.CreateUpscalerContext(
                new UpscalerContextCreateRequest("dlss", 640, 360, 1280, 720, "quality", true, true)));
            Assert.Contains("not implemented", err.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ICICLE_DLSS_SO", saved);
            addon.SyncUpscalerEnv();
        }
    }

    private static byte[] MakeMinimalSfnt(ushort startCp, ushort endCp)
    {
        var buf = new byte[72];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), 16);
        "cmap"u8.CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20, 4), 28);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(24, 4), 44);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(32, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(34, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(36, 4), 12);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(40, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(42, 2), 32);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(46, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(48, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(50, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(54, 2), endCp);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(56, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(60, 2), startCp);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(62, 2), 0xFFFF);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(64, 2), unchecked((short)(1 - startCp)));
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(66, 2), 1);
        return buf;
    }

    [Fact]
    public async Task SystemFontFallback_VerifiesSfntCoverageAndCachesFilesAndFcMatch()
    {
        var invalidFcCalls = 0;
        var invalidReads = 0;
        var rejectInvalid = SystemFontFallback.Create(new SystemFontFallbackOptions(
            Platform: OSPlatform.Linux,
            FcMatchAsync: _ => { Interlocked.Increment(ref invalidFcCalls); return Task.FromResult("/fake/font.ttf\n0\nFakeSans\n"); },
            ReadFileAsync: _ => { Interlocked.Increment(ref invalidReads); return Task.FromResult(new byte[32]); }));
        Assert.Null(await rejectInvalid(0x4E2D));
        Assert.Null(await rejectInvalid(0x4E2D));
        Assert.Equal(1, invalidFcCalls);
        Assert.Equal(1, invalidReads);

        // Linux reuses already-loaded font bytes for distinct codepoints it already covers without re-running fc-match.
        var cjkFont = MakeMinimalSfnt(0x4E00, 0x4E50);
        var linuxFcCalls = 0;
        var linuxReads = 0;
        var linuxFallback = SystemFontFallback.Create(new SystemFontFallbackOptions(
            Platform: OSPlatform.Linux,
            FcMatchAsync: _ => { Interlocked.Increment(ref linuxFcCalls); return Task.FromResult("/fonts/cjk.ttf\n0\nTestCJK\n"); },
            ReadFileAsync: _ => { Interlocked.Increment(ref linuxReads); return Task.FromResult(cjkFont); }));
        var first = await linuxFallback(0x4E2D);
        var second = await linuxFallback(0x4E2E);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal("TestCJK", second!.Name);
        Assert.Equal(1, linuxFcCalls);
        Assert.Equal(1, linuxReads);

        // Windows caches candidate font files (including misses) so .ttc files are read at most once.
        var winReads = 0;
        var winFallback = SystemFontFallback.Create(new SystemFontFallbackOptions(
            Platform: OSPlatform.Windows,
            Env: new Dictionary<string, string?> { ["WINDIR"] = @"C:\Windows" },
            ReadFileAsync: path =>
            {
                Interlocked.Increment(ref winReads);
                return path.EndsWith("msyh.ttc", StringComparison.OrdinalIgnoreCase)
                    ? Task.FromResult(cjkFont)
                    : Task.FromException<byte[]>(new FileNotFoundException());
            }));
        Assert.NotNull(await winFallback(0x4E10));
        Assert.NotNull(await winFallback(0x4E11));
        Assert.Null(await winFallback(0x03B1));
        var readsAfterMiss = winReads;
        Assert.Null(await winFallback(0x03B2));
        Assert.Equal(readsAfterMiss, winReads);
    }

    [Fact]
    public async Task PublishedDesktopStopsOnceOnAFailedStepWithoutRevealingDetails()
    {
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");
        var count = 0;
        var game = new PluginDefinition("test.fault", register: [
            SystemDefinition.Define("test.fail", _ =>
            {
                count++;
                throw new InvalidOperationException("private-path");
            }, on: CoreSchedules.Update),
        ]);
        var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = game, GpuAdapter = GpuAdapterPreference.Software },
                Window = new DesktopWindowOptions { Width = 160, Height = 100, Headless = true },
                WatchCode = false,
            },
            MaxFrames = 5,
            StopOnFailure = true,
        });
        Assert.False(result.Ok);
        Assert.Matches("^ICICLE-STEP-[0-9]+$", result.FailureCode);
        Assert.Equal(1, result.Frames);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task DesktopStoreOfAGamePluginIsNamedAfterThePluginNotTheTitle()
    {
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");
        string? root = null;
        var game = new PluginDefinition("test.store", startSync: (ctx, _) =>
            root = ((NativeStorage)((PlayerSide.Storage)ctx.World.GetObjectResource<HostStorage>(StoragePlugin.Resource)!).Host).Root);
        var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = game, GpuAdapter = GpuAdapterPreference.Software },
                Window = new DesktopWindowOptions { Title = "Window Title", Width = 160, Height = 100, Headless = true },
                WatchCode = false,
            },
            MaxFrames = 1,
        });
        Assert.True(result.Ok);
        Assert.Equal("test.store", Path.GetFileName(root));
    }

    [Fact]
    public async Task TheGameTakesItsFirstStepWhenTheSplashScreenHasBeenThereForAWhileAndThenGoesOn()
    {
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");
        using var enough = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var steps = new List<(TimeSpan At, double Time)>();
        var started = TimeSpan.Zero;
        DesktopWindow? window = null;
        var pictures = 0;
        var clock = Stopwatch.StartNew();
        var game = new PluginDefinition("test.splash",
            register: [SystemDefinition.Define("test.step", on: CoreSchedules.Update, paramsMap: new() { ["time"] = SystemParam.Res(CoreResources.Time) }, run: ctx =>
            {
                if (steps.Count == 0) pictures = window!.Presentation.PresentedFrames - pictures;
                steps.Add((clock.Elapsed, ctx.Resource<TimeData>("time").Elapsed));
                if (steps.Count == 5) enough.Cancel();
            })],
            startSync: (ctx, _) => ctx.World.Spawn(CoreComponents.Transform.Init(), CameraComponents.Camera.Init(), CameraComponents.Projection.Init()));
        // Nothing but the Game asks for frames: no bound on their number.
        await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = game, Engine = new([RenderPlugins.Default], []), GpuAdapter = GpuAdapterPreference.Software },
                Window = new DesktopWindowOptions { Width = 160, Height = 100, Headless = true },
                WatchCode = false,
                SplashScreen = true,
            },
            OnStarted = (host, _) =>
            {
                window = host.Window;
                pictures = window.Presentation.PresentedFrames;
                started = clock.Elapsed;
                return Task.CompletedTask;
            },
        }, enough.Token);
        Assert.Equal(5, steps.Count);
        Assert.True(steps[0].At >= SplashScreen.Shortest, $"It took its first Step at {steps[0].At}.");
        // On a machine that is slow to start the App, the splash screen has been there long enough by then.
        if (started < SplashScreen.Shortest / 2)
        {
            Assert.True(steps[0].At - started >= SplashScreen.Shortest / 2, $"It took its first Step at {steps[0].At}, and had started at {started}.");
            Assert.True(pictures > 0, "The window showed nothing new while the Game waited.");
        }
        // However long the first picture took, the Game has not seen it.
        Assert.Equal(0.0, steps[1].Time);
    }

    private sealed class EndlessFiles : IAssetSource
    {
        public string Id => "test.endless";
        public string Prefix => "endless/";
        public async Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return [];
        }
    }

    /// <param name="atOnce">Whether it does while the splash screen is still held, and not only while it waits for its first picture.</param>
    /// <param name="loads">Whether the next App starts for longer than the splash screen is held.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AGameThatStartsAgainBeforeItsFirstPictureWaitsForThatOfTheNextAppAndGoesOn(bool atOnce, bool loads)
    {
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");
        using var enough = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var steps = 0;
        var waits = false;
        App? first = null, next = null;
        async Task StartAgainAsync()
        {
            while (!atOnce && AppDriver.GetPaused(first!) != true) await Task.Yield();
            await first!.Host.StartAgainAsync(new StartData(1, new byte[] { 1 }));
        }
        // So that its own picture is never whole.
        static void LoadForever(App app) => app.Assets.Load("icicle.material:endless/Red.material");
        IPlugin Game() => new PluginDefinition("test.again",
            register: [new EndlessFiles(), SystemDefinition.Define("test.step", on: CoreSchedules.Update, run: (StartData start, TimeData time) =>
            {
                if (start.Data.IsEmpty)
                {
                    if (time.Frame != 0) return;
                    if (atOnce) return;
                    LoadForever(first!);
                    _ = StartAgainAsync();
                    return;
                }
                if (++steps == 1) waits = next!.AwaitsPicture;
                if (steps == 5) enough.Cancel();
            })],
            start: async (ctx, _, cancel) =>
            {
                ctx.World.Spawn(CoreComponents.Transform.Init(), CameraComponents.Camera.Init(), CameraComponents.Projection.Init());
                if (loads && !ctx.World.Resource<StartData>().Data.IsEmpty) await Task.Delay(SplashScreen.Shortest * 1.25, cancel);
            });
        await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GameFactory = _ => Game(), Engine = new([RenderPlugins.Default], []), GpuAdapter = GpuAdapterPreference.Software },
                Window = new DesktopWindowOptions { Width = 160, Height = 100, Headless = true },
                WatchCode = false,
                SplashScreen = true,
            },
            OnStarted = (host, started) =>
            {
                if (first is not null)
                {
                    next = started;
                    return Task.CompletedTask;
                }
                first = started;
                if (atOnce && !loads) LoadForever(first);
                if (atOnce) _ = StartAgainAsync();
                return Task.CompletedTask;
            },
        }, enough.Token);
        Assert.Equal(5, steps);
        // With a long start the picture of the first App was there already.
        if (!loads) Assert.True(waits, "The splash screen does not cover the next App.");
    }

    [Fact]
    public async Task DesktopDriver_HeadlessRun_StepsGameBeforeEditorAndStopsAtMaxFrames()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");

        var order = new List<string>();
        var game = new PluginDefinition(
            "test.game",
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [SystemDefinition.Define("test.g", _ => order.Add("game"))]));
        var editor = new PluginDefinition(
            "test.editor",
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [SystemDefinition.Define("test.e", _ => order.Add("editor"))]));

        var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = game, GpuAdapter = GpuAdapterPreference.Software },
                Window = new DesktopWindowOptions { Title = "Driver Test", Width = 320, Height = 200, Headless = true },
                Editor = _ => editor,
                FixedDt = 1.0 / 60.0,
                Upscaler = "auto",
                WatchCode = false,
            },
            MaxFrames = 3,
            Http = new HttpServeOptions(Port: 0),
        });

        Assert.True(result.Ok);
        Assert.Equal("desktop", result.Host);
        Assert.Equal("headless", result.Mode);
        Assert.Equal(3, result.Frames);
        Assert.Equal(UpscaleKind.Tsr, result.UpscalerDiagnostic.Resolved);
        Assert.NotNull(result.Url);
        Assert.Equal(["game", "editor", "game", "editor", "game", "editor"], order);
    }

    [Fact]
    public async Task DesktopDriver_HeadlessRun_AppliesUpscaleQualityAndSharpnessWhenEnabled()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");

        var ran = 0;
        var hadRv = false;
        Icicle.Render.UpscalingSettings? seen = null;
        var capture = new PluginDefinition(
            "test.upscale.capture",
            build: (app, _) => app.AddSystems(
                CoreSchedules.Update,
                [
                    SystemDefinition.Define(
                        "test.upscale.read",
                        ctx =>
                        {
                            ran++;
                            var rv = ctx.World.GetObjectResource<Icicle.Render.RenderViews>(
                                Icicle.Render.RenderViews.Resource);
                            hadRv = rv is not null;
                            seen = rv?.UpscalingSetting("main");
                        },
                        paramsMap: new() { ["world"] = SystemParam.World() }),
                ]));

        var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs
                {
                    GamePlugin = capture,
                    Engine = new([Icicle.Render.RenderPlugins.Default], []),
                    GpuAdapter = GpuAdapterPreference.Software,
                },
                Window = new DesktopWindowOptions { Title = "Upscale Test", Width = 160, Height = 100, Headless = true },
                FixedDt = 1.0 / 60.0,
                Upscaler = "wgsl-fsr",
                WatchCode = false,
            },
            UpscaleQuality = UpscaleQuality.Balanced,
            UpscaleSharpness = 0.25,
            MaxFrames = 1,
        });

        Assert.True(result.Ok);
        Assert.True(ran > 0, $"Expected Update to run, ran={ran}");
        Assert.True(hadRv, "Expected RenderViews resource");
        Assert.NotNull(seen);
        Assert.Equal("wgsl-fsr", seen!.Backend);
        Assert.Equal(UpscaleQuality.Balanced, seen.Quality);
        Assert.Equal(0.25f, seen.Sharpness, precision: 3);

        seen = new Icicle.Render.UpscalingSettings("sentinel", UpscaleQuality.Quality, 0.5f);
        await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs
                {
                    GamePlugin = capture,
                    Engine = new([Icicle.Render.RenderPlugins.Default], []),
                    GpuAdapter = GpuAdapterPreference.Software,
                },
                Window = new DesktopWindowOptions { Title = "Upscale Off Test", Width = 160, Height = 100, Headless = true },
                FixedDt = 1.0 / 60.0,
                Upscaler = "none",
                WatchCode = false,
            },
            UpscaleQuality = UpscaleQuality.Performance,
            UpscaleSharpness = 0.9,
            MaxFrames = 1,
        });

        Assert.Null(seen);

        // A Game that does not render still runs, and is told that the flags did nothing.
        App? main = null;
        var noRenderResult = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs
                {
                    GamePlugin = new PluginDefinition("test.upscale.norender"),
                    GpuAdapter = GpuAdapterPreference.Software,
                },
                Editor = host =>
                {
                    main = host.TryGetApp("main");
                    return new PluginDefinition("test.editor");
                },
                Window = new DesktopWindowOptions { Title = "No Render Test", Width = 160, Height = 100, Headless = true },
                FixedDt = 1.0 / 60.0,
                Upscaler = "wgsl-fsr",
                WatchCode = false,
            },
            UpscaleQuality = UpscaleQuality.Balanced,
            UpscaleSharpness = 0.25,
            MaxFrames = 1,
        });
        Assert.True(noRenderResult.Ok);
        Assert.Contains("--upscaler", Assert.Single(main!.Log.Read(minLevel: LogLevel.Warn).Records).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopDriver_GivesTheUpscalingFlagsToEachMainTheHostStarts()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");
        var project = Directory.CreateTempSubdirectory("icicle-upscale-").FullName;
        TestProject.Write(project, "public static class Game { public static Icicle.Core.IPlugin CreatePlugin() => new Icicle.Core.PluginDefinition(\"game.opened\"); }");
        using var stop = new CancellationTokenSource();
        NativeAppHost? host = null;

        var run = DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs
                {
                    GameFactory = static _ => new PluginDefinition("test.game"),
                    Engine = new([Icicle.Render.RenderPlugins.Default], []),
                    GpuAdapter = GpuAdapterPreference.Software,
                    Mode = AppMode.Edit,
                },
                Editor = started =>
                {
                    host = started;
                    return new PluginDefinition("test.editor");
                },
                Window = new DesktopWindowOptions { Title = "Upscale Again Test", Width = 160, Height = 100, Headless = true },
                Upscaler = "tsr",
                WatchCode = false,
            },
            UpscaleQuality = UpscaleQuality.Balanced,
        }, stop.Token);
        try
        {
            await WaitUntilAsync(() => run.IsCompleted || host?.TryGetApp("editor") is not null);
            (string?, UpscaleQuality?) Asked()
            {
                var main = host!.TryGetApp("main")!;
                Icicle.Render.UpscalingSettings? asked = null;
                main.BetweenSteps(() => asked = main.World.GetObjectResource<Icicle.Render.RenderViews>(
                    Icicle.Render.RenderViews.Resource)!.UpscalingSetting("main"));
                return (asked?.Backend, asked?.Quality);
            }

            await host!.RebuildAsync("main");
            Assert.Equal(("tsr", UpscaleQuality.Balanced), Asked());

            await host.OpenProjectAsync(project);
            Assert.Equal(("tsr", UpscaleQuality.Balanced), Asked());
        }
        finally
        {
            stop.Cancel();
            await run;
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public async Task DesktopDriver_HeadlessRun_NamedUpscalerAloneEnablesUpscalingOnMain_AndAutoAloneLeavesItOff()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");

        async Task<Icicle.Render.UpscalingSettings?> RunWith(string upscaler, Icicle.Render.UpscalingSettings? own = null, UpscaleQuality? quality = null)
        {
            Icicle.Render.UpscalingSettings? seen = null;
            var capture = new PluginDefinition(
                "test.upscale.named",
                requires: [Icicle.Render.RenderPlugins.Default],
                startSync: (ctx, _) => ctx.World.GetObjectResource<Icicle.Render.RenderViews>(
                    Icicle.Render.RenderViews.Resource)!.SetUpscaling("main", own),
                build: (app, _) => app.AddSystems(
                    CoreSchedules.Update,
                    [
                        SystemDefinition.Define(
                            "test.upscale.named.read",
                            ctx => seen = ctx.World.GetObjectResource<Icicle.Render.RenderViews>(
                                Icicle.Render.RenderViews.Resource)?.UpscalingSetting("main"),
                            paramsMap: new() { ["world"] = SystemParam.World() }),
                    ]));
            var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
            {
                Host = new DesktopAppHostOptions
                {
                    Addon = addon,
                    App = new AppLaunchInputs(Inspection: null)
                    {
                        GamePlugin = capture,
                        Engine = new([Icicle.Render.RenderPlugins.Default], []),
                        GpuAdapter = GpuAdapterPreference.Software,
                    },
                    Window = new DesktopWindowOptions { Title = "Named Upscaler Test", Width = 160, Height = 100, Headless = true },
                    FixedDt = 1.0 / 60.0,
                    Upscaler = upscaler,
                    WatchCode = false,
                },
                MaxFrames = 1,
                UpscaleQuality = quality,
            });
            Assert.True(result.Ok);
            return seen;
        }

        Assert.Equal("tsr", (await RunWith("tsr"))?.Backend);
        Assert.Null(await RunWith("auto"));
        var own = new Icicle.Render.UpscalingSettings("wgsl-fsr", UpscaleQuality.Quality, 0.5f);
        Assert.Equal(own, await RunWith("auto", own));
        Assert.Null(await RunWith("none", own));
        // A flag changes what it names and leaves the rest as it is.
        Assert.Equal(own with { Quality = UpscaleQuality.Performance }, await RunWith("auto", own, UpscaleQuality.Performance));
        Assert.Equal(own with { Backend = "tsr" }, await RunWith("tsr", own));
    }

    [Fact]
    public async Task DesktopDriver_MinimizedWindow_WaitsOnWindowEventsInsteadOfSpinning()
    {
        var addon = new FakeDesktopAddon { Minimized = true };
        using var stop = new CancellationTokenSource();
        var ticks = 0;
        var counter = new PluginDefinition(
            "test.minimized",
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [SystemDefinition.Define("test.minimized.tick", _ =>
            {
                if (Interlocked.Increment(ref ticks) == 1) stop.CancelAfter(300);
            })]));

        await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = counter, GpuAdapter = GpuAdapterPreference.Software },
                Window = new DesktopWindowOptions { Title = "Minimized Test", Width = 320, Height = 200, Headless = true },
                Upscaler = "auto",
                WatchCode = false,
            },
        }, stop.Token);

        Assert.True(ticks <= 10, $"Expected the minimized loop to block on window events, but it ticked {ticks} times in 300 ms.");
        Assert.NotEmpty(addon.WaitTimeouts);
    }

    [Fact]
    public async Task DesktopDriver_IdleVisibleWindow_WaitsOnWindowEventsAndWakesForARedraw()
    {
        // Only a wake ends this wait early, so a missed wake shows up as a hang, not as a slow pass.
        var addon = new FakeDesktopAddon { WaitOverride = TimeSpan.FromSeconds(30) };
        using var stop = new CancellationTokenSource();
        IRedrawRequest? redraw = null;
        var runs = 0;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var redrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var game = new PluginDefinition(
            "test.idle",
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [SystemDefinition.Define(
                "test.idle.count",
                ctx =>
                {
                    if (++runs == 1)
                    {
                        redraw = ctx.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest);
                        ((AppDriver)redraw!).Pause();
                        paused.TrySetResult();
                    }
                    else redrawn.TrySetResult();
                },
                paramsMap: new() { ["world"] = SystemParam.World() },
                edit: EditPolicy.Run)]));

        var run = DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = game, GpuAdapter = GpuAdapterPreference.Software },
                Window = new DesktopWindowOptions { Title = "Idle Test", Width = 320, Height = 200, Headless = true },
                Upscaler = "auto",
                WatchCode = false,
            },
        }, stop.Token);

        await paused.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(300);
        redraw!.Request();
        await redrawn.Task.WaitAsync(TimeSpan.FromSeconds(2));
        stop.Cancel();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(result.Frames <= 10, $"Expected the idle loop to block on window events, but it ran {result.Frames} frames.");
        Assert.NotEmpty(addon.WaitTimeouts);
    }

    [Fact]
    public async Task DesktopDriver_IdleEditModeApp_StepsOnceForNativeInputAndOnceForAResize()
    {
        var addon = new FakeDesktopAddon { WaitOverride = TimeSpan.FromSeconds(30) };
        using var stop = new CancellationTokenSource();
        var runs = 0;
        var stepped = new SemaphoreSlim(0);
        var game = new PluginDefinition(
            "test.edit.idle",
            build: (app, _) => app.AddSystems(CoreSchedules.PostUpdate, [SystemDefinition.Define(
                "test.edit.idle.count",
                _ =>
                {
                    Interlocked.Increment(ref runs);
                    stepped.Release();
                })]));

        var run = DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = game, GpuAdapter = GpuAdapterPreference.Software, Mode = AppMode.Edit },
                Window = new DesktopWindowOptions { Title = "Edit Idle Test", Width = 320, Height = 200, Headless = true },
                Upscaler = "auto",
                WatchCode = false,
            },
        }, stop.Token);

        Assert.True(await stepped.WaitAsync(TimeSpan.FromSeconds(30)));
        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref runs));

        addon.NextPoll = new PollEventsResult([new KeyInputEvent("main", KeyPhase.Down, "KeyA", "a")], [], [], []);
        addon.PostEmptyEvent();
        Assert.True(await stepped.WaitAsync(TimeSpan.FromSeconds(2)));

        addon.NextPoll = new PollEventsResult([], [new WindowResizedEvent("main", 400, 300, 400, 300, 1.0)], [], []);
        addon.PostEmptyEvent();
        Assert.True(await stepped.WaitAsync(TimeSpan.FromSeconds(2)));

        await Task.Delay(300);
        stop.Cancel();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(3, Volatile.Read(ref runs));
        Assert.True(result.Frames <= 12, $"Expected the idle Edit Mode loop to block on window events, but it ran {result.Frames} frames.");
    }

    [Fact]
    public async Task DesktopDriver_MaxFramesWithIdleEditModeApp_StepsEveryFrameWithoutWaitingForEvents()
    {
        var addon = new FakeDesktopAddon { WaitOverride = TimeSpan.FromSeconds(30) };
        var runs = 0;
        var game = new PluginDefinition(
            "test.edit.frames",
            build: (app, _) => app.AddSystems(CoreSchedules.PostUpdate, [SystemDefinition.Define(
                "test.edit.frames.count",
                _ => Interlocked.Increment(ref runs))]));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = game, GpuAdapter = GpuAdapterPreference.Software, Mode = AppMode.Edit },
                Window = new DesktopWindowOptions { Title = "Edit Frames Test", Width = 320, Height = 200, Headless = true },
                Upscaler = "auto",
                WatchCode = false,
            },
            MaxFrames = 20,
        }).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(20, result.Frames);
        Assert.Equal(20, Volatile.Read(ref runs));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"The run took {sw.Elapsed}.");
    }

    [Fact]
    public async Task DesktopDriver_MaxFramesWithPausedApp_RunsWithoutWaitingForEvents()
    {
        var addon = new FakeDesktopAddon { WaitOverride = TimeSpan.FromSeconds(30) };
        var game = new PluginDefinition(
            "test.paused.frames",
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [SystemDefinition.Define(
                "test.paused.frames.pause",
                ctx => ((AppDriver)ctx.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)!).Pause(),
                paramsMap: new() { ["world"] = SystemParam.World() })]));

        var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = game, GpuAdapter = GpuAdapterPreference.Software },
                Window = new DesktopWindowOptions { Title = "Paused Frames Test", Width = 320, Height = 200, Headless = true },
                Upscaler = "auto",
                WatchCode = false,
            },
            MaxFrames = 20,
        }).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(20, result.Frames);
    }

    private sealed class FakeDesktopAddon : IDesktopNativeAddon
    {
        public PollEventsResult NextPoll { get; set; } = new([], [], [], []);
        public WindowMetricsInfo Metrics { get; set; } = new(100, 100, 100, 100, 1.0);
        public int GamepadCount { get; set; }
        public uint[] GamepadButtons { get; } = new uint[4];
        public float[] GamepadAxes { get; } = new float[24];
        public UpscalerProbeReport UpscalerReport { get; set; } = new("linux", null, []);
        public int DestroyedUpscalerContexts { get; private set; }
        public bool Minimized { get; set; }
        public ConcurrentQueue<double> WaitTimeouts { get; } = new();
        public TimeSpan? WaitOverride { get; set; }
        private readonly AutoResetEvent _posted = new(false);

        public void SetEnv(string name, string? value) { }
        public void SyncUpscalerEnv(IReadOnlyDictionary<string, string?>? env = null) { }
        public string LastError() => string.Empty;
        public string LastReason() => string.Empty;
        public DesktopAddonVersion GetVersion() => new("0.3.0", 1, "linux", "x64", true, "3.4", "x11", "C");
        public VulkanProbeResult ProbeVulkan() => new(true, "libvulkan.so.1", "", []);
        public UpscalerProbeReport ProbeUpscalers() => UpscalerReport;
        public CreatedWindowInfo CreateWindow(string id, string title, int width, int height, bool decorated, bool hidden) =>
            new(id, 1, width, height, Minimized ? 0 : width, Minimized ? 0 : height, 1.0, new NativeWindowHandleInfo("x11", "0x10", "0x20", ""));
        public bool DestroyWindow(string windowId) => true;
        public WindowMetricsInfo GetWindowMetrics(string windowId) => Metrics;
        public bool SetWindowSize(string windowId, int width, int height) => true;
        public bool MinimizeWindow(string windowId) => true;
        public bool ToggleMaximizeWindow(string windowId) => true;
        public bool RestoreWindow(string windowId) => true;
        public bool SetWindowFullscreen(string windowId, bool fullscreen) => true;
        public NativeWindowFlags GetWindowState(string windowId) => new(false, false, false, true);
        public bool StartWindowDrag(string windowId, string mode) => true;
        public string GetClipboardText(string windowId) => string.Empty;
        public bool SetClipboardText(string windowId, string text) => true;
        private static readonly PollEventsResult EmptyPoll = new([], [], [], []);
        public PollEventsResult PollEvents()
        {
            var r = NextPoll;
            NextPoll = EmptyPoll;
            return r;
        }
        public void WaitEvents(double timeoutSeconds)
        {
            WaitTimeouts.Enqueue(timeoutSeconds);
            _posted.WaitOne(WaitOverride ?? TimeSpan.FromSeconds(timeoutSeconds));
        }
        public void PostEmptyEvent() => _posted.Set();
        public bool SetImeState(string windowId, HostImeState? state) => true;
        public bool SetCursor(string windowId, string cursor) => true;
        public bool SetPointerLock(string windowId, bool locked) => true;
        public uint PollGamepads(Span<int> outIds, Span<uint> outButtons, Span<float> outAxes)
        {
            for (var i = 0; i < GamepadCount; i++)
            {
                outIds[i] = i;
                outButtons[i] = GamepadButtons[i];
                GamepadAxes.AsSpan(i * 6, 6).CopyTo(outAxes.Slice(i * 6, 6));
            }
            return (uint)GamepadCount;
        }
        public ulong CreateUpscalerContext(UpscalerContextCreateRequest request) => 77UL;
        public UpscalerEvaluateResult EvaluateUpscaler(ulong contextId, UpscalerEvaluateRequest request) => new(true, true, "ok");
        public bool DestroyUpscalerContext(ulong contextId) { DestroyedUpscalerContexts++; return true; }
        public ulong AudioCreate(bool headlessNull) => 0;
        public void AudioDestroy(ulong handle) { }
        public int AudioGetState(ulong handle) => 0;
        public uint AudioGetSampleRate(ulong handle) => 48000;
        public bool AudioLoadClip(ulong handle, uint clipId, ReadOnlySpan<byte> data) => true;
        public void AudioUnloadClip(ulong handle, uint clipId) { }
        public bool AudioPlayVoice(ulong handle, uint voiceId, uint clipId, float offsetSeconds, in AudioVoiceMix mix) => true;
        public void AudioUpdateVoices(ulong handle, ReadOnlySpan<AudioVoiceChange> changes) { }
        public void AudioStopVoice(ulong handle, uint voiceId) { }
        public void AudioSetRoom(ulong handle, uint room, ReadOnlySpan<float> left, ReadOnlySpan<float> right) { }
        public void AudioSetOutput(ulong handle, in AudioOutput output) { }
        public bool AudioRead(ulong handle, Span<float> both) => false;
    }

    private sealed class FakeCanvasContext(bool failFirstAcquire) : IGpuCanvasContext
    {
        private bool _failedOnce;
        public int ConfigureCount { get; private set; }
        public int UnconfigureCount { get; private set; }
        public GpuCanvasConfiguration? LastConfig { get; private set; }

        public void Configure(GpuCanvasConfiguration configuration) { ConfigureCount++; LastConfig = configuration; }
        public void Unconfigure() => UnconfigureCount++;
        public GpuCanvasConfiguration? GetConfiguration() => LastConfig;
        public IGpuTexture GetCurrentTexture()
        {
            if (failFirstAcquire && !_failedOnce)
            {
                _failedOnce = true;
                throw new GpuSurfaceException(GpuSurfaceAcquireStatus.Outdated, message: "outdated surface");
            }
            return new FakeVulkanTexture(GpuTextureFormat.Bgra8Unorm, GpuTextureUsage.RenderAttachment, 1);
        }
        public void Present() { }
        public void Dispose() { }
    }

    private sealed class FakeVulkanDevice : INativeGpuDevice, IGpuQueue
    {
        private readonly TaskCompletionSource<GpuDeviceLostInfo> _lost = new();
        public int ClearPassCount { get; set; }
        public int TransitionCount { get; set; }

        public string Label { get; set; } = string.Empty;
        public IReadOnlySet<string> Features { get; } = new HashSet<string>();
        public GpuLimits Limits { get; } = new();
        public GpuAdapterInfo AdapterInfo { get; } = new();
        public IGpuQueue Queue => this;
        public Task<GpuDeviceLostInfo> Lost => _lost.Task;
        public event Action<GpuError>? UncapturedError { add { } remove { } }
        public double TimestampPeriod => 1.0;

        public void TriggerLost() => _lost.TrySetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Unknown, "lost"));
        public bool Poll() => false;
        public NativeVulkanHandles? GetVulkanHandles() => new("0x1", "0x2", "0x3", "0x4", 0, "0x5", "0x6");
        public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers) { }
        public void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data) { }
        public void WriteTexture(in GpuTexelCopyTextureInfo destination, ReadOnlySpan<byte> data, in GpuTexelCopyBufferLayout dataLayout, GpuExtent3D size) { }
        public Task OnSubmittedWorkDoneAsync() => Task.CompletedTask;
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => new FakeEncoder(this);
        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => new FakeVulkanTexture(descriptor.Format, descriptor.Usage, 9);
        public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => throw new NotSupportedException();
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => throw new NotSupportedException();
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => throw new NotSupportedException();
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) => throw new NotSupportedException();
        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => throw new NotSupportedException();
        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => throw new NotSupportedException();
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => throw new NotSupportedException();
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) => throw new NotSupportedException();
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => throw new NotSupportedException();
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => throw new NotSupportedException();
        public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => throw new NotSupportedException();
        public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => throw new NotSupportedException();
        public void PushErrorScope(GpuErrorFilter filter) { }
        public Task<GpuError?> PopErrorScopeAsync() => Task.FromResult<GpuError?>(null);
        public void Destroy() { }
        public void Dispose() { }

        private sealed class FakeEncoder(FakeVulkanDevice dev) : INativeGpuCommandEncoder, IGpuRenderPassEncoder, IGpuCommandBuffer
        {
            public string Label { get; set; } = string.Empty;
            public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor) { dev.ClearPassCount++; return this; }
            public void TransitionTextures(ReadOnlySpan<IGpuTexture> reads, ReadOnlySpan<IGpuTexture> writes) => dev.TransitionCount++;
            public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null) => this;
            public void End() { }
            public void Dispose() { }
            public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null) => throw new NotSupportedException();
            public void CopyBufferToBuffer(IGpuBuffer s, ulong so, IGpuBuffer d, ulong doff, ulong sz) { }
            public void CopyBufferToTexture(in GpuTexelCopyBufferInfo s, in GpuTexelCopyTextureInfo d, GpuExtent3D sz) { }
            public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo s, in GpuTexelCopyBufferInfo d, GpuExtent3D sz) { }
            public void CopyTextureToTexture(in GpuTexelCopyTextureInfo s, in GpuTexelCopyTextureInfo d, GpuExtent3D sz) { }
            public void ClearBuffer(IGpuBuffer b, ulong o = 0, ulong? s = null) { }
            public void ResolveQuerySet(IGpuQuerySet q, uint f, uint c, IGpuBuffer d, ulong o) { }
            public void PushDebugGroup(string g) { }
            public void PopDebugGroup() { }
            public void InsertDebugMarker(string m) { }
            public void SetPipeline(IGpuRenderPipeline p) { }
            public void SetBindGroup(uint i, IGpuBindGroup b, ReadOnlySpan<uint> d = default) { }
            public void SetVertexBuffer(uint s, IGpuBuffer b, ulong o = 0, ulong? sz = null) { }
            public void SetIndexBuffer(IGpuBuffer b, GpuIndexFormat f, ulong o = 0, ulong? sz = null) { }
            public void SetViewport(float x, float y, float w, float h, float minD, float maxD) { }
            public void SetScissorRect(uint x, uint y, uint w, uint h) { }
            public void SetBlendConstant(GpuColor c) { }
            public void SetStencilReference(uint r) { }
            public void Draw(uint vc, uint ic = 1, uint fv = 0, uint fi = 0) { }
            public void DrawIndexed(uint ic, uint instc = 1, uint fi = 0, int bv = 0, uint finst = 0) { }
            public void DrawIndirect(IGpuBuffer b, ulong o) { }
            public void DrawIndexedIndirect(IGpuBuffer b, ulong o) { }
            public void MultiDrawIndirect(IGpuBuffer b, ulong o, uint m, IGpuBuffer? cb = null, ulong co = 0) { }
            public void MultiDrawIndexedIndirect(IGpuBuffer b, ulong o, uint m, IGpuBuffer? cb = null, ulong co = 0) { }
            public void ExecuteBundles(ReadOnlySpan<IGpuRenderBundle> b) { }
            public void BeginOcclusionQuery(uint i) { }
            public void EndOcclusionQuery() { }
        }
    }

    private sealed class FakeVulkanTexture(GpuTextureFormat fmt, GpuTextureUsage usage, ulong imgHandle)
        : INativeGpuTexture, INativeGpuTextureView
    {
        public string Label { get; set; } = string.Empty;
        public uint Width => 128;
        public uint Height => 128;
        public uint DepthOrArrayLayers => 1;
        public uint MipLevelCount => 1;
        public uint SampleCount => 1;
        public GpuTextureDimension Dimension => GpuTextureDimension.D2;
        public GpuTextureFormat Format { get; } = fmt;
        public GpuTextureUsage Usage { get; } = usage;
        public ulong GetVulkanImage() => imgHandle;
        public ulong GetVulkanImageView() => imgHandle + 1000;
        public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) => this;
        public void Destroy() { }
        public void Dispose() { }
    }
}
