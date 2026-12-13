using System.Runtime.InteropServices;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Format = Android.Graphics.Format;
using Android.Media;
using Android.OS;
using Android.Views;
using Android.Widget;
using Icicle.Host.Native;
using Java.Interop;

namespace Icicle.Published;

[Activity(MainLauncher = true, Exported = true, Theme = "@android:style/Theme.Material.NoActionBar.Fullscreen",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public sealed partial class MainActivity : Activity, ISurfaceHolderCallback, Choreographer.IFrameCallback, AudioManager.IOnAudioFocusChangeListener
{
    private readonly CancellationTokenSource _shutdown = new();
    private MobileGame _game = null!;
    private GameView _view = null!;
    private nint _window;
    private bool _failed, _started, _pending;
    private Task? _startup;
    private AudioFocusRequestClass? _focus;
    private AudioManager? _audio;

    [LibraryImport("android", EntryPoint = "ANativeWindow_fromSurface")]
    private static partial nint GetWindow(nint environment, nint surface);

    [LibraryImport("android", EntryPoint = "ANativeWindow_release")]
    private static partial void ReleaseWindow(nint window);

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _game = new MobileGame { RuntimeDirectory = GetExternalFilesDir(null)?.AbsolutePath };
        _view = new GameView(this, _game.Lifecycle.Input);
        _view.Holder!.AddCallback(this);
        _view.Holder.SetFormat(Format.Rgba8888);
        var frame = new FrameLayout(this);
        frame.AddView(_view);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            frame.SetOnApplyWindowInsetsListener(new SafeArea());
        else frame.SetFitsSystemWindows(true);
        SetContentView(frame);
        _audio = GetSystemService(AudioService) as AudioManager;
        using var attrs = new AudioAttributes.Builder().SetUsage(AudioUsageKind.Game)!.Build();
        if (attrs is not null)
            _focus = new AudioFocusRequestClass.Builder(AudioFocus.Gain).SetAudioAttributes(attrs)!
                .SetOnAudioFocusChangeListener(this)!.Build();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android30.0")]
    private sealed class SafeArea : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View? view, WindowInsets? insets)
        {
            if (view is not null && insets is not null)
            {
                var padding = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
                view.SetPadding(padding.Left, padding.Top, padding.Right, padding.Bottom);
            }
            return insets!;
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        _game.Lifecycle.SetActive(true);
        _game.Lifecycle.SetAudioFocus(_focus is not null && _audio?.RequestAudioFocus(_focus) == AudioFocusRequest.Granted);
        Schedule();
    }

    public void OnAudioFocusChange(AudioFocus change) => _game.Lifecycle.SetAudioFocus(change == AudioFocus.Gain);

    protected override void OnPause()
    {
        _game.Lifecycle.SetActive(false);
        if (_focus is not null) _audio?.AbandonAudioFocusRequest(_focus);
        _game.Lifecycle.SetAudioFocus(false);
        StopFrames();
        base.OnPause();
    }

    public void SurfaceCreated(ISurfaceHolder holder) { }

    public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height)
    {
        if (_failed || _shutdown.IsCancellationRequested) return;
        try
        {
            float density = Resources?.DisplayMetrics?.Density ?? 1;
            if (_window == 0)
            {
                if (width <= 0 || height <= 0 || holder.Surface is not { IsValid: true } surface) return;
                _window = GetWindow(JniEnvironment.EnvironmentPointer, surface.Handle);
                GC.KeepAlive(surface);
                if (_window == 0) throw new InvalidOperationException("ANativeWindow is unavailable.");
                _game.Attach(new("android", _window.ToString("x")), (uint)width, (uint)height, density);
            }
            else _game.Resize((uint)Math.Max(width, 0), (uint)Math.Max(height, 0), density);
            _startup ??= StartAsync();
            Schedule();
        }
        catch (Exception e) { Fail("ICICLE-SURFACE", e); }
    }

    private async Task StartAsync()
    {
        try
        {
            var cache = Path.Combine(CacheDir!.AbsolutePath, "Icicle");
            var assets = Assets!;
            var ct = _shutdown.Token;
            var root = await Task.Run(() => MobileContent.InstallAsync(cache, MobileBoot.Pack, path => assets.Open(path), ct, MobileBoot.Digest), ct);
            await MobileBoot.StartAsync(_game, root, Path.Combine(FilesDir!.AbsolutePath, "Player"), ct);
            _started = true;
            Schedule();
        }
        catch (System.OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception e) { Fail("ICICLE-START", e); }
    }

    public void SurfaceDestroyed(ISurfaceHolder holder) => DropSurface();

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        if ((int)level >= (int)TrimMemory.RunningLow) _game.Surface.Trim();
    }

    private void DropSurface()
    {
        StopFrames();
        if (_window == 0) return;
        try { _game.Detach(); }
        finally
        {
            ReleaseWindow(_window);
            _window = 0;
        }
    }

    private void Schedule()
    {
        if (_pending || !_started || !_game.Lifecycle.Running || _failed || _shutdown.IsCancellationRequested) return;
        _pending = true;
        Choreographer.Instance!.PostFrameCallback(this);
    }

    public void DoFrame(long frameTimeNanos)
    {
        _pending = false;
        _game.Lifecycle.Frame(frameTimeNanos / 1_000_000d);
        if (_game.Lifecycle.FailureCode is { } code) Fail(code);
        else Schedule();
    }

    private void StopFrames()
    {
        if (_pending) Choreographer.Instance!.RemoveFrameCallback(this);
        _pending = false;
    }

    private void Fail(string code, Exception? error = null)
    {
        if (_failed || _shutdown.IsCancellationRequested) return;
        _failed = true;
        StopFrames();
        Android.Util.Log.Error("Icicle", code + " " + error?.GetType().Name);
#if DEBUG
        if (error is not null) Android.Util.Log.Debug("Icicle", error.ToString());
#endif
        new AlertDialog.Builder(this).SetMessage(code)!.SetCancelable(false)!
            .SetPositiveButton("Restart", (_, _) => Recreate())!.SetNegativeButton("Exit", (_, _) => Finish())!.Show();
    }

    protected override async void OnDestroy()
    {
        _shutdown.Cancel();
        DropSurface();
        base.OnDestroy();
        if (_startup is not null) await _startup;
        await _game.DisposeAsync();
        _shutdown.Dispose();
    }
}
