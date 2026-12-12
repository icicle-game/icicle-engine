using Icicle.Core;
using Icicle.Gpu;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

public sealed class MobileHostTests
{
    [Fact]
    public void ReplacingTheSurfaceDropsOldFramesAndOnlyReconfiguresWhenRequired()
    {
        using var surface = new MobileSurface(GpuTextureFormat.Rgba8Unorm);
        using var device = new NativeHostTests.FakeGpuDevice(new TaskCompletionSource<GpuDeviceLostInfo>().Task);
        surface.Configure(device);
        Assert.Null(surface.TryGetCurrentTexture());
        var first = new DesktopSurfaceAcquireTests.ScriptedCanvasContext();
        var second = new DesktopSurfaceAcquireTests.ScriptedCanvasContext();
        surface.Attach(first, 720, 1280, 2);
        surface.Resize(720, 1280, 2);
        Assert.Equal(1, first.ConfigureCount);
        Assert.NotNull(surface.TryGetCurrentTexture());
        surface.Present();
        Assert.Equal(1, first.PresentCount);
        first.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Timeout));
        Assert.Null(surface.TryGetCurrentTexture());
        surface.Present();
        Assert.Equal(1, first.PresentCount);
        surface.Resize(0, 0, 2);
        Assert.Null(surface.TryGetCurrentTexture());
        Assert.Equal(1, first.UnconfigureCount);
        surface.Attach(second, 1280, 720, 2);
        Assert.Equal(1, second.ConfigureCount);
        Assert.Equal(1280u, second.LastConfig!.Width);
        Assert.Same(device, second.LastConfig.Device);
        Assert.Equal(2f, surface.ScaleFactor);
        surface.Detach();
        surface.Detach();
        Assert.Equal(1, second.UnconfigureCount);
        Assert.Null(surface.TryGetCurrentTexture());
        Assert.Equal(0u, surface.Width);
        Assert.Equal(2, first.AcquireCount);
    }

    [Fact]
    public void TemporarySurfaceLossAndMemoryWarningRecoverAndKeepAValidScene()
    {
        using var surface = new MobileSurface(GpuTextureFormat.Rgba8Unorm);
        using var device = new NativeHostTests.FakeGpuDevice(new TaskCompletionSource<GpuDeviceLostInfo>().Task);
        var canvas = new DesktopSurfaceAcquireTests.ScriptedCanvasContext();
        surface.Configure(device);
        surface.Attach(canvas, 960, 540, 2);
        canvas.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Outdated));
        Assert.Null(surface.TryGetCurrentTexture());
        Assert.Equal(2, canvas.ConfigureCount);
        Assert.NotNull(surface.TryGetCurrentTexture());
        canvas.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Error));
        Assert.Throws<GpuSurfaceException>(() => surface.TryGetCurrentTexture());
        surface.Trim();
        surface.Trim();
        Assert.Equal(2, canvas.UnconfigureCount);
        Assert.NotNull(surface.TryGetCurrentTexture());
        Assert.Equal(3, canvas.ConfigureCount);
    }

    [Fact]
    public async Task OnlyActiveSurfacesAdvanceAndAResumeDoesNotUndoGamePause()
    {
        using var mobile = new MobileLifecycle();
        var audio = new List<bool>();
        mobile.AudioChanged += audio.Add;
        await using var app = App.Create(new AppOptions(Plugins: [InputPlugin.Instance],
            Host: new NativeHost(new() { Input = mobile.Input })));
        await app.StartAsync();
        mobile.Start(app);
        mobile.SetActive(true);
        mobile.SetAudioFocus(true);
        Assert.False(mobile.Frame(120));
        mobile.SetSurfaceReady(true);
        Assert.True(mobile.Frame(220));
        Assert.True(mobile.Frame(240));
        Assert.Equal(0.02, app.Clock.UnscaledElapsed, 6);
        mobile.SetAudioFocus(false);
        mobile.SetAudioFocus(false);
        mobile.SetActive(false);
        mobile.SetActive(false);
        mobile.SetSurfaceReady(false);
        app.Clock.Paused = true;
        mobile.SetActive(true);
        Assert.False(mobile.Frame(5300));
        mobile.SetSurfaceReady(true);
        Assert.True(mobile.Frame(5400));
        Assert.True(app.Clock.Paused);
        Assert.Equal(0.02, app.Clock.UnscaledElapsed, 6);
        var focus = app.World.GetObjectResource<InputFrameStore>(CoreResources.InputFrame)!.Focus();
        Assert.True(focus.EnteredBackground && focus.RegainedFocus && focus.Focused);
        mobile.SetAudioFocus(true);
        mobile.SetSurfaceReady(false);
        Assert.False(mobile.Frame(5410));
        mobile.SetSurfaceReady(true);
        Assert.True(mobile.Frame(5600));
        Assert.Equal(0.02, app.Clock.UnscaledElapsed, 6);
        Assert.Equal([true, false, true, false, true], audio);
    }

    [Fact]
    public void MultitouchAndCompositionCancelOnceAndStaleMovesDoNotReplay()
    {
        using var mobile = new MobileLifecycle();
        var input = mobile.Input;
        mobile.SetSurfaceReady(true);
        mobile.SetActive(true);
        input.Touch(7, TouchPhase.Start, 10, 11);
        input.Key(KeyPhase.Down, "Enter", "Enter");
        input.Touch(19, TouchPhase.Start, 20, 21);
        input.Touch(19, TouchPhase.Move, 23, 24);
        input.Compose("pre", 3);
        var down = input.Drain();
        Assert.Equal(3, down.OfType<TouchInputEvent>().Count());
        Assert.Equal(PointerPhase.Down, Assert.Single(down.OfType<PointerInputEvent>()).Phase);
        Assert.Equal([ImePhase.Start, ImePhase.Update], down.OfType<ImeInputEvent>().Select(e => e.Phase));
        mobile.SetActive(false);
        mobile.SetActive(false);
        input.Commit("stale");
        mobile.SetActive(true);
        input.Touch(19, TouchPhase.Move, 30, 30);
        var up = input.Drain();
        Assert.Equal([7, 19], up.OfType<TouchInputEvent>().Where(e => e.Phase == TouchPhase.Cancel).Select(e => e.TouchId));
        Assert.Equal(2, up.OfType<TouchInputEvent>().Count());
        Assert.Equal(PointerPhase.Cancel, Assert.Single(up.OfType<PointerInputEvent>()).Phase);
        Assert.Equal(KeyPhase.Up, Assert.Single(up.OfType<KeyInputEvent>()).Phase);
        Assert.Equal(ImePhase.Cancel, Assert.Single(up.OfType<ImeInputEvent>()).Phase);
        Assert.DoesNotContain(up, e => e is TextInputEvent);
        input.Compose("ni", 2);
        input.Commit("你");
        input.Commit("好");
        var events = input.Drain();
        Assert.Equal("你", Assert.Single(events.OfType<ImeInputEvent>(), e => e.Phase == ImePhase.Commit).Text);
        Assert.Equal("好", Assert.Single(events.OfType<TextInputEvent>()).Text);
        input.Touch(1, TouchPhase.Start, 10, 10);
        input.Touch(2, TouchPhase.Start, 10, 10);
        input.Touch(1, TouchPhase.End, 10, 10);
        input.Touch(2, TouchPhase.Move, 15, 15);
        input.Touch(2, TouchPhase.End, 15, 15);
        Assert.Equal([PointerPhase.Down, PointerPhase.Up], input.Drain().OfType<PointerInputEvent>().Select(e => e.Phase));
    }
}
