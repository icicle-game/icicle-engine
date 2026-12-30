using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Text;

namespace Icicle.UI;

/// <summary>How focus last moved; only keyboard navigation (or active text fields) shows the focus ring.</summary>
public enum UiInputModality : byte
{
    Keyboard,
    Pointer,
}

/// <summary>Active drag state observed by nodes rendering drop feedback.</summary>
public sealed record UiDragState(
    UiDragPayload Payload,
    string SourceId,
    double X,
    double Y,
    string? TargetId,
    UiDropEffect? Effect,
    JsonNode? Feedback);

/// <summary>Snapshot of a <see cref="UiSurface"/>'s interaction and text-editing state.</summary>
public sealed record UiInputState(
    string? HoveredId,
    IReadOnlySet<string> Hovered,
    string? TooltipId,
    string? ShownTooltipId,
    double PointerX,
    double PointerY,
    string? ActiveId,
    string? CapturedId,
    string? FocusedId,
    bool FocusVisible,
    UiInputModality Modality,
    int Caret,
    bool CaretVisible,
    (int Start, int End) Selection,
    bool ImeComposing,
    string ImePreedit,
    int ImeCursor,
    IReadOnlySet<string> PressedKeys,
    UiDragState? Drag);

/// <summary>Panel-scoped and global keyboard routing hooks evaluated after focused node and navigation.</summary>
/// <param name="Panel">Gets the chord, the Panel with the focus and the event; returns whether it used the key.</param>
/// <param name="Global">Gets the chord and the event of a key that no Panel used; returns whether it used the key.</param>
public sealed record UiKeyRouting(
    Func<string, string, UiKeyEvent, bool>? Panel = null,
    Func<string, UiKeyEvent, bool>? Global = null);

/// <param name="HandlerContext">
/// Context that input dispatch and per-frame timers run handlers under, so the awaits those handlers start resume
/// on it; <see langword="null"/> leaves the caller's context in place.
/// </param>
public sealed record UiSurfaceOptions(
    string WindowId = "main",
    Func<double>? Now = null,
    IGpuTexture? SeparateOutput = null,
    bool PublishOverlay = false,
    SynchronizationContext? HandlerContext = null);

/// <summary>
/// Complete UI input state machine paired with a <see cref="UiTree"/>: rounded-box picking, bubbling,
/// pointer capture/lock, multi-click detection, hover intents with submenu safe triangles, Panel focus
/// scopes, 7 composite roving widgets with type-ahead, strict keyboard routing, clipboard, drag-and-drop
/// with edge auto-scrolling and OS file drops, and timed tooltips.
/// </summary>
public sealed class UiSurface
{
    public const double ClickIntervalMs = 400.0;
    public const double ClickDistancePx = 4.0;

    private enum CompositeAxis : byte
    {
        Vertical,
        Horizontal,
        Both,
        Grid,
    }

    private enum TooltipHideMode : byte
    {
        Close,
        Dismiss,
        Suppress,
    }

    private sealed class PressState(
        string id,
        string targetId,
        double startX,
        double startY,
        int button,
        int clickCount,
        string? dragSource)
    {
        public string Id { get; } = id;
        public string TargetId { get; } = targetId;
        public double StartX { get; } = startX;
        public double StartY { get; } = startY;
        public int Button { get; } = button;
        public int ClickCount { get; } = clickCount;
        public string? DragSource { get; } = dragSource;
        public bool Moved;
    }

    private sealed class DragRecord(UiDragPayload payload, string sourceId, Func<UiNode> preview)
    {
        public UiDragPayload Payload { get; } = payload;
        public string SourceId { get; } = sourceId;
        public Func<UiNode> Preview { get; } = preview;
        public string? TargetId;
        public UiDropEffect? Effect;
        public JsonNode? Feedback;
        public bool HidePreview;
    }

    private sealed class IntentRecord(double since)
    {
        public double Since { get; } = since;
        public bool Fired;
    }

    private sealed class SurfaceTextHost(UiSurface owner) : IUiTextSessionHost
    {
        public double Now() => owner._now();
        public void Copy(string text) => owner.Copy(text);

        public void Paste(Action<string> insert)
        {
            if (owner._host is null)
            {
                insert(owner._clipboard);
                return;
            }
            var text = owner.PasteAsync();
            // A read that has already finished inserts here, so a failing insert reaches Dispatch's caller.
            if (text.IsCompletedSuccessfully) insert(text.Result);
            else _ = InsertAsync(text, insert);
        }

        // Paste runs inside Dispatch, so awaiting the read inserts under HandlerContext when one is set.
        private static async Task InsertAsync(Task<string> text, Action<string> insert) => insert(await text);

        public void SetIme(HostImeState? state) => owner._host?.SetImeState(owner.WindowId, state);
    }

    private static long s_focusMoves;

    private readonly Func<double> _now;
    private readonly SynchronizationContext? _handlerContext;
    private readonly SurfaceTextHost _textHost;
    private readonly HashSet<string> _pressedKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _panelFocus = new(StringComparer.Ordinal);
    private readonly List<(string Portal, string Opener)> _openers = [];
    private readonly Dictionary<string, string> _roving = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IntentRecord> _intents = new(StringComparer.Ordinal);
    private HashSet<string> _hovered = new(StringComparer.Ordinal);
    private List<string> _hoverPath = [];
    private HashSet<string> _autoFocusSeen = new(StringComparer.Ordinal);
    private IHostInput? _host;
    private string? _hoveredId;
    private double _pointerX;
    private double _pointerY;
    private double _lastMoveAt;
    private double _lastX;
    private double _lastY;
    private PressState? _press;
    private string? _activeId;
    private string? _capturedId;
    private UiNode? _capturedNode;
    private bool _locked;
    private (double X, double Y, double At, int Button, int Count)? _lastClick;
    private DragRecord? _drag;
    private Action<double, double>? _scrollbarDrag;
    private string? _focusedId;
    private long _focusedAt;
    private UiTextSession? _text;
    private UiInputModality _modality = UiInputModality.Pointer;
    private string _clipboard = string.Empty;
    private string _lastCursor = string.Empty;
    private bool _altAlone;
    private (string List, int Index, UiInputModality Modality)? _pendingIndex;
    private string _typed = string.Empty;
    private double _typedAt = double.NegativeInfinity;
    private ((double X, double Y) Apex, string Submenu)? _safe;
    private string? _tooltipCandidate;
    private double _tooltipSince;
    private string? _tooltipShown;
    private double _tooltipClosedAt = double.NegativeInfinity;
    private string? _tooltipSuppressed;
    private bool _tooltipWarm;
    private string? _tooltipDrawn;
    private IReadOnlyList<LaidOutUiNode> _lastList = [];
    private double _updatedAt;
    private string _signature = string.Empty;
    private int _revision;

    /// <summary>The nodes that it shows.</summary>
    public UiTree Tree { get; }
    public string WindowId { get; }
    public IGpuTexture? SeparateOutput { get; }
    public bool PublishOverlay { get; }
    public UiKeyRouting KeyRouting { get; set; } = new();
    public Func<UiDragPayload, UiNode> DragPreview { get; set; } = DefaultDragPreview;

