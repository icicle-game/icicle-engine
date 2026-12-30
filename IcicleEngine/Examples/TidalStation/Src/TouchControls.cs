using System;
using System.Collections.Generic;
using System.Numerics;
using Icicle.Core;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;

internal sealed class TouchControls(UiTree tree)
{
    private enum Button { Settings, Tour, View, Reset, Jump, Crouch, Unit }
    private int? _move, _look;
    private Vector2 _origin, _last, _size;
    private int _view;
    private bool _tour;
    private int _unit = -1;
    private bool _running;
    private Button? _pressed;
    private float _flash;

    public Vector2 Stick { get; private set; }
    public Vector2 Look { get; private set; }
    public bool Active { get; private set; } = OperatingSystem.IsAndroid();
    public bool Settings { get; private set; }
    public bool Tour { get; private set; }
    public bool Jump { get; private set; }
    public bool Crouch { get; private set; }
    public bool Use { get; private set; }
    public int Bookmark { get; private set; } = -1;

    private float Scale => (float)Math.Min(1, Math.Min(tree.Width / 300, tree.Height / 300));

    // Space the icons by a full touch target, even when the artwork is smaller.
    private (float X, float Y) Center(Button button) => button switch
    {
        Button.Jump => (_size.X-54, _size.Y-64),
        Button.Crouch => (_size.X-111, _size.Y-40),
        Button.Unit => (_size.X-70, _size.Y-122),
        _ => (_size.X-40-48*(int)button, 32),
    };

    private bool Press(Vector2 p)
    {
        for (var b = Button.Settings; b <= Button.Unit; b++)
        {
            if (_tour && b > Button.Reset || b == Button.Unit && _unit < 0) continue;
            var (x, y) = Center(b);
            if (Math.Abs(p.X-x) > (b == Button.Unit ? 54 : 24) || Math.Abs(p.Y-y) > 24) continue;
            _pressed = b;
            _flash = .14f;
            tree.Invalidate();
            switch (b)
            {
                case Button.Settings: Settings = true; break;
                case Button.Tour: Tour = true; break;
                case Button.View: Bookmark = _view = (_view + 1) % Layout.Views.Length; break;
                case Button.Reset: Bookmark = _view = 0; break;
                case Button.Jump: Jump = true; break;
                case Button.Crouch: Crouch = !Crouch; break;
                case Button.Unit: Use = true; break;
            }
            return true;
        }
        return false;
    }

    public void Cancel()
    {
        _move = _look = null;
        Stick = Look = default;
    }

    public void Read(InputFrameStore frame, float dt)
    {
        if (_pressed != null && (_flash -= dt) <= 0)
        {
            _pressed = null;
            tree.Invalidate();
        }
        Settings = Tour = Jump = Use = false;
        Bookmark = -1;
        Look = default;
        var focus = frame.Focus();
        float scale = Scale;
        var size = new Vector2((float)tree.Width, (float)tree.Height) / scale;
        if (size != _size || focus.LostFocus)
        {
            _size = size;
            Cancel();
            if (Active) tree.Invalidate();
        }
        if (!focus.Focused || focus.LostFocus) return;
        var previous = (Active, _move, _origin, Stick, Crouch);
        foreach (var input in frame.Events)
        {
            if (input is not TouchInputEvent { Window: "main" } touch) continue;
            Active = true;
            int id = touch.TouchId;
            var p = new Vector2((float)(touch.X / tree.Scale), (float)(touch.Y / tree.Scale)) / scale;
            if (touch.Phase == TouchPhase.Start)
            {
                if (Press(p) || _tour) continue;
                if (p.X < _size.X / 2)
                {
                    if (_move is null) (_move, _origin) = (id, p);
                }
                else if (_look is null) (_look, _last) = (id, p);
            }
            else if (id == _move)
            {
                if (touch.Phase == TouchPhase.Move) Stick = (p - _origin) / 42;
                else
                {
                    _move = null;
                    Stick = default;
                }
            }
            else if (id == _look)
            {
                // A fast swipe can deliver its last position only on finger-up.
                if (touch.Phase != TouchPhase.Cancel) Look += (p - _last) * .006f;
                if (touch.Phase == TouchPhase.Move) _last = p;
                else _look = null;
            }
        }
        if (Tour || Bookmark >= 0)
        {
            Cancel();
            Crouch = false;
        }
        if (previous != (Active, _move, _origin, Stick, Crouch)) tree.Invalidate();
    }

    public void Sync(bool tour, int unit, bool running)
    {
        if ((_tour, _unit, _running) == (tour, unit, running)) return;
        (_tour, _unit, _running) = (tour, unit, running);
        tree.Invalidate();
    }

