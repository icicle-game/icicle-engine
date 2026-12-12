using AVFoundation;
using CoreAnimation;
using Foundation;
using Icicle.Host.Native;
using UIKit;

namespace Icicle.Published;

[Register("AppDelegate")]
public sealed class AppDelegate : UIApplicationDelegate
{
    public static void Main(string[] args) => UIApplication.Main(args, null, typeof(AppDelegate));
}

[Register("IcicleSceneDelegate")]
public sealed class SceneDelegate : UIWindowSceneDelegate
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly MobileGame _game = new();
    private CADisplayLink? _display;
    private GameController? _controller;
    private Task? _startup;
    private NSObject? _audioObserver;
    private bool _started, _failed;

    public override UIWindow? Window { get; set; }

    public override void WillConnect(UIScene scene, UISceneSession session, UISceneConnectionOptions connectionOptions)
    {
        if (scene is not UIWindowScene windowScene) return;
        _controller = new GameController(_game, Resize);
        Window = new UIWindow(windowScene) { RootViewController = _controller };
        Window.MakeKeyAndVisible();
        _audioObserver = AVAudioSession.Notifications.ObserveInterruption((_, e) =>
            _game.Lifecycle.SetAudioFocus(e.InterruptionType == AVAudioSessionInterruptionType.Ended &&
                e.Option.HasFlag(AVAudioSessionInterruptionOptions.ShouldResume)));
        _display = CADisplayLink.Create(Frame);
        _display.Paused = true;
        _display.AddToRunLoop(NSRunLoop.Main, NSRunLoopMode.Common);
    }

    private void Resize(CAMetalLayer layer, uint width, uint height, float scale)
    {
        if (_failed || _shutdown.IsCancellationRequested) return;
        try
        {
            if (_startup is null)
            {
                if (width == 0 || height == 0) return;
                _game.Attach(new("metal", ((nint)layer.Handle).ToString("x")), width, height, scale);
                _startup = StartAsync();
            }
            else _game.Resize(width, height, scale);
        }
        catch (Exception) { Fail("ICICLE-SURFACE"); }
    }

    private async Task StartAsync()
    {
        try
        {
            var storage = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Player");
            await MobileBoot.StartAsync(_game, NSBundle.MainBundle.BundlePath, storage, _shutdown.Token);
            _started = true;
            if (_display is not null) _display.Paused = !_game.Lifecycle.Running;
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception) { Fail("ICICLE-START"); }
    }

    public override void DidBecomeActive(UIScene scene)
    {
        _game.Lifecycle.SetActive(true);
        var audio = AVAudioSession.SharedInstance();
        audio.SetCategory(AVAudioSessionCategory.Ambient);
        _game.Lifecycle.SetAudioFocus(audio.SetActive(true, out _));
        if (_display is not null) _display.Paused = !_started || _failed;
    }

    public override void WillResignActive(UIScene scene)
    {
        if (_display is not null) _display.Paused = true;
        _game.Lifecycle.SetActive(false);
        _game.Lifecycle.SetAudioFocus(false);
        AVAudioSession.SharedInstance().SetActive(false, out _);
    }

    private void Frame()
    {
        if (_display is null) return;
        _game.Lifecycle.Frame(_display.Timestamp * 1000);
        if (_game.Lifecycle.FailureCode is { } code) Fail(code);
    }

    private void Fail(string code)
    {
        if (_failed || _shutdown.IsCancellationRequested) return;
        _failed = true;
        if (_display is not null) _display.Paused = true;
        var alert = UIAlertController.Create("Icicle", code, UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create("Close", UIAlertActionStyle.Default, null));
        _controller?.PresentViewController(alert, true, null);
    }

    public override async void DidDisconnect(UIScene scene)
    {
        _shutdown.Cancel();
        _display?.Invalidate();
        _display?.Dispose();
        _display = null;
        _audioObserver?.Dispose();
        _game.Detach();
        if (_startup is not null) await _startup;
        await _game.DisposeAsync();
        _shutdown.Dispose();
        Window = null;
    }
}
