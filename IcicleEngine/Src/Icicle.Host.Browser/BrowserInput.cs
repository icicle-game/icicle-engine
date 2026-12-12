using System.Buffers.Binary;
using System.Text;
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
    private readonly Action? _ready;
    private readonly HashSet<string> _attachedWindows = new(StringComparer.Ordinal);
    private byte[] _binScratch = new byte[4096];
    private bool _disposed;

    /// <param name="ready">Called when an attached window queues input that waits for the next drain.</param>
    public BrowserInput(IBrowserBridge bridge, Action? ready = null)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
        _ready = ready;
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
        if (_ready is not null) _bridge.InputSetReadyCallback(windowId, _ready);
        _attachedWindows.Add(windowId);
    }

    public void DetachWindow(string windowId)
    {
        if (_attachedWindows.Remove(windowId))
            _bridge.InputDetach(windowId);
    }

    internal void TransferWindowsTo(BrowserInput next)
    {
        if (_ready != next._ready)
            foreach (var windowId in _attachedWindows)
                _bridge.InputSetReadyCallback(windowId, next._ready);
        next._attachedWindows.UnionWith(_attachedWindows);
        _attachedWindows.Clear();
    }

    public IReadOnlyList<HostInputEvent> Drain()
    {
        if (_disposed) return [];
        var written = _bridge.InputDrainBin(_binScratch);
        if (written == 0) return [];
        if (written > 0) return ParseBinaryEvents(_binScratch.AsSpan(0, written));
        if (written != int.MinValue)
        {
            var needed = checked(-written);
            if (_binScratch.Length < needed) _binScratch = new byte[needed];
            written = _bridge.InputDrainBin(_binScratch);
            return written > 0 ? ParseBinaryEvents(_binScratch.AsSpan(0, written)) : [];
        }
        var json = _bridge.InputDrainJson();
        return ParseEvents(json);
    }

    /// <summary>Decodes a little-endian binary event buffer produced by <c>inputDrainBin</c>.</summary>
    public static IReadOnlyList<HostInputEvent> ParseBinaryEvents(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return [];
        var list = new List<HostInputEvent>();
        var pos = 0;
        while (pos < bytes.Length)
        {
            var kind = bytes[pos++];
            var window = ReadBinWindow(bytes, ref pos);
            HostInputEvent? ev = kind switch
            {
                1 => ParseBinPointer(window, bytes, ref pos),
                2 => new WheelInputEvent(
                    window,
                    ReadF64(bytes, ref pos),
                    ReadF64(bytes, ref pos),
                    ReadF64(bytes, ref pos),
                    ReadF64(bytes, ref pos),
                    (InputModifier)ReadI32(bytes, ref pos)),
                3 => new KeyInputEvent(
                    window,
                    bytes[pos++] == 1 ? KeyPhase.Up : KeyPhase.Down,
                    ReadBinString(bytes, ref pos),
                    ReadBinString(bytes, ref pos),
                    bytes[pos++] != 0,
                    (InputModifier)ReadI32(bytes, ref pos)),
                4 => new TextInputEvent(window, ReadBinString(bytes, ref pos)),
                5 => ParseBinIme(window, bytes, ref pos),
                6 => ParseBinDrop(window, bytes, ref pos),
                7 => bytes[pos++] switch
                {
                    2 => new FocusInputEvent(window, false, Background: true),
                    var value => new FocusInputEvent(window, value != 0),
                },
                8 => ParseBinGamepad(window, bytes, ref pos),
                9 => new TouchInputEvent(
                    window,
                    bytes[pos++] switch
                    {
                        0 => TouchPhase.Start,
                        1 => TouchPhase.Move,
                        2 => TouchPhase.End,
                        _ => TouchPhase.Cancel,
                    },
                    ReadI32(bytes, ref pos),
                    ReadF64(bytes, ref pos),
                    ReadF64(bytes, ref pos)),
                _ => throw new InvalidDataException($"Unknown browser input opcode {kind} at offset {pos - 1}."),
            };
            if (ev is not null) list.Add(ev);
        }
        return list;
    }

    private static PointerInputEvent ParseBinPointer(string window, ReadOnlySpan<byte> b, ref int pos)
    {
        var phase = b[pos++] switch
        {
            1 => PointerPhase.Down,
            2 => PointerPhase.Up,
            3 => PointerPhase.Cancel,
            _ => PointerPhase.Move,
        };
        var hasDelta = b[pos++] != 0;
        var pointerId = ReadI32(b, ref pos);
        var x = ReadF64(b, ref pos);
        var y = ReadF64(b, ref pos);
        var button = ReadI32(b, ref pos);
        var buttons = ReadI32(b, ref pos);
        var modifiers = (InputModifier)ReadI32(b, ref pos);
        double? dx = hasDelta ? ReadF64(b, ref pos) : null;
        double? dy = hasDelta ? ReadF64(b, ref pos) : null;
        return new PointerInputEvent(window, phase, pointerId, x, y, button, buttons, modifiers, dx, dy);
    }

    private static ImeInputEvent ParseBinIme(string window, ReadOnlySpan<byte> b, ref int pos)
    {
        var phase = b[pos++] switch
        {
            0 => ImePhase.Start,
            1 => ImePhase.Update,
            2 => ImePhase.Commit,
            _ => ImePhase.Cancel,
        };
        var hasCursor = b[pos++] != 0;
        int? cursor = hasCursor ? ReadI32(b, ref pos) : null;
        var text = ReadBinString(b, ref pos);
        return new ImeInputEvent(window, phase, text, cursor);
    }

    private static DropInputEvent ParseBinDrop(string window, ReadOnlySpan<byte> b, ref int pos)
    {
        var x = ReadF64(b, ref pos);
        var y = ReadF64(b, ref pos);
        var count = ReadI32(b, ref pos);
        var paths = count == 0 ? [] : new string[count];
        for (var i = 0; i < count; i++) paths[i] = ReadBinString(b, ref pos);
        return new DropInputEvent(window, x, y, paths);
    }

    private static GamepadInputEvent ParseBinGamepad(string window, ReadOnlySpan<byte> b, ref int pos)
    {
        var id = ReadI32(b, ref pos);
        var connected = b[pos++] != 0;
        var buttons = (GamepadButton)ReadI32(b, ref pos);
        var axes = new float[6];
        for (var i = 0; i < 6; i++) axes[i] = ReadF32(b, ref pos);
        return new GamepadInputEvent(window, id, connected, buttons, axes);
    }

    private static int ReadI32(ReadOnlySpan<byte> b, ref int pos)
    {
        var v = BinaryPrimitives.ReadInt32LittleEndian(b[pos..]);
        pos += 4;
        return v;
    }

    private static float ReadF32(ReadOnlySpan<byte> b, ref int pos)
    {
        var v = BinaryPrimitives.ReadSingleLittleEndian(b[pos..]);
        pos += 4;
        return v;
    }

    private static double ReadF64(ReadOnlySpan<byte> b, ref int pos)
    {
        var v = BinaryPrimitives.ReadDoubleLittleEndian(b[pos..]);
        pos += 8;
        return v;
    }

    private static string ReadBinWindow(ReadOnlySpan<byte> b, ref int pos)
    {
        var len = ReadI32(b, ref pos);
        if (len == 0) return string.Empty;
        var slice = b.Slice(pos, len);
        pos += len;
        return slice.SequenceEqual("main"u8) ? "main" : Encoding.UTF8.GetString(slice);
    }

    private static string ReadBinString(ReadOnlySpan<byte> b, ref int pos)
    {
        var len = ReadI32(b, ref pos);
        if (len == 0) return string.Empty;
        var s = Encoding.UTF8.GetString(b.Slice(pos, len));
        pos += len;
        return s;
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
                "focus" => new FocusInputEvent(window, GetBool(el, "focused"), GetBool(el, "background")),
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