    public UiNode Build()
    {
        var nodes = new List<UiNode>();
        double s = Scale;
        var white = new UiColor(.95, .99, 1, 1);
        var rim = new UiColor(.83, .97, 1, .52);
        var ink = new UiColor(.026, .084, .105, 1);
        var mint = new UiColor(.49, .97, .85, 1);
        var glass = UiGradient.Linear(175, [new(0, new(.10, .17, .21, .73)), new(1, new(.016, .048, .07, .86))]);
        UiShadow[] shadow = [new(0, 2*s, 6*s, 0, new(0, .03, .06, .26))];

        UiStyle Box(double x, double y, double w, double h) => new()
        {
            Position = PositionMode.Absolute, Left = DimensionValue.Px((x-w/2)*s),
            Top = DimensionValue.Px((y-h/2)*s), Width = DimensionValue.Px(w*s),
            Height = DimensionValue.Px(h*s), Radius = h*s/2,
        };
        UiStyle Plate(double x, double y, double w, double h, bool active = false) =>
            Box(x,y,w,h) with
            {
                Background = active ? new UiFill(mint) : new UiFill(glass), Shadows = shadow,
                Border = new UiBorder(.9*s, active ? white : rim), Color = active ? ink : white,
            };

        var (right, top) = Center(Button.Settings);
        nodes.Add(new UiNode { Key = "rail", Style = Plate(right-72, top, 192, 36) });
        void Tool(Button b, string name, IconName icon)
        {
            var (x,y) = Center(b);
            bool active = _pressed == b || b == Button.Tour && _tour;
            if (b != Button.Reset)
                nodes.Add(new UiNode { Key = "line"+b, Style = Box(x-24,y,1,13) with
                    { Background = new UiColor(.87, .96, 1, .22) } });
            nodes.Add(new UiNode
            {
                Key = b.ToString(), Name = name, Role = UiRole.Button,
                Icon = UiIcons.Icon(icon, s < .8 ? 12 : 20),
                Style = Box(x,y,28,28) with
                {
                    Color = active ? ink : b == Button.Tour ? mint : white,
                    Background = active ? mint : null,
                },
            });
        }
        Tool(Button.Reset, "返回起点", IconName.Home);
        Tool(Button.View, "切换视点", IconName.Camera);
        Tool(Button.Tour, _tour ? "结束导览" : "开始导览", _tour ? IconName.Stop : IconName.Play);
        Tool(Button.Settings, "画面设置", IconName.Settings);

        UiVectorStroke Line(double width, params (double X, double Y)[] points)
        {
            for (int i = 0; i < points.Length; i++) points[i] = (points[i].X*s, points[i].Y*s);
            return new UiVectorStroke(points, width*s);
        }
        if (!_tour)
        {
            var (jx,jy) = Center(Button.Jump);
            var (cx,cy) = Center(Button.Crouch);
            var jump = Plate(jx,jy,48,48, _pressed == Button.Jump);
            var crouch = Plate(cx,cy,42,42, Crouch || _pressed == Button.Crouch);
            nodes.Add(new UiNode
            {
                Key = "jump", Name = "跳跃", Role = UiRole.Button, Style = jump,
                VectorPaths = [Line(2.6, (24,20), (21,27)), Line(2.3, (14,23), (18,19), (24,20), (29,23), (34,17)),
                    Line(2.5, (12,30), (17,34), (21,27), (30,27), (32,33))],
            });
            nodes.Add(new UiNode { Key = "jumpHead", Style = Box(jx+2,jy-10,6,6) with { Background = jump.Color } });
            nodes.Add(new UiNode
            {
                Key = "crouch", Name = Crouch ? "起身" : "蹲下", Role = UiRole.Button, Style = crouch,
                VectorPaths = [Line(2.6, (15,24), (21,17)), Line(2.2, (21,17), (24,21), (30,20)),
                    Line(2.4, (11,29), (19,29), (15,24), (23,24), (26,30))],
            });
            nodes.Add(new UiNode { Key = "crouchHead", Style = Box(cx+4,cy-8,5.5,5.5) with { Background = crouch.Color } });
            if (_unit >= 0)
            {
                var (x,y) = Center(Button.Unit);
                string label = $"{(_running ? "停止" : "启动")} {_unit+1:00} 号机";
                nodes.Add(new UiNode
                {
                    Key = "unit", Name = label, Role = UiRole.Button,
                    Style = Plate(x,y,104,34, _pressed == Button.Unit) with { Border = new UiBorder(s, mint) },
                    Text = new UiText(label, new TextStyle("ui", 13*s, 34*s, 600), Align: TextAlign.Center),
                });
            }

            var pos = _move == null ? new Vector2(64, _size.Y-62) : _origin;
            var thumb = pos + Stick * (25 / Math.Max(1, Stick.Length()));
            nodes.Add(new UiNode
            {
                Key = "base", Name = "移动",
                Style = Box(pos.X,pos.Y,76,76) with
                {
                    Background = new UiColor(.02,.06,.08,.34), Border = new UiBorder(s, rim), Color = white,
                    Shadows = shadow,
                },
                VectorPaths = [Line(1.6, (34,12), (38,9), (42,12)), Line(1.6, (34,64), (38,67), (42,64)),
                    Line(1.6, (12,34), (9,38), (12,42)), Line(1.6, (64,34), (67,38), (64,42))],
            });
            nodes.Add(new UiNode
            {
                Key = "stick", Style = Box(thumb.X,thumb.Y,24,24) with
                {
                    Background = _move == null ? new UiColor(.92,1,1,.78) : mint,
                    Border = new UiBorder(s, white), Outline = new UiOutline(s, 3*s, rim), Shadows = shadow,
                },
            });
        }
        return new UiNode { Key = "touch", Children = nodes, PointerEvents = UiPointerEvents.None };
    }
}
