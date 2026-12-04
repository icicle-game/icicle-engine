using System.Text.Json;
using Icicle.Core;

namespace Icicle.Host.Browser;

/// <summary>
/// Browser DOM <see cref="IHostInput"/> adapter draining rAF-batched events from <c>icicle-browser.js</c>,
/// managing IME textarea positioning, cursor, pointer lock, and Ctrl+V paste-first clipboard reads.
/// </summary>
public sealed class BrowserInput : IHostInput, IDisposable
{
    public const double PasteWaitMs = 1000.0;
    public const double PixelsPerNotch = 100.0;
    public const double LinesPerNotch = 3.0;

    private static readonly int[] ButtonBits = [1, 4, 2];

    private readonly IBrowserBridge _bridge;
    private readonly HashSet<string> _attachedWindows = new(StringComparer.Ordinal);
    private bool _disposed;

    public BrowserInput(IBrowserBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
    }

    /// <summary>Converts a DOM button index to its <c>buttons</c> bitmask bit (middle=4, right=2).</summary>
    public static int ButtonBit(int button) =>
        (uint)button < (uint)ButtonBits.Length ? ButtonBits[button] : 1 << button;

    /// <summary>Converts a DOM wheel delta (<c>deltaMode</c> 0=px, 1=lines, 2=pages) into upward wheel notches.</summary>
    public static double WheelNotches(double delta, int deltaMode)
    {
        if (delta == 0.0) return 0.0;
        var per = deltaMode == 1 ? LinesPerNotch : deltaMode == 2 ? 1.0 : PixelsPerNotch;
        return -delta / per;
    }

    /// <summary>Scales DOM client coordinates into canvas pixel coordinates.</summary>
    public static (double X, double Y) ScalePoint(
        double clientX,
        double clientY,
        double rectLeft,
        double rectTop,
        double rectWidth,
        double rectHeight,
        double canvasWidth,
        double canvasHeight)
    {
        var sx = rectWidth > 0.0 ? canvasWidth / rectWidth : 1.0;
        var sy = rectHeight > 0.0 ? canvasHeight / rectHeight : 1.0;
        return ((clientX - rectLeft) * sx, (clientY - rectTop) * sy);
    }

    public void AttachWindow(string windowId, string selectorOrId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _bridge.InputAttach(windowId, selectorOrId);
        _attachedWindows.Add(windowId);
    }

    public void DetachWindow(string windowId)
    {
        if (_attachedWindows.Remove(windowId))
            _bridge.InputDetach(windowId);
    }

    public IReadOnlyList<HostInputEvent> Drain()
    {
        if (_disposed) return [];
        var json = _bridge.InputDrainJson();
        return ParseEvents(json);
    }

    public void SetImeState(string window, HostImeState? state)
    {
        if (_disposed) return;
        if (state is null)
        {
            _bridge.InputSetImeState(window, active: false, 0, 0, 0, 0);
            return;
        }
        var (x, y, w, h) = state.Rect;
        _bridge.InputSetImeState(window, active: true, x, y, w, h);
    }

    public void SetCursor(string window, string cursor)
    {
        if (_disposed) return;
        _bridge.InputSetCursor(window, cursor);
    }

    public void SetPointerLock(string window, bool locked)
    {
        if (_disposed) return;
        _bridge.InputSetPointerLock(window, locked);
    }

