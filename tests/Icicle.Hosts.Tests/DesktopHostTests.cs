using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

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
    public void NativeAddon_ExportsAll36Symbols_VersionVulkanAndUpscalers()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var handle = DesktopNativeBindings.EnsureLoaded();
        Assert.NotEqual(nint.Zero, handle);
        Assert.Equal(36, DesktopNativeBindings.ExportedSymbols.Count);

        var missing = new List<string>();
        foreach (var symbol in DesktopNativeBindings.ExportedSymbols)
        {
            if (!NativeLibrary.TryGetExport(handle, symbol, out var addr) || addr == nint.Zero)
                missing.Add(symbol);
        }
        Assert.Empty(missing);

        var addon = DesktopNativeAddon.Load();
        var version = addon.GetVersion();
        Assert.Equal(1, version.FfiAbiVersion);
        Assert.False(string.IsNullOrEmpty(version.AddonVersion));
        Assert.False(string.IsNullOrEmpty(version.Platform));
        Assert.False(string.IsNullOrEmpty(version.Arch));

        var vulkan = addon.ProbeVulkan();
        Assert.NotNull(vulkan.Devices);

        var upscalers = addon.ProbeUpscalers();
        Assert.Equal(6, upscalers.Backends.Count);
        Assert.Equal(
            [UpscaleKind.Dlss, UpscaleKind.Xess, UpscaleKind.Fsr4, UpscaleKind.Fsr3, UpscaleKind.DirectSr, UpscaleKind.MetalFx],
            upscalers.Backends.Select(b => b.Kind).ToArray());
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
        Assert.True(audio.TryPlayVoice(10, new AudioVoiceParams(
            ClipId: 1,
            Gain: 0.75f,
            Pitch: 1.0f,
            Loop: true,
            Offset: 0f,
            Spatial: true,
            Position: (1f, 2f, 3f),
            RefDistance: 1f,
            MaxDistance: 50f,
            Rolloff: 1f)));

        audio.UpdateVoice(10, new AudioVoiceUpdate(
            Gain: 0.5f,
            Pitch: 1.25f,
            Loop: false,
            Spatial: true,
            Position: (2f, 0f, -1f)));
        audio.SetListener(new AudioListenerPose((0f, 0f, 0f), (0f, 0f, -1f), (0f, 1f, 0f), 0.9f));
        audio.StopVoice(10);
        audio.UnloadClip(1);

        // Missing clip fails playback cleanly without throwing.
        Assert.False(audio.TryPlayVoice(11, new AudioVoiceParams(999, 1f, 1f, false, 0f, false)));

        audio.Dispose();
        Assert.Equal(AudioBackendState.Closed, audio.State);
        Assert.Equal(0, audio.SampleRate);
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
        using var ctx = upscaler.CreateContext(dev, new NativeUpscalerConfig((640, 360), (1280, 720), UpscaleQuality.Quality));

        var badFmt = new FakeVulkanTexture(GpuTextureFormat.Rgba8Unorm, GpuTextureUsage.TextureBinding, 100);
        var color = new FakeVulkanTexture(GpuTextureFormat.Rgba16Float, GpuTextureUsage.TextureBinding, 101);
        var output = new FakeVulkanTexture(GpuTextureFormat.Rgba16Float, GpuTextureUsage.RenderAttachment | GpuTextureUsage.StorageBinding, 102);

        Assert.False(ctx.Evaluate(new NativeUpscalerInputs((640, 360), (1280, 720), (0, 0), (1, 1), 16f, 1f, 1f, false, 0.1f, 100f, 1f, badFmt, output)));
        Assert.True(ctx.Evaluate(new NativeUpscalerInputs((640, 360), (1280, 720), (0, 0), (1, 1), 16f, 1f, 1f, true, 0.1f, 100f, 1f, color, output)));
        Assert.True(ctx.Evaluate(new NativeUpscalerInputs((640, 360), (1280, 720), (0, 0), (1, 1), 16f, 1f, 1f, false, 0.1f, 100f, 1f, color, output)));
        Assert.Equal(1, dev.ClearPassCount); // initialized only once
        Assert.Equal(2, dev.TransitionCount);

        dev.TriggerLost();
        Assert.True(ctx.IsDisposed);
        Assert.Equal(1, fakeAddon.DestroyedUpscalerContexts);
    }

    [Fact]
    public async Task SystemFontFallback_VerifiesSfntCoverage()
    {
        var rejectInvalid = SystemFontFallback.Create(new SystemFontFallbackOptions(
            Platform: OSPlatform.Linux,
            FcMatchAsync: _ => Task.FromResult("/fake/font.ttf\n0\nFakeSans\n"),
            ReadFileAsync: _ => Task.FromResult(new byte[32])));
        Assert.Null(await rejectInvalid(0x4E2D));

        var missingWin = SystemFontFallback.Create(new SystemFontFallbackOptions(
            Platform: OSPlatform.Windows,
            Env: new Dictionary<string, string?> { ["WINDIR"] = @"C:\Windows" },
            ReadFileAsync: _ => Task.FromException<byte[]>(new FileNotFoundException())));
        Assert.Null(await missingWin(0x4E2D));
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

    private sealed class FakeDesktopAddon : IDesktopNativeAddon
    {
        public PollEventsResult NextPoll { get; set; } = new([], [], [], []);
        public WindowMetricsInfo Metrics { get; set; } = new(100, 100, 100, 100, 1.0);
        public int GamepadCount { get; set; }
        public uint[] GamepadButtons { get; } = new uint[4];
        public float[] GamepadAxes { get; } = new float[24];
        public UpscalerProbeReport UpscalerReport { get; set; } = new("linux", null, []);
        public int DestroyedUpscalerContexts { get; private set; }

        public void SetEnv(string name, string? value) { }
        public void SyncUpscalerEnv(IReadOnlyDictionary<string, string?>? env = null) { }
        public string LastError() => string.Empty;
        public string LastReason() => string.Empty;
        public DesktopAddonVersion GetVersion() => new("0.3.0", 1, "linux", "x64", true, "3.4", "x11", "C");
        public VulkanProbeResult ProbeVulkan() => new(true, "libvulkan.so.1", "", []);
        public UpscalerProbeReport ProbeUpscalers() => UpscalerReport;
        public CreatedWindowInfo CreateWindow(string id, string title, int width, int height, bool decorated, bool hidden) =>
            new(id, 1, width, height, width, height, 1.0, new NativeWindowHandleInfo("x11", "0x10", "0x20", ""));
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
        public PollEventsResult PollEvents()
        {
            var r = NextPoll;
            NextPoll = new([], [], [], []);
            return r;
        }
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
        public bool AudioPlayVoice(ulong handle, uint voiceId, uint clipId, float gain, float pitch, bool loop, float offsetSeconds, bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) => true;
        public void AudioUpdateVoice(ulong handle, uint voiceId, float gain, float pitch, bool loop, bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) { }
        public void AudioStopVoice(ulong handle, uint voiceId) { }
        public void AudioSetListener(ulong handle, float px, float py, float pz, float fx, float fy, float fz, float ux, float uy, float uz, float gain) { }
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
                throw new GpuException("outdated surface");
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
