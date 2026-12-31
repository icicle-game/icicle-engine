using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Editor.Viewport;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor;

/// <summary>
/// Render-side state of one App that a single owner keeps there. Each call sends only when the value differs from what
/// the App took or is taking; a transient failure or a replaced App makes the next call send it again.
/// </summary>
public abstract class RenderLease
{
    private protected RenderLease(AppSession app, string owner)
    {
        App = app;
        Owner = owner;
    }

    public string Owner { get; }

    private protected AppSession App { get; }

    // The replaced App took none of this state.
    internal abstract void Reset();
}

/// <summary>
/// One owner's state for one Window: presence (for an added Window), enabled, size, View Override, View Mode,
/// Ground Grid and screen layout.
/// </summary>
public sealed class WindowLease : RenderLease
{
    private readonly bool _add;
    private readonly LeaseSlot<bool> _added = new();
    private readonly LeaseSlot<bool> _enabled = new();
    private readonly LeaseSlot<(int Width, int Height)> _size = new();
    private readonly LeaseSlot<(bool OfGame, CameraKey Camera)> _view = new();
    private readonly LeaseSlot<string> _mode = new();
    private readonly LeaseSlot<string> _grid = new();
    private readonly LeaseSlot<ScreenKey> _screen = new();
    private bool _wantEnabled = true;
    private bool _adopted;

    internal WindowLease(AppSession app, string owner, string window, bool add)
        : base(app, owner)
    {
        Window = window;
        _add = add;
    }

    public string Window { get; }

    internal bool Adds => _add;

    public void Enable(bool enabled)
    {
        _wantEnabled = enabled;
        // A Window the App does not have already draws nothing.
        if (!enabled && _add && !_added.Held) return;
        Ready();
        SendEnabled();
    }

    public void Size(int width, int height)
    {
        Ready();
        _size.Send(App, "render.set_window_size", Window, (width, height), static (w, s) => new JsonObject
        {
            ["window"] = w,
            ["width"] = s.Width,
            ["height"] = s.Height,
        });
    }

    /// <summary>
    /// Sends <paramref name="camera"/> as the Window's View Override, or ends that without one, so that the Window shows what the Camera of
    /// the Game shows. The camera's navigation speed is not part of it.
    /// </summary>
    public void View(EditorCamera? camera)
    {
        Ready();
        _view.Send(App, "render.set_view_override", Window, (camera is null, camera is null ? default : CameraKey.From(camera)), static (w, k) => new JsonObject
        {
            ["window"] = w,
            ["override"] = k.OfGame ? null : CameraMath.ViewOverrideJson(k.Camera.ToCamera()),
        });
    }

    /// <summary>Has <see cref="View"/> send also a view that was only adopted: from now on the Camera of the Game may go elsewhere.</summary>
    public void HoldView()
    {
        if (!_adopted) return;
        _adopted = false;
        _view.Reset();
    }

    /// <summary>Records <paramref name="camera"/> as the view the App already shows, so <see cref="View"/> sends only a different one.</summary>
    public void AdoptView(EditorCamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        _view.Adopt((false, CameraKey.From(camera)));
        _adopted = true;
    }

    public void Mode(string mode)
    {
        ArgumentException.ThrowIfNullOrEmpty(mode);
        Ready();
        _mode.Send(App, "render.set_view_mode", Window, mode, static (w, m) => new JsonObject
        {
            ["window"] = w,
            ["mode"] = m,
        });
    }

    /// <summary>Draws the Ground Grid in <paramref name="plane"/>, or none without one.</summary>
    public void Grid(string? plane)
    {
        Ready();
        _grid.Send(App, "render.set_grid", Window, plane ?? string.Empty, static (w, p) => new JsonObject
        {
            ["window"] = w,
            ["grid"] = p.Length > 0 ? new JsonObject { ["plane"] = p } : null,
        });
    }

    /// <summary>Sets where Screen Messages go: logical <paramref name="scale"/> and edge insets; an omitted inset is left to the App.</summary>
    public void Screen(double scale, double top, double? right = null, double? bottom = null, double? left = null)
    {
        Ready();
        _screen.Send(App, "render.set_screen_layout", Window, new ScreenKey(scale, top, right, bottom, left), static (w, k) =>
        {
            var inset = new JsonObject { ["top"] = k.Top };
            if (k.Right is { } r) inset["right"] = r;
            if (k.Bottom is { } b) inset["bottom"] = b;
            if (k.Left is { } l) inset["left"] = l;
            return new JsonObject
            {
                ["window"] = w,
                ["scale"] = k.Scale,
                ["inset"] = inset,
            };
        });
    }