    public UiSurface(UiTree tree, UiSurfaceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tree);
        Tree = tree;
        var opts = options ?? new UiSurfaceOptions();
        WindowId = opts.WindowId;
        SeparateOutput = opts.SeparateOutput;
        PublishOverlay = opts.PublishOverlay;
        _now = opts.Now ?? (static () => 0.0);
        _handlerContext = opts.HandlerContext;
        _textHost = new SurfaceTextHost(this);
    }

    public bool HoldsPointer => _capturedId is not null || _drag is not null || _scrollbarDrag is not null;
    public bool HoldsKeys => _focusedId is not null || HoldsPointer || Overlays().Count > 0;
    /// <summary>Whether a text field has the focus.</summary>
    public bool TakesText => _text is not null;
    public long FocusedAt => _focusedId is null ? 0L : _focusedAt;
    private bool FocusVisible => _focusedId is not null && (_modality == UiInputModality.Keyboard || _text is not null);

    public UiInputState State
    {
        get
        {
            var text = _text?.State ?? UiTextSessionState.Empty;
            var drag = _drag is null
                ? null
                : new UiDragState(_drag.Payload, _drag.SourceId, _pointerX, _pointerY, _drag.TargetId, _drag.Effect, _drag.Feedback);
            return new UiInputState(
                HoveredId: _hoveredId,
                Hovered: _hovered,
                TooltipId: _tooltipCandidate,
                ShownTooltipId: _tooltipShown,
                PointerX: _pointerX,
                PointerY: _pointerY,
                ActiveId: _activeId,
                CapturedId: _capturedId,
                FocusedId: _focusedId,
                FocusVisible: FocusVisible,
                Modality: _modality,
                Caret: text.Caret,
                CaretVisible: text.CaretVisible,
                Selection: text.Selection,
                ImeComposing: text.ImeComposing,
                ImePreedit: text.ImePreedit,
                ImeCursor: text.ImeCursor,
                PressedKeys: _pressedKeys,
                Drag: drag);
        }
    }

    /// <summary>Increments whenever paint-relevant interaction state changes.</summary>
    public int Revision
    {
        get
        {
            var t = _text?.State ?? UiTextSessionState.Empty;
            var d = _drag;
            var sb = new StringBuilder(128);
            for (var i = 0; i < _hoverPath.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(_hoverPath[i]);
            }
            sb.Append('|').Append(_activeId)
              .Append('|').Append(_focusedId)
              .Append('|').Append(FocusVisible ? '1' : '0')
              .Append('|').Append(t.Caret)
              .Append('|').Append(t.CaretVisible ? '1' : '0')
              .Append('|').Append(t.Selection.Start).Append(',').Append(t.Selection.End)
              .Append('|').Append(t.ImeComposing ? '1' : '0')
              .Append('|').Append(t.ImePreedit)
              .Append('|').Append(t.ImeCursor)
              .Append('|').Append(d?.TargetId)
              .Append('|').Append(d?.Effect)
              .Append('|').Append(_tooltipShown);
            var sig = sb.ToString();
            if (!string.Equals(sig, _signature, StringComparison.Ordinal))
            {
                _signature = sig;
                _revision++;
            }
            return _revision;
        }
    }

    /// <summary>Formats a canonical chord string <c>[Ctrl+][Alt+][Shift+][Meta+]&lt;Key&gt;</c>.</summary>
    public static string FormatChord(string key, string code, InputModifier modifiers)
    {
        string name;
        if (key.Length == 1 && char.IsAsciiLetter(key[0]))
        {
            name = char.ToUpperInvariant(key[0]).ToString();
        }
        else if (code.Length == 6 && code.StartsWith("Digit", StringComparison.Ordinal) && char.IsAsciiDigit(code[5]))
        {
            name = code[5..];
        }
        else if (code.Length == 4 && code.StartsWith("Key", StringComparison.Ordinal) && char.IsAsciiLetterUpper(code[3]))
        {
            name = code[3..];
        }
        else
        {
            name = code switch
            {
                "Equal" => "=",
                "Minus" => "-",
                "BracketLeft" => "[",
                "BracketRight" => "]",
                "Semicolon" => ";",
                "Quote" => "'",
                "Comma" => ",",
                "Period" => ".",
                "Slash" => "/",
                "Backslash" => "\\",
                "Backquote" => "`",
                "Space" => "Space",
                "ArrowUp" => "Up",
                "ArrowDown" => "Down",
                "ArrowLeft" => "Left",
                "ArrowRight" => "Right",
                "" => key == " " ? "Space" : key,
                _ => code,
            };
        }
        var sb = new StringBuilder(name.Length + 24);
        if ((modifiers & InputModifier.Control) != 0) sb.Append("Ctrl+");
        if ((modifiers & InputModifier.Alt) != 0) sb.Append("Alt+");
        if ((modifiers & InputModifier.Shift) != 0) sb.Append("Shift+");
        if ((modifiers & InputModifier.Meta) != 0) sb.Append("Meta+");
        sb.Append(name);
        return sb.ToString();
    }

    /// <summary>Whether <paramref name="p"/> lies inside the triangle from <paramref name="apex"/> to the nearest vertical edge of <paramref name="rect"/>.</summary>
    public static bool InSafeTriangle((double X, double Y) p, (double X, double Y) apex, LayoutRect rect)
    {
        var edgeX = apex.X <= rect.X + rect.Width * 0.5 ? rect.X : rect.X + rect.Width;
        var b = (X: edgeX, Y: rect.Y);
        var c = (X: edgeX, Y: rect.Y + rect.Height);
        static double Cross((double X, double Y) o, (double X, double Y) u, (double X, double Y) v) =>
            (u.X - o.X) * (v.Y - o.Y) - (u.Y - o.Y) * (v.X - o.X);
        var d1 = Cross(apex, b, p);
        var d2 = Cross(b, c, p);
        var d3 = Cross(c, apex, p);
        var neg = d1 < 0.0 || d2 < 0.0 || d3 < 0.0;
        var pos = d1 > 0.0 || d2 > 0.0 || d3 > 0.0;
        return !(neg && pos);
    }

    /// <summary>Default capsule preview carrying the drag payload's label.</summary>
    public static UiNode DefaultDragPreview(UiDragPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return new UiNode
        {
            Key = "capsule",
            Style = new UiStyle
            {
                Height = 24.0,
                MaxWidth = 240.0,
                Padding = Edges.Symmetric(0.0, 8.0),
                Radius = 4.0,
                Background = new UiColor(0.16, 0.17, 0.19, 0.96),
                Color = new UiColor(0.92, 0.93, 0.95, 1.0),
                Shadows =
                [
                    new UiShadow(0, 1, 2, 0, new UiColor(0, 0, 0, 0.24)),
                    new UiShadow(0, 2, 6, 0, new UiColor(0, 0, 0, 0.16)),
                ],
            },
            Text = new UiText(payload.Label, new TextStyle("ui", 12.0, 16.0)),
        };
    }

    /// <summary>Submits the focused single-line text field unless it resides inside a Portal.</summary>
    public void SubmitText()
    {
        if (_text is null) return;
        var entry = Tree.FindLayout(_text.Id);
        foreach (var e in Chain(entry))
        {
            if (e.Node.Portal is not null) return;
        }
        _text.Submit();
    }

    /// <summary>
    /// Ends the inline edit under way, or only one in <paramref name="panel"/>, as leaving the field does; the field keeps the focus.
    /// Typing in a field without <see cref="UiTextInput.OnCommit"/>, like a filter, goes on.
    /// </summary>
    public void EndText(string? panel = null)
    {
        if (_text is { Commits: true } && (panel is null || string.Equals(FocusedPanel(), panel, StringComparison.Ordinal))) LeaveText();
    }

    /// <summary>Visual text for a text input node, including inline IME preedit when composing.</summary>
    public string DisplayTextFor(LaidOutUiNode entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _text is not null && string.Equals(_text.Id, entry.Id, StringComparison.Ordinal)
            ? _text.Shown
            : UiTextSession.FieldText(Tree, entry);
    }

    /// <summary>Dispatches one normalized Host input event in logical tree pixels; returns whether the UI consumed it.</summary>
    public bool Dispatch(HostInputEvent ev, IHostInput? hostInput = null)
    {
        ArgumentNullException.ThrowIfNull(ev);
        var prev = EnterHandlerContext();
        try
        {
            return DispatchCore(ev, hostInput);
        }
        finally
        {
            LeaveHandlerContext(prev);
        }
    }

    /// <summary>Advances per-frame timers (safe triangle grace, hover intents, tooltips, caret blink, drag auto-scroll).</summary>
    public bool Update(IHostInput? hostInput = null)
    {
        var prev = EnterHandlerContext();
        try
        {
            return UpdateCore(hostInput);
        }
        finally
        {
            LeaveHandlerContext(prev);
        }
    }

    private SynchronizationContext? EnterHandlerContext()
    {
        var prev = SynchronizationContext.Current;
        if (_handlerContext is not null) SynchronizationContext.SetSynchronizationContext(_handlerContext);
        return prev;
    }

    private void LeaveHandlerContext(SynchronizationContext? prev)
    {
        if (_handlerContext is not null) SynchronizationContext.SetSynchronizationContext(prev);
    }

    private bool DispatchCore(HostInputEvent ev, IHostInput? hostInput)
    {
        Tree.Build();
        Bind(hostInput);
        FollowCapture();
        switch (ev)
        {
            case PointerInputEvent pe:
                return HandlePointer(pe);
            case WheelInputEvent we:
                HideTooltip(TooltipHideMode.Dismiss);
                return Tree.Wheel(Pick(we.X, we.Y), we.X, we.Y, we.Dx, we.Dy, we.Modifiers);
            case KeyInputEvent ke:
                return HandleKey(ke);
            case TextInputEvent te:
                return _text?.Type(te.Text) ?? false;
            case ImeInputEvent ie:
                return _text?.Ime(ie) ?? false;
            case DropInputEvent de:
                return DropFiles(de.X, de.Y, de.Paths);
            case FocusInputEvent fe:
                if (!fe.Focused) BlurWindow();
                return false;
            default:
                return false;
        }
    }

    private bool UpdateCore(IHostInput? hostInput)
    {
        Bind(hostInput);
        FollowCapture();
        var now = _now();
        var list = Tree.PaintList;
        if (!ReferenceEquals(list, _lastList))
        {
            _lastList = list;
            AfterLayout();
        }
        var delay = Tree.Motion.Tokens.Delay;
        var waiting = false;
        if (_safe.HasValue)
        {
            if (now - _lastMoveAt >= delay.SubmenuGrace) ReleaseSafe(now);
            else waiting = true;
        }
        if (_intents.Count > 0)
        {
            foreach (var id in _intents.Keys.ToArray())
            {
                if (!_intents.TryGetValue(id, out var intent) || intent.Fired) continue;
                var hi = Tree.FindNode(id)?.HoverIntent;
                if (hi is null || !RunsNow(hi.DuringDrag)) continue;
                if (now - intent.Since >= hi.Delay)
                {
                    intent.Fired = true;
                    hi.OnIntent();
                }
                else
                {
                    waiting = true;
                }
            }
        }
        var candidate = _tooltipCandidate;
        if (candidate is not null && _tooltipShown is null)
        {
            var warm = now - _tooltipClosedAt <= delay.TooltipWarmWindow;
            if (now - _tooltipSince >= (warm ? delay.TooltipWarm : delay.Tooltip))
            {
                _tooltipShown = candidate;
                _tooltipWarm = warm;
            }
            else
            {
                waiting = true;
            }
        }
        if (!string.Equals(_tooltipShown, _tooltipDrawn, StringComparison.Ordinal))
        {
            _tooltipDrawn = _tooltipShown;
            Tree.ShowTooltip(_tooltipShown, _tooltipWarm);
        }
        if (_text is not null && _text.Blink(now, delay)) waiting = true;
        var dt = Math.Clamp((now - _updatedAt) / 1000.0, 0.0, 0.1);
        _updatedAt = now;
        if (_drag is not null && AutoScroll(dt)) waiting = true;
        return waiting;
    }

    public void Copy(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _clipboard = text;
        if (_host is { } host)
        {
            _ = host.WriteClipboardAsync(text).ContinueWith(
                static _ => { },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    public async Task<string> PasteAsync(CancellationToken cancellationToken = default)
    {
        if (_host is null) return _clipboard;
        try
        {
            var text = await _host.ReadClipboardAsync(cancellationToken).ConfigureAwait(false);
            return text.Length > 0 ? text : _clipboard;
        }
        catch
        {
            return _clipboard;
        }
    }

    public void Focus(string? id, UiInputModality modality = UiInputModality.Keyboard) =>
        SetFocus(id is null ? null : Tree.FindLayout(id), modality);

    public string? FocusedPanel()
    {
        var entry = _focusedId is null ? null : Tree.FindLayout(_focusedId);
        return entry is null ? null : PanelOf(entry);
    }

    /// <summary>Scrolls an item of a virtual list or grid into view and focuses it, once it is built.</summary>
    public void FocusIndex(string listId, int index, UiInputModality modality = UiInputModality.Keyboard)
    {
        ArgumentNullException.ThrowIfNull(listId);
        if (Tree.FindLayout(listId) is not { Node.Virtual.Count: > 0 and var count } list) return;
        var at = Math.Clamp(index, 0, count - 1);
        Tree.ScrollToIndex(listId, at);
        _pendingIndex = (listId, at, modality);
        FocusPending(list);
    }

    private void FocusPending(LaidOutUiNode list)
    {
        var (_, index, modality) = _pendingIndex!.Value;
        var item = Tree.VirtualItem(list, index);
        // Waits for the item to be built, unless the list has become too short for it.
        if (item is not null || index >= (list.Node.Virtual?.Count ?? 0)) _pendingIndex = null;
        if (item is not null) SetFocus(item, modality);
    }

    // The item of a virtual list that has the focus, or gets it once it is built.
    private int? FocusedIndex(LaidOutUiNode list, LaidOutUiNode focused)
    {
        if (_pendingIndex is { } pending && string.Equals(pending.List, list.Id, StringComparison.Ordinal)) return pending.Index;
        for (var at = focused; at is not null && !ReferenceEquals(at, list); at = at.Parent)
        {
            if (Tree.VirtualIndexOf(at.Id) is { } index) return index;
        }
        return null;
    }

    private void MoveTo(LaidOutUiNode list, int index, InputModifier modifiers)
    {
        FocusIndex(list.Id, index);
        list.Node.Virtual!.OnMove?.Invoke(index, modifiers);
    }

    /// <summary>Picks the topmost node catching pointer events at <c>(x, y)</c> above <see cref="UiTree.ModalFloor"/>.</summary>
    public LaidOutUiNode? Pick(double x, double y) => PickWhere(x, y, UiNodeHelpers.CatchesPointer);

    /// <summary>Cancels an active drag or captured pointer gesture; returns whether one was active.</summary>
    public bool CancelGesture()
    {
        if (_drag is not null)
        {
            EndDrag();
            return true;
        }
        if (_capturedId is not null)
        {
            var captured = _capturedNode;
            Release();
            captured?.OnPointerCancel?.Invoke();
            return true;
        }
        return false;
    }

    public void RefreshDragPreview()
    {
        if (_drag is { HidePreview: false } drag)
        {
            Tree.SetDragPreview(drag.Preview(), (_pointerX, _pointerY));
        }
    }

    public void Retarget()
    {
        if (_drag is not null)
        {
            DragOver(_pointerX, _pointerY);
        }
    }

    public bool CyclePanels(bool back)
    {
        var panels = new List<LaidOutUiNode>();
        for (var i = 0; i < Tree.PaintList.Count; i++)
        {
            var e = Tree.PaintList[i];
            if (e.Layer == UiLayer.Base && e.Node.Panel is not null)
            {
                panels.Add(e);
            }
        }
        if (panels.Count == 0) return false;
        var current = FocusedPanel();
        var at = panels.FindIndex(p => string.Equals(p.Node.Panel, current, StringComparison.Ordinal));
        var step = back ? -1 : 1;
        var start = at == -1 ? (back ? 0 : -1) : at;
        for (var i = 1; i <= panels.Count; i++)
        {
            var panel = panels[(start + step * i + panels.Count * 2) % panels.Count];
            var target = PanelTarget(panel) ?? (UiNodeHelpers.IsFocusable(panel.Node) ? panel : null);
            if (target is not null)
            {
                SetFocus(target, UiInputModality.Keyboard);
                return true;
            }
        }
        return false;
    }

    /// <summary>Tracks pressed keys and returns true when a standalone Alt key is released.</summary>
    public bool FollowKey(KeyInputEvent e, bool used)
    {
        ArgumentNullException.ThrowIfNull(e);
        var alt = e.Code is "AltLeft" or "AltRight";
        var alone = alt && _altAlone;
        if (e.Phase == KeyPhase.Up)
        {
            _pressedKeys.Remove(e.Code);
            if (alt) _altAlone = false;
            return alone;
        }
        if (!e.Repeat) _altAlone = alt && !used;
        _pressedKeys.Add(e.Code);
        return false;
    }

    // ---- Internal helpers ----

    private bool AutoScroll(double dt)
    {
        var edge = Tree.Motion.Tokens.Drag.AutoScrollEdge;
        double Speed(double d)
        {
            if (d >= edge) return 0.0;
            var t = 1.0 - Math.Max(0.0, d) / edge;
            return (20.0 + 980.0 * t * t) * dt;
        }
        var x = _pointerX;
        var y = _pointerY;
        for (var i = 0; i < _hoverPath.Count; i++)
        {
            var id = _hoverPath[i];
            var box = Tree.FindLayout(id);
            if (box?.Node.Style?.Overflow != OverflowMode.Scroll) continue;
            var up = Speed(y - box.Y);
            var dy = up > 0.0 ? -up : Speed(box.Y + box.Height - y);
            var left = Speed(x - box.X);
            var dx = left > 0.0 ? -left : Speed(box.X + box.Width - x);
            if (dx == 0.0 && dy == 0.0) continue;
            var before = Tree.ScrollPosition(id);
            Tree.ScrollBy(id, dx, dy);
            var after = Tree.ScrollPosition(id);
            if (after != before) return true;
        }
        return false;
    }

    private void Bind(IHostInput? hostInput)
    {
        if (hostInput is null || ReferenceEquals(hostInput, _host)) return;
        _host = hostInput;
        if (_lastCursor.Length > 0) hostInput.SetCursor(WindowId, _lastCursor);
        _text?.PlaceIme();
    }

    private bool RunsNow(bool duringDrag) => (_drag is not null) == duringDrag;

    private void SetCursor(string cursor)
    {
        if (string.Equals(cursor, _lastCursor, StringComparison.Ordinal)) return;
        _lastCursor = cursor;
        _host?.SetCursor(WindowId, cursor);
    }

    private static string CursorFor(IReadOnlyList<LaidOutUiNode> path)
    {
        for (var i = 0; i < path.Count; i++)
        {
            var node = path[i].Node;
            if (node.States?.Disabled == true) return "default";
            if (!string.IsNullOrEmpty(node.Style?.Cursor)) return node.Style.Cursor;
            if (node.Role == UiRole.Button) return "pointer";
            if (node.TextInput is not null) return "text";
        }
        return "default";
    }

    private LaidOutUiNode? PickWhere(double x, double y, Func<UiNode, bool> predicate)
    {
        var list = Tree.PaintList;
        var floor = Tree.ModalFloor;
        for (var i = list.Count - 1; i >= floor; i--)
        {
            if (!predicate(Tree.NodeAt(i)) || !Tree.ContainsPoint(i, x, y)) continue;
            var entry = list[i];
            if (Reaches(entry, x, y))
            {
                return entry;
            }
        }
        return null;
    }

    private bool Reaches(LaidOutUiNode entry, double x, double y)
    {
        for (var at = entry; at is not null; at = at.Parent)
        {
            if (at.Node.PointerEvents == UiPointerEvents.None || Tree.Motion.Leaving(at.Id)) return false;
            var overflow = at.Node.Style?.Overflow;
            if (!ReferenceEquals(at, entry) && overflow is OverflowMode.Clip or OverflowMode.Scroll)
            {
                if (!UiNodeHelpers.InRoundedBox(at, x, y, 0.0)) return false;
            }
        }
        return true;
    }

    private List<LaidOutUiNode> Hover(double x, double y)
    {
        var path = Chain(Pick(x, y));
        SetHover(path);
        return path;
    }

    private void SetHover(IReadOnlyList<LaidOutUiNode> path)
    {
        var nextIds = new List<string>(path.Count);
        var nextSet = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < path.Count; i++)
        {
            nextIds.Add(path[i].Id);
            nextSet.Add(path[i].Id);
        }
        var prevSet = _hovered;
        var prevPath = _hoverPath;
        var now = _now();

        for (var i = 0; i < prevPath.Count; i++)
        {
            var id = prevPath[i];
            if (nextSet.Contains(id)) continue;
            var node = Tree.FindNode(id);
            node?.OnPointerLeave?.Invoke();
            _intents.Remove(id);
            var submenu = node?.HoverIntent?.SafeTriangle;
            if (submenu is not null && Tree.FindLayout(submenu) is not null && !nextSet.Contains(submenu))
            {
                _safe = ((_lastX, _lastY), submenu);
            }
        }
        for (var i = path.Count - 1; i >= 0; i--)
        {
            var e = path[i];
            if (prevSet.Contains(e.Id)) continue;
            e.Node.OnPointerEnter?.Invoke();
            if (e.Node.HoverIntent is not null && !_safe.HasValue)
            {
                _intents[e.Id] = new IntentRecord(now);
            }
        }
        _hovered = nextSet;
        _hoverPath = nextIds;
        _hoveredId = Pressable(path)?.Id ?? (path.Count > 0 ? path[0].Id : null);
    }

    private void CheckSafe(double x, double y)
    {
        if (_safe is not { } safe) return;
        var rect = Tree.FindLayout(safe.Submenu);
        if (rect is null || !InSafeTriangle((x, y), safe.Apex, rect.Rect))
        {
            ReleaseSafe(_now());
        }
        else
        {
            _safe = ((x, y), safe.Submenu);
        }
    }

    private void ReleaseSafe(double now)
    {
        _safe = null;
        _intents.Clear();
        for (var i = 0; i < _hoverPath.Count; i++)
        {
            _intents[_hoverPath[i]] = new IntentRecord(now);
        }
    }

    private static LaidOutUiNode? Pressable(IReadOnlyList<LaidOutUiNode> path)
    {
        for (var i = 0; i < path.Count; i++)
        {
            var e = path[i];
            if (e.Node.States?.Disabled == true) return null;
            if (UiNodeHelpers.IsInteractive(e.Node)) return e;
        }
        return null;
    }

    // ---- Tooltips ----

    private void HideTooltip(TooltipHideMode mode)
    {
        if (_tooltipShown is not null) _tooltipClosedAt = _now();
        _tooltipShown = null;
        if (mode == TooltipHideMode.Close || _tooltipCandidate is null) return;
        if (mode == TooltipHideMode.Suppress) _tooltipSuppressed = _tooltipCandidate;
        _tooltipCandidate = null;
    }

    private string? TooltipOn(IReadOnlyList<LaidOutUiNode> path)
    {
        for (var i = 0; i < path.Count; i++)
        {
            if (path[i].Node.Tooltip is not null)
            {
                return UiNodeHelpers.ShowsTooltip(path[i].Node) ? path[i].Id : null;
            }
        }
        return path.Count > 0 && Tree.CutText(path[0]) is not null ? path[0].Id : null;
    }

    private void SetTooltipCandidate(string? hit)
    {
        if (!string.Equals(hit, _tooltipSuppressed, StringComparison.Ordinal))
        {
            _tooltipSuppressed = null;
        }
        var id = string.Equals(hit, _tooltipSuppressed, StringComparison.Ordinal) ? null : hit;
        if (string.Equals(id, _tooltipCandidate, StringComparison.Ordinal)) return;
        HideTooltip(TooltipHideMode.Close);
        _tooltipCandidate = id;
        _tooltipSince = _now();
    }

    // ---- Pointer ----

    private UiPointerEvent MakePointerEvent(
        LaidOutUiNode entry,
        string targetId,
        PointerInputEvent e,
        int clickCount,
        Action stop) => new(
        nodeId: entry.Id,
        targetId: targetId,
        pressedId: _press?.Id,
        x: e.X,
        y: e.Y,
        button: e.Button,
        modifiers: e.Modifiers,
        clickCount: clickCount,
        stop: stop,
        capture: pointerLock => Capture(entry.Id, pointerLock));

    private bool Bubble(
        IReadOnlyList<LaidOutUiNode> path,
        Func<UiNode, Action<UiPointerEvent>?> selector,
        PointerInputEvent e,
        int clickCount)
    {
        var stopped = false;
        var ran = false;
        var targetId = path.Count > 0 ? path[0].Id : string.Empty;
        void Stop() => stopped = true;
        for (var i = 0; i < path.Count; i++)
        {
            var entry = path[i];
            var handler = selector(entry.Node);
            if (handler is null) continue;
            ran = true;
            handler(MakePointerEvent(entry, targetId, e, clickCount, Stop));
            if (stopped) break;
        }
        return ran;
    }

    private void Capture(string id, bool pointerLock)
    {
        _capturedId = id;
        _capturedNode = Tree.FindNode(id);
        if (pointerLock && !_locked)
        {
            _locked = true;
            _host?.SetPointerLock(WindowId, true);
        }
    }

    private void FollowCapture()
    {
        if (_capturedId is null) return;
        var node = Tree.FindNode(_capturedId);
        if (node is not null) _capturedNode = node;
        else CancelGesture();
    }

    private void Release()
    {
        _capturedId = null;
        _capturedNode = null;
        _activeId = null;
        _press = null;
        if (_locked)
        {
            _locked = false;
            _host?.SetPointerLock(WindowId, false);
        }
    }

    private static int ButtonBit(int button) => button switch
    {
        0 => 1,
        1 => 4,
        2 => 2,
        _ => 0,
    };

    private bool HandlePointer(PointerInputEvent e)
    {
        if (e.Phase == PointerPhase.Down) _altAlone = false;
        if (e.X != _pointerX || e.Y != _pointerY) _lastMoveAt = _now();
        _lastX = _pointerX;
        _lastY = _pointerY;
        _pointerX = e.X;
        _pointerY = e.Y;

        if (e.Phase == PointerPhase.Cancel) return CancelPointer();
        if (_scrollbarDrag is { } scrollbar)
        {
            if (e.Phase == PointerPhase.Move && e.Buttons != 0) scrollbar(e.X, e.Y);
            else _scrollbarDrag = null;
            return true;
        }
        if (_drag is not null) return DragPointer(e);
        if (_capturedId is not null)
        {
            var held = _press is not null ? ButtonBit(_press.Button) : 0;
            var again = e.Phase == PointerPhase.Down && (e.Button == _press?.Button || (e.Buttons & held) == 0);
            if ((e.Phase == PointerPhase.Move && e.Buttons == 0) || again)
            {
                LetGo();
            }
            else
            {
                return CapturedPointer(e);
            }
        }

        if (e.Phase == PointerPhase.Down) return Down(e);
        CheckSafe(e.X, e.Y);
        var path = Hover(e.X, e.Y);
        SetCursor(CursorFor(path));
        if (e.Phase == PointerPhase.Move)
        {
            SetTooltipCandidate(e.Buttons == 0 ? TooltipOn(path) : null);
            Bubble(path, static n => n.OnPointerMove, e, 0);
        }
        return path.Count > 0;
    }

    private bool CancelPointer()
    {
        var used = HoldsPointer || _hovered.Count > 0;
        _scrollbarDrag = null;
        if (_drag is not null) EndDrag();
        EndCapture();
        SetHover([]);
        _safe = null;
        _intents.Clear();
        SetTooltipCandidate(null);
        SetCursor("default");
        _pointerX = double.NaN;
        _pointerY = double.NaN;
        return used;
    }

    private bool Down(PointerInputEvent e)
    {
        _modality = UiInputModality.Pointer;
        var path = Hover(e.X, e.Y);
        SetTooltipCandidate(TooltipOn(path));
        HideTooltip(TooltipHideMode.Suppress);
        if (e.Button == 0)
        {
            _scrollbarDrag = Tree.PressScrollbar(e.X, e.Y);
            if (_scrollbarDrag is not null) return true;
        }
        // A press in the window closes every overlay; one in a modal dialog, those the dialog opened.
        var root = path.Count > 0 ? path[^1] : null;
        var overlays = Overlays();
        if (root?.Node.Portal?.Modal == true) overlays.RemoveAll(o => o.Node.Portal!.Modal || o.TreeOrder < root.TreeOrder);
        else if (root is not null && root.Layer != UiLayer.Base) overlays.Clear();
        if (overlays.Count > 0)
        {
            for (var i = overlays.Count - 1; i >= 0; i--)
            {
                overlays[i].Node.Portal?.OnDismiss?.Invoke(UiDismissReason.Outside);
            }
            if (e.Button != 2) return true;
        }
        var pressed = Pressable(path);
        if (e.Button != 0 && pressed?.Node.PrimaryButtonOnly == true)
        {
            pressed = PickWhere(e.X, e.Y, static n => !n.PrimaryButtonOnly && UiNodeHelpers.IsInteractive(n));
            path = Chain(pressed);
        }
        var now = _now();
        var clickCount = _lastClick is { } last
            && last.Button == e.Button
            && now - last.At <= ClickIntervalMs
            && double.Hypot(e.X - last.X, e.Y - last.Y) <= ClickDistancePx
            ? last.Count + 1
            : 1;
        _lastClick = (e.X, e.Y, now, e.Button, clickCount);

        var focusable = path.Find(static n => UiNodeHelpers.IsFocusable(n.Node));
        if (focusable is not null)
        {
            var selectAll = !string.Equals(focusable.Id, _focusedId, StringComparison.Ordinal)
                && focusable.Node.TextInput?.SelectOnFocus == true;
            SetFocus(focusable, UiInputModality.Pointer);
            if (!selectAll)
            {
                _text?.Press(e.X, e.Y, (e.Modifiers & InputModifier.Shift) != 0, clickCount);
            }
        }
        else
        {
            var panel = path.Find(static n => n.Node.Panel is not null);
            SetFocus(panel is not null ? PanelTarget(panel) : null, UiInputModality.Pointer);
        }

        if (pressed is not null)
        {
            var dragSource = path.Find(static n => n.Node.Drag is not null)?.Id;
            _press = new PressState(
                pressed.Id,
                path.Count > 0 ? path[0].Id : pressed.Id,
                e.X,
                e.Y,
                e.Button,
                clickCount,
                dragSource);
            _activeId = pressed.Id;
            Capture(pressed.Id, pointerLock: false);
        }
        else
        {
            _press = null;
        }
        Bubble(path, static n => n.OnPointerDown, e, clickCount);
        return path.Count > 0;
    }

    private bool CapturedPointer(PointerInputEvent e)
    {
        var press = _press;
        var capId = _capturedId!;
        var captured = Tree.FindLayout(capId);
        if (e.Phase == PointerPhase.Move)
        {
            SetTooltipCandidate(null);
            var dx = _locked && e.Dx.HasValue ? e.Dx.Value : e.X - _lastX;
            var dy = _locked && e.Dy.HasValue ? e.Dy.Value : e.Y - _lastY;
            if (press is not null && !press.Moved)
            {
                var threshold = Tree.Motion.Tokens.Drag.Threshold;
                if (double.Hypot(e.X - press.StartX, e.Y - press.StartY) > threshold)
                {
                    press.Moved = true;
                    HideTooltip(TooltipHideMode.Suppress);
                    if (press.DragSource is not null && press.Button == 0 && !_locked)
                    {
                        return StartDrag(press.DragSource, e);
                    }
                }
            }
            if (captured is not null)
            {
                SetCursor(CursorFor(Chain(captured)));
                if (press is not null
                    && string.Equals(press.Id, capId, StringComparison.Ordinal)
                    && _text is not null
                    && string.Equals(_text.Id, capId, StringComparison.Ordinal))
                {
                    _text.Press(e.X, e.Y, extend: true, clickCount: 1);
                }
                var held = e with { Button = press?.Button ?? 0 };
                var ev = MakePointerEvent(captured, capId, held, press?.ClickCount ?? 0, static () => { });
                captured.Node.OnPointerMove?.Invoke(ev);
                captured.Node.OnDrag?.Invoke(new UiDragEvent(ev, dx, dy, press?.StartX ?? e.X, press?.StartY ?? e.Y));
            }
            return true;
        }
        if (e.Phase == PointerPhase.Down)
        {
            captured?.Node.OnCapturePress?.Invoke(MakePointerEvent(captured, capId, e, 0, static () => { }));
            return true;
        }
        // Only the button that started the capture ends it; another button's release is swallowed.
        if (press is not null && e.Button != press.Button && (e.Buttons & ButtonBit(press.Button)) != 0) return true;
        Release();
        captured?.Node.OnPointerUp?.Invoke(MakePointerEvent(captured, capId, e, 0, static () => { }));
        var path = Hover(e.X, e.Y);
        SetCursor(CursorFor(path));
        if (press is not null && !press.Moved && path.Exists(n => string.Equals(n.Id, press.Id, StringComparison.Ordinal)))
        {
            var entry = Tree.FindLayout(press.Id);
            if (entry is not null)
            {
                var ev = MakePointerEvent(entry, press.TargetId, e, press.ClickCount, static () => { });
                if (e.Button == 2)
                {
                    var at = entry;
                    while (at is not null && at.Node.OnRightClick is null) at = at.Parent;
                    at?.Node.OnRightClick?.Invoke(ev);
                }
                else if (e.Button == 0)
                {
                    entry.Node.OnClick?.Invoke(ev);
                }
            }
        }
        return true;
    }

    // ---- Drag and drop ----

    private bool StartDrag(string sourceId, PointerInputEvent e)
    {
        var spec = Tree.FindNode(sourceId)?.Drag;
        if (spec is null) return true;
        var payload = spec.Payload();
        Release();
        _drag = new DragRecord(payload, sourceId, () => spec.Preview?.Invoke() ?? DragPreview(payload));
        HideTooltip(TooltipHideMode.Suppress);
        DragOver(e.X, e.Y);
        return true;
    }

    private void DragOver(double x, double y)
    {
        var drag = _drag!;
        var path = Hover(x, y);
        string? target = null;
        UiDropEffect? effect = null;
        JsonNode? feedback = null;
        var hidePreview = false;
        for (var i = 0; i < path.Count; i++)
        {
            var answer = path[i].Node.Drop?.Accept(drag.Payload, (x, y));
            if (answer is null) continue;
            target = path[i].Id;
            effect = answer.Effect;
            feedback = answer.Feedback;
            hidePreview = answer.HidePreview;
            break;
        }
        var changed = !string.Equals(target, drag.TargetId, StringComparison.Ordinal)
            || effect != drag.Effect
            || !JsonUtil.DeepEquals(feedback, drag.Feedback);
        drag.TargetId = target;
        drag.Effect = effect;
        drag.Feedback = feedback;
        drag.HidePreview = hidePreview;
        if (changed) Tree.Invalidate();
        Tree.SetDragPreview(hidePreview ? null : drag.Preview(), (x, y));
        SetCursor(target is null ? "not-allowed" : "default");
    }

    private bool DragPointer(PointerInputEvent e)
    {
        var drag = _drag!;
        if (e.Phase == PointerPhase.Move && e.Buttons != 0)
        {
            DragOver(e.X, e.Y);
            return true;
        }
        if (e.Phase == PointerPhase.Up || (e.Phase == PointerPhase.Move && e.Buttons == 0))
        {
            var node = drag.TargetId is null ? null : Tree.FindNode(drag.TargetId);
            var effect = drag.Effect;
            var payload = drag.Payload;
            EndDrag();
            if (node?.Drop is not null && effect.HasValue)
            {
                node.Drop.OnDrop(payload, (e.X, e.Y), effect.Value);
            }
        }
        return true;
    }

    private void EndDrag()
    {
        _drag = null;
        Tree.SetDragPreview(null);
        Tree.Invalidate();
        var path = Hover(_pointerX, _pointerY);
        SetCursor(CursorFor(path));
    }

    private bool DropFiles(double x, double y, IReadOnlyList<string> paths)
    {
        var first = paths.Count > 0 ? paths[0] : string.Empty;
        var slash = first.LastIndexOfAny(['/', '\\']);
        var name = slash >= 0 ? first[(slash + 1)..] : first;
        var label = paths.Count > 1
            ? string.Create(CultureInfo.InvariantCulture, $"{name} +{paths.Count - 1}")
            : name;
        var data = new JsonObject { ["paths"] = JsonUtil.StringArray(paths) };
        var payload = new UiDragPayload("files", data, label);
        foreach (var e in Chain(Pick(x, y)))
        {
            var answer = e.Node.Drop?.Accept(payload, (x, y));
            if (answer is null) continue;
            e.Node.Drop!.OnDrop(payload, (x, y), answer.Effect);
            return true;
        }
        return false;
    }

    // ---- Window focus & overlays ----

    private void BlurWindow()
    {
        var overlays = Overlays();
        for (var i = overlays.Count - 1; i >= 0; i--)
        {
            overlays[i].Node.Portal?.OnDismiss?.Invoke(UiDismissReason.Blur);
        }
        if (_drag is not null) EndDrag();
        _scrollbarDrag = null;
        LetGo();
    }

    private void EndCapture()
    {
        var captured = _capturedId is null ? null : Tree.FindLayout(_capturedId);
        var press = _press;
        Release();
        captured?.Node.OnPointerUp?.Invoke(new UiPointerEvent(
            nodeId: captured.Id,
            targetId: press?.TargetId ?? captured.Id,
            pressedId: press?.Id,
            x: _pointerX,
            y: _pointerY,
            button: press?.Button ?? 0,
            modifiers: InputModifier.None,
            clickCount: 0,
            stop: static () => { },
            capture: static _ => { }));
    }

    private void LetGo()
    {
        EndCapture();
        _pressedKeys.Clear();
        HideTooltip(TooltipHideMode.Dismiss);
        _tooltipCandidate = null;
        _safe = null;
        _intents.Clear();
        _text?.CancelIme();
    }

    private List<LaidOutUiNode> Overlays()
    {
        var result = new List<LaidOutUiNode>();
        for (var i = 0; i < Tree.PaintList.Count; i++)
        {
            if (Tree.NodeAt(i).Portal?.OnDismiss is null) continue;
            var e = Tree.PaintList[i];
            if (e.Parent is null
                && e.Layer == UiLayer.Overlay
                && !Tree.Motion.Leaving(e.Id))
            {
                result.Add(e);
            }
        }
        return result;
    }

    // ---- Focus & roving navigation ----

    private string? GetOpener(string portalId)
    {
        for (var i = 0; i < _openers.Count; i++)
        {
            if (string.Equals(_openers[i].Portal, portalId, StringComparison.Ordinal))
            {
                return _openers[i].Opener;
            }
        }
        return null;
    }

    private void RecordOpenerIfAbsent(string portalId, string openerId)
    {
        if (GetOpener(portalId) is null)
        {
            _openers.Add((portalId, openerId));
        }
    }

    private void RemoveOpener(string portalId)
    {
        for (var i = _openers.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_openers[i].Portal, portalId, StringComparison.Ordinal))
            {
                _openers.RemoveAt(i);
            }
        }
    }

    private string? PanelOf(LaidOutUiNode entry)
    {
        for (var at = entry; at is not null; at = at.Parent)
        {
            if (at.Node.Panel is not null) return at.Node.Panel;
        }
        var root = RootOf(entry);
        if (root.Layer == UiLayer.Base) return null;
        var opener = GetOpener(root.Id);
        // A removed opener's id can reappear in a newer layout above this portal.
        if (opener is not null && Tree.FindLayout(opener) is { } from && from.TreeOrder < root.TreeOrder)
        {
            return PanelOf(from);
        }
        for (var id = root.Id; ;)
        {
            var slash = id.LastIndexOf('/');
            if (slash < 0) break;
            id = id[..slash];
            if (Tree.FindLayout(id) is { } owner)
            {
                return PanelOf(owner);
            }
        }
        return null;
    }

    private LaidOutUiNode? PanelTarget(LaidOutUiNode panel)
    {
        var id = panel.Node.Panel!;
        if (_panelFocus.TryGetValue(id, out var remembered)
            && Tree.FindLayout(remembered) is { } last
            && UiNodeHelpers.IsFocusable(last.Node))
        {
            return last;
        }
        for (var i = 0; i < Tree.PaintList.Count; i++)
        {
            var e = Tree.PaintList[i];
            if (e.Node.DefaultFocus && UiNodeHelpers.IsFocusable(e.Node) && IsDescendantOrSelf(e, panel))
            {
                return e;
            }
        }
        var stops = TabStops(panel);
        return stops.Count > 0 ? stops[0] : null;
    }

    private void SetFocus(LaidOutUiNode? next, UiInputModality modality)
    {
        _modality = modality;
        _focusedAt = Interlocked.Increment(ref s_focusMoves);
        var nextId = next?.Id;
        if (string.Equals(nextId, _focusedId, StringComparison.Ordinal)) return;
        var from = _focusedId;
        var prev = from is null ? null : Tree.FindLayout(from);
        Leave();
        if (next is not null)
        {
            var root = RootOf(next);
            // Returning from a submenu must never make it the opener of its own parent.
            if (root.Layer != UiLayer.Base && from is not null && (prev is null || prev.TreeOrder < root.TreeOrder))
            {
                RecordOpenerIfAbsent(root.Id, from);
            }
            var panel = PanelOf(next);
            if (panel is not null && root.Layer == UiLayer.Base)
            {
                _panelFocus[panel] = next.Id;
            }
            var composite = CompositeOf(next);
            if (composite is not null)
            {
                _roving[composite.Id] = next.Id;
            }
        }
        _focusedId = nextId;
        if (next is not null) EnterText(next);
        next?.Node.OnFocus?.Invoke();
        if (next is not null && modality == UiInputModality.Keyboard)
        {
            var tip = Chain(next).Find(static e => e.Node.Tooltip is not null);
            SetTooltipCandidate(tip is not null && UiNodeHelpers.ShowsTooltip(tip.Node) ? tip.Id : null);
        }
        _text?.PlaceIme();
    }

    private void EnterText(LaidOutUiNode focused)
    {
        if (focused.Node.TextInput is null) return;
        _text = new UiTextSession(Tree, focused, _textHost, _modality == UiInputModality.Keyboard);
    }

    private void LeaveText()
    {
        // Forgotten first: what the edit commits may move the focus or end the text itself.
        var text = _text;
        _text = null;
        text?.End();
    }

    private void Leave()
    {
        while (_focusedId is not null)
        {
            var id = _focusedId;
            LeaveText();
            _focusedId = null;
            Tree.FindNode(id)?.OnBlur?.Invoke();
        }
    }

    private void AfterLayout()
    {
        bool Closing(string portal) => Tree.FindLayout(portal) is null || Tree.Motion.Leaving(portal);

        var snapshot = _openers.ToArray();
        for (var i = snapshot.Length - 1; i >= 0; i--)
        {
            var (portal, opener) = snapshot[i];
            if (!Closing(portal)) continue;
            RemoveOpener(portal);
            var cur = _focusedId is null ? null : Tree.FindLayout(_focusedId);
            var back = Tree.FindLayout(opener) ?? StandIn(Tree, opener);
            var passed = new HashSet<string>(StringComparer.Ordinal);
            while (back is not null)
            {
                var root = RootOf(back);
                if (root.Layer == UiLayer.Base || !Closing(root.Id)) break;
                if (!passed.Add(root.Id)) break;
                var next = GetOpener(root.Id);
                back = next is null ? null : Tree.FindLayout(next);
            }
            if (back is not null && (cur is null || string.Equals(RootOf(cur).Id, portal, StringComparison.Ordinal)))
            {
                SetFocus(back, _modality);
            }
        }

        var focused = _focusedId is null ? null : Tree.FindLayout(_focusedId);
        if (focused is null) Leave();
        else if (focused.Node.TextInput is null) LeaveText();
        else if (_text is not null) _text.Follow(focused);
        else EnterText(focused);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Tree.PaintList.Count; i++)
        {
            if (!Tree.NodeAt(i).AutoFocus) continue;
            var e = Tree.PaintList[i];
            seen.Add(e.Id);
            if (!_autoFocusSeen.Contains(e.Id))
            {
                SetFocus(e, _modality);
            }
        }
        _autoFocusSeen = seen;

        if (_pendingIndex is { } pending && Tree.FindLayout(pending.List) is { } list) FocusPending(list);

        if (_capturedId is null && _drag is null && _hovered.Count > 0)
        {
            Hover(_pointerX, _pointerY);
        }
    }

    private static CompositeAxis? AxisOf(UiRole? role) => role switch
    {
        UiRole.List or UiRole.Tree or UiRole.Menu => CompositeAxis.Vertical,
        UiRole.TabList or UiRole.Toolbar => CompositeAxis.Horizontal,
        UiRole.RadioGroup => CompositeAxis.Both,
        UiRole.Grid => CompositeAxis.Grid,
        _ => null,
    };

    private static bool Wraps(UiRole? role) =>
        role is UiRole.Menu or UiRole.TabList or UiRole.Toolbar or UiRole.RadioGroup;

    private static bool SupportsTypeAhead(UiRole? role) =>
        role is UiRole.List or UiRole.Tree or UiRole.Grid or UiRole.Menu;

    private static bool IsItemRole(UiRole? role) => role is
        UiRole.ListItem or
        UiRole.TreeItem or
        UiRole.GridCell or
        UiRole.MenuItem or
        UiRole.Tab or
        UiRole.Button or
        UiRole.Radio or
        UiRole.Checkbox;

    private static bool ActivatesOnEnterOrSpace(UiRole? role) => role is
        UiRole.Button or
        UiRole.MenuItem or
        UiRole.Tab or
        UiRole.Checkbox or
        UiRole.Radio or
        UiRole.Switch;

    private static LaidOutUiNode? CompositeOf(LaidOutUiNode entry)
    {
        for (var at = entry.Parent; at is not null; at = at.Parent)
        {
            if (AxisOf(at.Node.Role).HasValue) return at;
        }
        return null;
    }

    private List<LaidOutUiNode> Items(LaidOutUiNode composite)
    {
        var result = new List<LaidOutUiNode>();
        for (var i = 0; i < Tree.PaintList.Count; i++)
        {
            var e = Tree.PaintList[i];
            if (ReferenceEquals(e, composite)) continue;
            if (!ReferenceEquals(CompositeOf(e), composite)) continue;
            if (UiNodeHelpers.IsFocusable(e.Node)
                || (e.Node.States?.Disabled == true && IsItemRole(e.Node.Role)))
            {
                result.Add(e);
            }
        }
        return result;
    }

    private static LaidOutUiNode ScopeOf(LaidOutUiNode entry)
    {
        for (var at = entry; at is not null; at = at.Parent)
        {
            if (at.Node.Panel is not null || at.Parent is null) return at;
        }
        return entry;
    }

    private List<LaidOutUiNode> TabStops(LaidOutUiNode scope)
    {
        // One pass: in-scope slots in paint order, plus every composite's focusable items (in any scope).
        var slots = new List<(LaidOutUiNode Entry, LaidOutUiNode? Composite)>();
        var members = new Dictionary<LaidOutUiNode, List<LaidOutUiNode>>(ReferenceEqualityComparer.Instance);
        var taken = new HashSet<LaidOutUiNode>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < Tree.PaintList.Count; i++)
        {
            var e = Tree.PaintList[i];
            if (!UiNodeHelpers.IsFocusable(e.Node)) continue;
            var composite = CompositeOf(e);
            if (composite is not null)
            {
                if (!members.TryGetValue(composite, out var list)) members[composite] = list = [];
                list.Add(e);
            }
            if (!ReferenceEquals(ScopeOf(e), scope) || (composite is not null && !taken.Add(composite))) continue;
            slots.Add((e, composite));
        }
        var stops = new List<LaidOutUiNode>(slots.Count);
        foreach (var (e, composite) in slots)
        {
            if (composite is null)
            {
                stops.Add(e);
                continue;
            }
            var items = members[composite];
            _roving.TryGetValue(composite.Id, out var remembered);
            var stop = (remembered is not null ? items.Find(x => string.Equals(x.Id, remembered, StringComparison.Ordinal)) : null)
                ?? items.Find(static x => x.Node.States?.Selected == true)
                ?? items[0];
            stops.Add(stop);
        }
        return stops;
    }

    private bool Tab(bool back)
    {
        var focused = _focusedId is null ? null : Tree.FindLayout(_focusedId);
        LaidOutUiNode? modal = null;
        for (var i = Tree.PaintList.Count - 1; i >= 0; i--)
        {
            var e = Tree.PaintList[i];
            if (e.Parent is null && e.Node.Portal?.Modal == true)
            {
                modal = e;
                break;
            }
        }
        var scope = focused is not null
            ? ScopeOf(focused)
            : modal ?? (Tree.PaintList.Count > 0 ? Tree.PaintList[0] : null);
        if (scope is null) return false;
        var stops = TabStops(scope);
        if (stops.Count == 0) return false;
        var at = focused is not null ? stops.FindIndex(s => string.Equals(s.Id, focused.Id, StringComparison.Ordinal)) : -1;
        if (at == -1 && focused is not null)
        {
            var composite = CompositeOf(focused);
            if (composite is not null)
            {
                at = stops.FindIndex(s => ReferenceEquals(CompositeOf(s), composite));
            }
        }
        var next = at == -1 ? (back ? stops.Count - 1 : 0) : at + (back ? -1 : 1);
        if (next < 0 || next >= stops.Count)
        {
            var portal = scope.Node.Portal;
            if (scope.Parent is null && scope.Layer == UiLayer.Overlay && portal is { Modal: false, OnDismiss: not null })
            {
                portal.OnDismiss(UiDismissReason.Tab);
                return true;
            }
            next = (next + stops.Count) % stops.Count;
        }
        var stop = stops[next];
        SetFocus(stop, UiInputModality.Keyboard);
        Tree.ScrollIntoView(stop.Id, UiScrollAlign.Nearest);
        return true;
    }

    private bool Rove(LaidOutUiNode focused, string key, InputModifier modifiers)
    {
        var composite = AxisOf(focused.Node.Role).HasValue ? focused : CompositeOf(focused);
        if (composite is null) return false;
        // Ctrl moves the focus of a list alone, but not out of a text being typed.
        if ((modifiers & InputModifier.Control) != 0 && (focused.Node.TextInput is not null || composite.Node.Virtual?.OnMove is null)) return false;
        var axis = AxisOf(composite.Node.Role)!.Value;
        var items = Items(composite);
        if (items.Count == 0) return false;
        if (composite.Node.Virtual is { } virt)
        {
            if (UiTree.GeometryOf(virt, composite).Step(key, FocusedIndex(composite, focused)) is not { } to) return false;
            MoveTo(composite, to, modifiers);
            return true;
        }

        var at = items.IndexOf(focused);
        var forward = (key == "ArrowDown" && axis != CompositeAxis.Horizontal)
            || (key == "ArrowRight" && axis is CompositeAxis.Horizontal or CompositeAxis.Both or CompositeAxis.Grid);
        var backward = (key == "ArrowUp" && axis != CompositeAxis.Horizontal)
            || (key == "ArrowLeft" && axis is CompositeAxis.Horizontal or CompositeAxis.Both or CompositeAxis.Grid);
        var pageRows = Math.Max(1, (int)Math.Floor(composite.Height / Math.Max(1.0, focused.Height)) - 1);

        int? next = null;
        if (key == "Home") next = 0;
        else if (key == "End") next = items.Count - 1;
        else if (key == "PageDown" && axis == CompositeAxis.Vertical) next = Math.Min(items.Count - 1, at + pageRows);
        else if (key == "PageUp" && axis == CompositeAxis.Vertical) next = Math.Max(0, at - pageRows);
        else if (axis == CompositeAxis.Grid && key is "ArrowDown" or "ArrowUp")
        {
            var down = key == "ArrowDown";
            var cx = focused.X + focused.Width * 0.5;
            var rows = items.FindAll(i => down ? i.Y > focused.Y : i.Y < focused.Y);
            if (rows.Count == 0) return true;
            var rowY = down ? rows.Min(static i => i.Y) : rows.Max(static i => i.Y);
            LaidOutUiNode? best = null;
            var bestDist = double.PositiveInfinity;
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Y != rowY) continue;
                var d = Math.Abs(rows[i].X + rows[i].Width * 0.5 - cx);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = rows[i];
                }
            }
            next = best is null ? null : items.IndexOf(best);
        }
        else if (forward || backward)
        {
            var raw = (at == -1 ? (forward ? -1 : items.Count) : at) + (forward ? 1 : -1);
            next = Wraps(composite.Node.Role)
                ? (raw + items.Count) % items.Count
                : Math.Clamp(raw, 0, items.Count - 1);
        }
        if (!next.HasValue) return false;
        var chosen = items[next.Value];
        SetFocus(chosen, UiInputModality.Keyboard);
        Tree.ScrollIntoView(chosen.Id, UiScrollAlign.Nearest);
        return true;
    }

    private bool TypeAhead(LaidOutUiNode focused, string key)
    {
        var composite = focused.Node.Virtual is not null ? focused : CompositeOf(focused);
        if (composite is null || !SupportsTypeAhead(composite.Node.Role)) return false;
        var virt = composite.Node.Virtual;
        if (virt is { Label: null }) return false;
        var now = _now();
        if (now - _typedAt > Tree.Motion.Tokens.Delay.KeyBurst) _typed = string.Empty;
        _typedAt = now;
        _typed += key.ToLowerInvariant();
        var items = virt is null ? Items(composite) : [];
        var count = virt?.Count ?? items.Count;
        if (count == 0) return true;
        var first = _typed[0];
        var repeat = true;
        for (var i = 1; i < _typed.Length; i++)
        {
            if (_typed[i] != first)
            {
                repeat = false;
                break;
            }
        }
        var prefix = repeat ? first.ToString() : _typed;
        var at = virt is null ? items.IndexOf(focused) : FocusedIndex(composite, focused) ?? -1;
        var from = repeat ? at + 1 : Math.Max(at, 0);
        for (var i = 0; i < count; i++)
        {
            var index = (from + i) % count;
            var name = virt is null ? NameOf(items[index]) : virt.Label!(index);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (virt is not null)
            {
                MoveTo(composite, index, InputModifier.None);
                return true;
            }
            var item = items[index];
            if (!ReferenceEquals(item, focused)) SetFocus(item, UiInputModality.Keyboard);
            Tree.ScrollIntoView(item.Id, UiScrollAlign.Nearest);
            return true;
        }
        return true;
    }

    private string NameOf(LaidOutUiNode entry)
    {
        if (entry.Node.Name is not null) return entry.Node.Name;
        if (entry.Node.Text is not null) return entry.Node.Text.PlainText;
        var prefix = entry.Id + "/";
        for (var i = 0; i < Tree.PaintList.Count; i++)
        {
            var e = Tree.PaintList[i];
            if (e.Id.StartsWith(prefix, StringComparison.Ordinal) && e.Node.Text is { } t && t.PlainText.Length > 0)
            {
                return t.PlainText;
            }
        }
        return string.Empty;
    }

    // ---- Keyboard dispatch ----

    private bool HandleKey(KeyInputEvent pressed)
    {
        var e = pressed;
        var altAlone = FollowKey(e, used: false);
        if (e.Phase == KeyPhase.Up)
        {
            if (!altAlone) return false;
            e = e with { Phase = KeyPhase.Down, Key = "Alt", Code = string.Empty, Modifiers = InputModifier.None, Repeat = false };
        }
        HideTooltip(TooltipHideMode.Dismiss);
        var chord = FormatChord(e.Key, e.Code, e.Modifiers);

        if (e.Key == "Escape" && CancelGesture()) return true;
        var overlays = Overlays();
        if (e.Key == "Escape" && overlays.Count > 0 && !(_text?.State.ImeComposing ?? false))
        {
            // The overlay takes its field with it, and Escape commits nothing.
            if (_text is not null && Tree.FindLayout(_text.Id) is { } edited && string.Equals(RootOf(edited).Id, overlays[^1].Id, StringComparison.Ordinal))
                _text.CancelEdit();
            overlays[^1].Node.Portal?.OnDismiss?.Invoke(UiDismissReason.Escape);
            return true;
        }
        if (_text?.State.ImeComposing == true) return true;

        var focused = _focusedId is null ? null : Tree.FindLayout(_focusedId);
        if (_text is not null)
        {
            var typed = _text.Key(e);
            if (typed == UiTextKeyResult.Leave)
            {
                SetFocus(null, _modality);
                return true;
            }
            if (typed == UiTextKeyResult.Handled) return true;
        }

        var stopped = false;
        void Stop() => stopped = true;
        UiKeyEvent MakeKeyEvent(string nodeId) => new(nodeId, e.Key, e.Code, e.Modifiers, e.Repeat, chord, Stop);

        foreach (var entry in Chain(focused))
        {
            entry.Node.OnKeyDown?.Invoke(MakeKeyEvent(entry.Id));
            if (stopped) return true;
        }

        if (Navigate(focused, e, chord)) return true;
        if (overlays.Count > 0) return true;
        var at = focused?.Id ?? string.Empty;
        var panel = focused is null ? null : PanelOf(focused);
        if (panel is not null && KeyRouting.Panel?.Invoke(chord, panel, MakeKeyEvent(at)) == true) return true;
        if (KeyRouting.Global?.Invoke(chord, MakeKeyEvent(at)) == true) return true;
        return false;
    }

    private bool Navigate(LaidOutUiNode? focused, KeyInputEvent e, string chord)
    {
        if (chord is "Tab" or "Shift+Tab") return Tab(back: chord != "Tab");
        if (focused is null) return false;
        if (chord is "Shift+F10" or "ContextMenu")
        {
            var at = focused;
            while (at is not null && at.Node.OnRightClick is null) at = at.Parent;
            if (at is null) return false;
            at.Node.OnRightClick!.Invoke(new UiPointerEvent(
                nodeId: at.Id,
                targetId: focused.Id,
                pressedId: null,
                x: focused.X,
                y: focused.Y + focused.Height,
                button: 2,
                modifiers: e.Modifiers,
                clickCount: 1,
                stop: static () => { },
                capture: static _ => { },
                keyboard: true));
            return true;
        }
        var plainKey = (e.Modifiers & (InputModifier.Control | InputModifier.Alt | InputModifier.Meta)) == 0;
        if ((e.Modifiers & (InputModifier.Alt | InputModifier.Meta)) == 0
            && (e.Key.StartsWith("Arrow", StringComparison.Ordinal) || e.Key is "Home" or "End" or "PageUp" or "PageDown")
            && Rove(focused, e.Key, e.Modifiers))
        {
            return true;
        }
        if (e.Modifiers == InputModifier.None
            && e.Key is "Enter" or " "
            && ActivatesOnEnterOrSpace(focused.Node.Role))
        {
            focused.Node.OnClick?.Invoke(new UiPointerEvent(
                nodeId: focused.Id,
                targetId: focused.Id,
                pressedId: null,
                x: focused.X + focused.Width * 0.5,
                y: focused.Y + focused.Height * 0.5,
                button: 0,
                modifiers: e.Modifiers,
                clickCount: 1,
                stop: static () => { },
                capture: static _ => { },
                keyboard: true));
            return true;
        }
        if (plainKey && e.Key.Length == 1 && e.Key != " ")
        {
            return TypeAhead(focused, e.Key);
        }
        return false;
    }

    private static List<LaidOutUiNode> Chain(LaidOutUiNode? entry)
    {
        var result = new List<LaidOutUiNode>();
        for (var at = entry; at is not null; at = at.Parent)
        {
            result.Add(at);
        }
        return result;
    }

    private static LaidOutUiNode RootOf(LaidOutUiNode entry)
    {
        var at = entry;
        while (at.Parent is not null) at = at.Parent;
        return at;
    }

    private static bool IsDescendantOrSelf(LaidOutUiNode node, LaidOutUiNode ancestor)
    {
        for (var at = node; at is not null; at = at.Parent)
        {
            if (ReferenceEquals(at, ancestor)) return true;
        }
        return false;
    }

    private static LaidOutUiNode? StandIn(UiTree tree, string id)
    {
        for (var cut = id.LastIndexOf('/'); cut > 0; cut = id.LastIndexOf('/', cut - 1))
        {
            var parent = id[..cut];
            if (tree.FindLayout(parent) is null) continue;
            var prefix = parent + "/";
            for (var i = 0; i < tree.PaintList.Count; i++)
            {
                var e = tree.PaintList[i];
                if (e.Id.StartsWith(prefix, StringComparison.Ordinal) && UiNodeHelpers.IsFocusable(e.Node))
                {
                    return e;
                }
            }
        }
        return null;
    }
}
