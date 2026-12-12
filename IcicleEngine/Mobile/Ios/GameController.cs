using CoreAnimation;
using CoreGraphics;
using Foundation;
using Icicle.Core;
using Icicle.Host.Native;
using UIKit;

namespace Icicle.Published;

internal sealed class GameController(MobileGame game, Action<CAMetalLayer, uint, uint, float> resize) : UIViewController
{
    private readonly CAMetalLayer _metal = new();
    private readonly Dictionary<UITouch, int> _pointers = [];
    private int _next;
    private readonly UITextField _field = new();
    private float _scale = 1;

    public override void DidReceiveMemoryWarning()
    {
        base.DidReceiveMemoryWarning();
        game.Surface.Trim();
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.MultipleTouchEnabled = true;
        View.Layer.AddSublayer(_metal);
        View.AddSubview(_field);
        game.Lifecycle.Input.ImeChanged += Keyboard;
        _field.EditingChanged += (_, _) =>
        {
            var text = _field.Text ?? "";
            if (_field.MarkedTextRange is not null) game.Lifecycle.Input.Compose(text, text.Length);
            else
            {
                game.Lifecycle.Input.Commit(text);
                _field.Text = "";
            }
        };
        _field.ShouldReturn = _ =>
        {
            game.Lifecycle.Input.Key(KeyPhase.Down, "Enter", "Enter");
            game.Lifecycle.Input.Key(KeyPhase.Up, "Enter", "Enter");
            return true;
        };
    }

    private void Keyboard(HostImeState? ime)
    {
        if (ime is null) { _field.ResignFirstResponder(); return; }
        _field.Frame = new CGRect(ime.Rect.X / _scale, ime.Rect.Y / _scale, 1, 1);
        _field.BecomeFirstResponder();
    }

    public override void ViewDidLayoutSubviews()
    {
        base.ViewDidLayoutSubviews();
        if (View?.Window?.WindowScene is not { } scene) return;
        _scale = (float)scene.Screen.Scale;
        _metal.Frame = View.SafeAreaLayoutGuide.LayoutFrame;
        var bounds = _metal.Bounds;
        var w = (uint)Math.Round(bounds.Width * _scale);
        var h = (uint)Math.Round(bounds.Height * _scale);
        _metal.DrawableSize = new CGSize(w, h);
        resize(_metal, w, h, _scale);
    }

    private void Touches(NSSet touches, TouchPhase phase)
    {
        foreach (UITouch touch in touches)
        {
            if (phase == TouchPhase.Start) _pointers[touch] = ++_next;
            if (!_pointers.TryGetValue(touch, out int id)) continue;
            var pos = touch.LocationInView(View);
            game.Lifecycle.Input.Touch(id, phase, (pos.X - _metal.Frame.X) * _scale, (pos.Y - _metal.Frame.Y) * _scale);
            if (phase is TouchPhase.End or TouchPhase.Cancel) _pointers.Remove(touch);
        }
    }

    public override void TouchesBegan(NSSet touches, UIEvent? evt) => Touches(touches, TouchPhase.Start);
    public override void TouchesMoved(NSSet touches, UIEvent? evt) => Touches(touches, TouchPhase.Move);
    public override void TouchesEnded(NSSet touches, UIEvent? evt) => Touches(touches, TouchPhase.End);
    public override void TouchesCancelled(NSSet touches, UIEvent? evt) => Touches(touches, TouchPhase.Cancel);
}