    internal override void Reset()
    {
        _added.Reset();
        ResetState();
    }

    // Every other state needs the Window: a fresh add sends all of it again, and keeps a disabled Window from drawing.
    private void Ready()
    {
        if (!_add || _added.Held) return;
        ResetState();
        _added.Send(App, "render.add_window", Window, true, static (w, _) => new JsonObject
        {
            ["window"] = w,
            ["width"] = 1,
            ["height"] = 1,
        });
        if (!_wantEnabled) SendEnabled();
    }

    private void SendEnabled() =>
        _enabled.Send(App, "render.set_enabled", Window, _wantEnabled, static (w, on) => new JsonObject
        {
            ["window"] = w,
            ["enabled"] = on,
        });

    private void ResetState()
    {
        _enabled.Reset();
        _size.Reset();
        _view.Reset();
        _mode.Reset();
        _grid.Reset();
        _screen.Reset();
    }

    private readonly record struct ScreenKey(double Scale, double Top, double? Right, double? Bottom, double? Left);
}

/// <summary>One owner's Highlight or Debug Draw layer: a layer name shown on a set of Windows.</summary>
public sealed class LayerLease : RenderLease
{
    private readonly LeaseSlot<HighlightKey> _highlight = new();
    private readonly LeaseSlot<EmptyLayer> _empty = new();
    private ILeaseSlot? _draw;
    private bool _outlining;
    private bool _clearing;

    internal LayerLease(AppSession app, string owner, string layer)
        : base(app, owner)
    {
        Layer = layer;
    }

    public string Layer { get; }

    /// <summary>Outlines <paramref name="entities"/> in <paramref name="windows"/> with <c>render.set_highlight</c>.</summary>
    public void Highlight(ImmutableArray<string> windows, ulong[] entities, int order, UiColor color)
    {
        ArgumentNullException.ThrowIfNull(entities);
        // Outlining nothing is the App's own default, so an empty layer is sent only to undo what this lease outlined.
        if (entities.Length > 0) _outlining = true;
        else if (!_outlining) return;
        _highlight.Send(App, "render.set_highlight", Layer, new HighlightKey(windows, entities, order, color), static (layer, k) =>
        {
            var lin = ColorMath.LinearColor(k.Color);
            var ents = new JsonArray();
            foreach (var e in k.Entities) ents.Add((JsonNode?)JsonValue.Create(e));
            return new JsonObject
            {
                ["entities"] = ents,
                ["layer"] = layer,
                ["order"] = k.Order,
                ["color"] = new JsonArray(lin.R, lin.G, lin.B, lin.A),
                ["windows"] = WindowsJson(k.Windows),
            };
        });
    }

    /// <summary>Draws the shapes <paramref name="build"/> makes from <paramref name="shapes"/> in <paramref name="windows"/>; builds them only when <paramref name="shapes"/> changed.</summary>
    public void Draw<TShapes>(ImmutableArray<string> windows, in TShapes shapes, Func<TShapes, JsonArray> build)
        where TShapes : struct, IEquatable<TShapes>
    {
        ArgumentNullException.ThrowIfNull(build);
        if (_draw is not LeaseSlot<DrawKey<TShapes>> slot)
        {
            slot = new LeaseSlot<DrawKey<TShapes>>();
            _draw = slot;
        }
        _clearing = false;
        _empty.Reset();
        slot.Send(App, "render.debug_draw", Layer, new DrawKey<TShapes>(windows, shapes, build), static (layer, k) => new JsonObject
        {
            ["windows"] = WindowsJson(k.Windows),
            ["layer"] = layer,
            ["shapes"] = k.Build(k.Shapes),
        });
    }

    /// <summary>Empties the Debug Draw layer if this lease drew it on the App.</summary>
    public void Clear()
    {
        if (_draw is { Held: true } drawn)
        {
            drawn.Reset();
            _clearing = true;
        }
        // Drawing nothing is the App's own default, so only a layer this lease drew is emptied.
        if (!_clearing) return;
        _empty.Send(App, "render.debug_draw", Layer, default, static (layer, _) => new JsonObject
        {
            ["layer"] = layer,
            ["shapes"] = new JsonArray(),
        });
    }

    internal override void Reset()
    {
        _outlining = false;
        _clearing = false;
        _highlight.Reset();
        _empty.Reset();
        _draw?.Reset();
    }

