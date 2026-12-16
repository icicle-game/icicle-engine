using System.Text;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

public sealed class MobileHostTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-mobile-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public async Task MobileInstallerKeepsPreviousContentOnAbortedOrCorruptUpgrade()
    {
        Directory.CreateDirectory(_tempRoot);
        const string pack = "content/base-4.icpak";
        const string project = "format = \"icicle.project@2\"\ngame = \"icicle.script:Src/Game.cs\"\nstartScene = \"icicle.scene:sc00000001\"\nassets = \"Assets\"\ncode = \"Src\"\n\n[settings]\nstorageId = \"0123456789abcdef0123456789abcdef\"\n";
        async Task<byte[]> PackAsync(string scene)
        {
            var file = Path.Combine(_tempRoot, "base-4.icpak");
            await ContentPackStore.WritePackAtomicAsync(file, new()
            {
                BuildTimestamp = 4,
                Assets = new Dictionary<string, byte[]> { ["Assets/msg.txt"] = "old"u8.ToArray(), ["Assets/Main.scene"] = Encoding.UTF8.GetBytes(scene) },
                Ids = new Dictionary<string, string> { ["Assets/Main.scene"] = "sc00000001" },
            });
            return await File.ReadAllBytesAsync(file);
        }
        var data = await PackAsync("format = \"icicle.scene@1\"\nid = \"sc00000001\"\n");
        var cache = Path.Combine(_tempRoot, "cache");
        Stream Open(string path) => new MemoryStream(path == pack ? data : Encoding.UTF8.GetBytes(project));
        var root = await MobileContent.InstallAsync(cache, pack, Open);
        Assert.Equal(root, await MobileContent.InstallAsync(cache, pack, Open));
        var digest = Path.GetFileName(root)["content-".Length..];
        Assert.Equal(root, await MobileContent.InstallAsync(cache, pack,
            _ => throw new InvalidOperationException("A warm start should use the verified cache."), expectedDigest: digest));
        await File.WriteAllBytesAsync(Path.Combine(root, pack), [1, 2, 3]);
        Assert.Equal(root, await MobileContent.InstallAsync(cache, pack, Open, expectedDigest: digest));
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(root, pack)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            MobileContent.InstallAsync(cache, pack, Open, expectedDigest: new string('0', 64)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            MobileContent.InstallAsync(cache, pack, Open, expectedDigest: "../cache"));
        await using (var game = new MobileGame())
        {
            await game.StartAsync(root, Path.Combine(_tempRoot, "storage"), new PluginDefinition("test.empty"), [], audio: false, default);
            Assert.NotNull(game.App);
            Assert.Equal("parallel", game.App.ExecutorKind);
            Assert.Equal(Math.Max(1, Environment.ProcessorCount - 2), game.App.Threads);
            Assert.Equal("old", Encoding.UTF8.GetString(await game.App.Host.Files!.ReadAsync("Assets/msg.txt")));
            await new EcsSettings(ExecutorMode.Single).SaveAsync(game.App.World.GetObjectResource<IHostStorage>(CoreResources.Storage)!);
            Assert.Equal("parallel", game.App.ExecutorKind);
        }
        await using (var next = new MobileGame())
        {
            await next.StartAsync(root, Path.Combine(_tempRoot, "storage"), new PluginDefinition("test.empty"), [], audio: false, default);
            Assert.Equal("single", next.App!.ExecutorKind);
            Assert.Equal(new LaunchPolicy(EcsPreference: true, ExecutorMode.Single, Workers: 1, Baked: true),
                next.App.World.GetObjectResource<LaunchPolicy>(LaunchPolicy.Resource));
        }
        var unreadableScene = await PackAsync("format = ");
        await Assert.ThrowsAsync<IcicleError>(() => MobileContent.InstallAsync(cache, pack,
            path => new MemoryStream(path == pack ? unreadableScene : Encoding.UTF8.GetBytes(project))));
        data[^1] ^= 0xff;
        await Assert.ThrowsAsync<InvalidDataException>(() => MobileContent.InstallAsync(cache, pack, Open));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MobileContent.InstallAsync(cache, pack, Open, cts.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => MobileContent.InstallAsync(cache, "../base-4.icpak", Open));
        using var installed = ContentPackSet.OpenPath(root);
        await installed.VerifyAllFilesCrc32Async();
        Assert.Equal("old", Encoding.UTF8.GetString(await installed.Index.ReadAssetAsync("Assets/msg.txt")));
        Assert.Single(Directory.GetDirectories(cache));
    }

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