    public Task<string> ReadClipboardAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pasted = _bridge.InputTakeRecentPaste(PasteWaitMs);
        return pasted is not null ? Task.FromResult(pasted) : _bridge.ClipboardReadTextAsync();
    }

    public Task WriteClipboardAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _bridge.ClipboardWriteTextAsync(text);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var win in _attachedWindows)
            _bridge.InputDetach(win);
        _attachedWindows.Clear();
    }

    /// <summary>Parses a JSON array of normalized DOM bridge input events without reflection.</summary>
    public static IReadOnlyList<HostInputEvent> ParseEvents(string json)
    {
        if (string.IsNullOrEmpty(json) || json == "[]") return [];
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var count = doc.RootElement.GetArrayLength();
        if (count == 0) return [];

        var list = new List<HostInputEvent>(count);
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var kind = GetString(el, "kind");
            var window = GetString(el, "window");
            HostInputEvent? ev = kind switch
            {
                "pointer" => ParsePointer(window, el),
                "wheel" => new WheelInputEvent(
                    window,
                    GetDouble(el, "x"),
                    GetDouble(el, "y"),
                    GetDouble(el, "dx"),
                    GetDouble(el, "dy"),
                    (InputModifier)GetInt(el, "modifiers")),
                "key" => new KeyInputEvent(
                    window,
                    GetString(el, "phase") == "up" ? KeyPhase.Up : KeyPhase.Down,
                    GetString(el, "code"),
                    GetString(el, "key"),
                    GetBool(el, "repeat"),
                    (InputModifier)GetInt(el, "modifiers")),
                "text" => new TextInputEvent(window, GetString(el, "text")),
                "ime" => new ImeInputEvent(
                    window,
                    GetString(el, "phase") switch
                    {
                        "start" => ImePhase.Start,
                        "update" => ImePhase.Update,
                        "commit" => ImePhase.Commit,
                        _ => ImePhase.Cancel,
                    },
                    GetString(el, "text"),
                    TryGetInt(el, "cursor")),
                "drop" => new DropInputEvent(
                    window,
                    GetDouble(el, "x"),
                    GetDouble(el, "y"),
                    ParseStrings(el, "paths")),
                "focus" => new FocusInputEvent(window, GetBool(el, "focused")),
                "gamepad" => new GamepadInputEvent(
                    window,
                    GetInt(el, "gamepadId"),
                    GetBool(el, "connected"),
                    (GamepadButton)GetInt(el, "buttons"),
                    ParseAxes(el, "axes")),
                "touch" => new TouchInputEvent(
                    window,
                    GetString(el, "phase") switch
                    {
                        "start" => TouchPhase.Start,
                        "move" => TouchPhase.Move,
                        "end" => TouchPhase.End,
                        _ => TouchPhase.Cancel,
                    },
                    GetInt(el, "touchId"),
                    GetDouble(el, "x"),
                    GetDouble(el, "y")),
                _ => null,
            };
            if (ev is not null) list.Add(ev);
        }
        return list;
    }

    private static PointerInputEvent ParsePointer(string window, JsonElement el)
    {
        var phase = GetString(el, "phase") switch
        {
            "down" => PointerPhase.Down,
            "up" => PointerPhase.Up,
            "cancel" => PointerPhase.Cancel,
            _ => PointerPhase.Move,
        };
        return new PointerInputEvent(
            window,
            phase,
            GetInt(el, "pointerId", 1),
            GetDouble(el, "x"),
            GetDouble(el, "y"),
            GetInt(el, "button"),
            GetInt(el, "buttons"),
            (InputModifier)GetInt(el, "modifiers"),
            TryGetDouble(el, "dx"),
            TryGetDouble(el, "dy"));
    }

    private static string[] ParseStrings(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s) list.Add(s);
        }
        return [.. list];
    }

    private static float[] ParseAxes(JsonElement el, string name)
    {
        var axes = new float[6];
        if (!el.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return axes;
        var i = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (i >= 6) break;
            if (item.ValueKind == JsonValueKind.Number && item.TryGetSingle(out var v)) axes[i] = v;
            i++;
        }
        return axes;
    }

    private static string GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? string.Empty : string.Empty;

    private static bool GetBool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static int GetInt(JsonElement el, string name, int fallback = 0) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : fallback;

    private static int? TryGetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : null;

    private static double GetDouble(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var v) ? v : 0.0;

    private static double? TryGetDouble(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var v) ? v : null;
}