    private static JsonArray WindowsJson(ImmutableArray<string> windows)
    {
        var arr = new JsonArray();
        foreach (var w in windows) arr.Add((JsonNode?)JsonValue.Create(w));
        return arr;
    }

    private readonly struct HighlightKey(ImmutableArray<string> windows, ulong[] entities, int order, UiColor color) : IEquatable<HighlightKey>
    {
        public ImmutableArray<string> Windows { get; } = windows;
        public ulong[] Entities { get; } = entities;
        public int Order { get; } = order;
        public UiColor Color { get; } = color;

        public bool Equals(HighlightKey other) =>
            Order == other.Order &&
            Color.Equals(other.Color) &&
            SameWindows(Windows, other.Windows) &&
            (ReferenceEquals(Entities, other.Entities) || Entities.AsSpan().SequenceEqual(other.Entities));

        public override bool Equals(object? obj) => obj is HighlightKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Order, Color, Entities.Length);
    }

    private readonly struct DrawKey<TShapes>(ImmutableArray<string> windows, TShapes shapes, Func<TShapes, JsonArray> build) : IEquatable<DrawKey<TShapes>>
        where TShapes : struct, IEquatable<TShapes>
    {
        public ImmutableArray<string> Windows { get; } = windows;
        public TShapes Shapes { get; } = shapes;
        public Func<TShapes, JsonArray> Build { get; } = build;

        public bool Equals(DrawKey<TShapes> other) => Shapes.Equals(other.Shapes) && SameWindows(Windows, other.Windows);
        public override bool Equals(object? obj) => obj is DrawKey<TShapes> other && Equals(other);
        public override int GetHashCode() => Shapes.GetHashCode();
    }

    private static bool SameWindows(ImmutableArray<string> a, ImmutableArray<string> b) =>
        a == b || a.AsSpan().SequenceEqual(b.AsSpan());

    private readonly record struct EmptyLayer;
}

/// <summary>One owner's App-wide state: the Render Hiding set.</summary>
public sealed class AppLease : RenderLease
{
    private readonly LeaseSlot<EntityList> _hidden = new();
    private bool _hiding;

    internal AppLease(AppSession app, string owner)
        : base(app, owner)
    {
    }

    /// <summary>Hides <paramref name="entities"/> with <c>render.set_hidden</c>.</summary>
    public void Hide(ulong[] entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        // Hiding nothing is the App's own default, so an empty set is sent only to undo what this lease hid.
        if (entities.Length > 0) _hiding = true;
        else if (!_hiding) return;
        _hidden.Send(App, "render.set_hidden", string.Empty, new EntityList(entities), static (_, k) =>
        {
            var arr = new JsonArray();
            foreach (var e in k.Entities) arr.Add((JsonNode?)JsonValue.Create(e));
            return new JsonObject { ["entities"] = arr };
        });
    }

    internal override void Reset()
    {
        _hiding = false;
        _hidden.Reset();
    }

    private readonly struct EntityList(ulong[] entities) : IEquatable<EntityList>
    {
        public ulong[] Entities { get; } = entities;
        public bool Equals(EntityList other) => ReferenceEquals(Entities, other.Entities) || Entities.AsSpan().SequenceEqual(other.Entities);
        public override bool Equals(object? obj) => obj is EntityList other && Equals(other);
        public override int GetHashCode() => Entities.Length;
    }
}

internal interface ILeaseSlot
{
    bool Held { get; }
    void Reset();
}

// One value a lease keeps on its App. It stays recorded while its call runs, so an equal value is not sent twice.
internal sealed class LeaseSlot<T> : ILeaseSlot
    where T : IEquatable<T>
{
    private T? _value;
    private int _sends;

    public bool Held { get; private set; }

    public void Send(AppSession app, string method, string target, in T value, Func<string, T, JsonObject> build)
    {
        if (Held && value.Equals(_value)) return;
        _value = value;
        Held = true;
        var send = ++_sends;
        EditorAsync.Track(ForgetOnTransientAsync(send, app.CallAsync(method, build(target, value))), $"lease:{method}");
    }

    public void Adopt(in T value)
    {
        _value = value;
        Held = true;
        _sends++;
    }

    public void Reset()
    {
        Held = false;
        _sends++;
    }

    // Only a transient failure is worth sending again; any other one would fail the same way on every frame.
    private async Task ForgetOnTransientAsync(int send, Task call)
    {
        try { await call; }
        catch (Exception ex)
        {
            if (AppSession.IsTransient(ex) && send == _sends) Held = false;
            throw;
        }
    }
}
