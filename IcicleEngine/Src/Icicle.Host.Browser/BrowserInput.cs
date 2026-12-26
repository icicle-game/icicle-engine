using System.Buffers.Binary;
using System.Text;
using Icicle.Core;

namespace Icicle.Host.Browser;

/// <summary>
/// Browser DOM <see cref="IHostInput"/> adapter draining rAF-batched events from <c>icicle-browser.js</c>,
/// managing IME textarea positioning, cursor, pointer lock, and Ctrl+V paste-first clipboard reads.
/// </summary>
public sealed class BrowserInput : IHostInput, IDisposable
{
    public const double PasteWaitMs = 1000.0;

    private readonly IBrowserBridge _bridge;
    private readonly HashSet<string> _attachedWindows = new(StringComparer.Ordinal);
    private byte[] _binScratch = new byte[4096];
    private bool _disposed;

    public BrowserInput(IBrowserBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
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
        var written = _bridge.InputDrainBin(_binScratch);
        if (written == 0) return [];
        if (written < 0)
        {
            _binScratch = new byte[checked(-written)];
            written = _bridge.InputDrainBin(_binScratch);
        }
        return written > 0 ? ParseBinaryEvents(_binScratch.AsSpan(0, written)) : [];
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
}
