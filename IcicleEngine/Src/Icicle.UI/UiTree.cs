using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Text;
using Icicle.UI.Icons;

namespace Icicle.UI;

/// <summary>Semantic control roles; 11 are focusable by default.</summary>
public enum UiRole : byte
{
    Button,
    Checkbox,
    Radio,
    Switch,
    Slider,
    Textbox,
    List,
    ListItem,
    Tree,
    TreeItem,
    Grid,
    GridCell,
    Menu,
    MenuItem,
    TabList,
    Tab,
    Toolbar,
    RadioGroup,
    Dialog,
    Tooltip,
    Separator,
    Image,
    Group,
}

/// <summary>Fixed UI paint layers from bottom to top; every layer above <see cref="Base"/> holds only Portals.</summary>
public enum UiLayer : byte
{
    Base = 0,
    Overlay = 1,
    Toast = 2,
    Tooltip = 3,
    Drag = 4,
}

public enum UiStrokeCap : byte
{
    Round,
    Butt,
}

public enum UiStrokeCurve : byte
{
    None,
    Quadratic,
}

/// <summary>Anti-aliased GPU polyline or quadratic Bezier stroke in node-local logical coordinates.</summary>
public sealed record UiVectorStroke(
    IReadOnlyList<(double X, double Y)> Points,
    double? Width = null,
    UiColor? Color = null,
    bool Closed = false,
    UiStrokeCap Cap = UiStrokeCap.Round,
    UiStrokeCurve Curve = UiStrokeCurve.None);

/// <summary>Tri-state checkbox/toggle checked value.</summary>
public enum UiCheckedState : byte
{
    Unchecked = 0,
    Checked = 1,
    Mixed = 2,
}

/// <summary>Paint-only visual style properties; state variants may only change these so they never relayout.</summary>
public sealed record UiPaintStyle
{
    /// <summary>What fills the box: a color or a gradient; null keeps that of the style.</summary>
    public UiFill? Background { get; init; }
    public UiBorder? Border { get; init; }
    public Radii? Radius { get; init; }
    public UiOutline? Outline { get; init; }
    public IReadOnlyList<UiShadow>? Shadows { get; init; }
    public double? BackdropBlur { get; init; }
    public double? Opacity { get; init; }
    public UiColor? Color { get; init; }
    public UiColor? ScrollbarColor { get; init; }
}

/// <summary>Combined layout, paint, and cursor style for a <see cref="UiNode"/>.</summary>
public sealed record UiStyle
{
    public static readonly UiStyle Empty = new();

    // Layout properties (mirror LayoutStyle, which is sealed).
    /// <summary>How the children follow each other: in a row by default.</summary>
    public FlexDirection? FlexDirection { get; init; }
    /// <summary>How wide the node is; null for as wide as its content, or as its parent where that stretches it.</summary>
    public DimensionValue? Width { get; init; }
    /// <summary>How high the node is; null for as high as its content, or as its parent where that stretches it.</summary>
    public DimensionValue? Height { get; init; }
    public DimensionValue? MinWidth { get; init; }
    /// <summary>The node takes no more than this, however wide its content is.</summary>
    public DimensionValue? MaxWidth { get; init; }
    public DimensionValue? MinHeight { get; init; }
    /// <summary>The node takes no more than this, however high its content is.</summary>
    public DimensionValue? MaxHeight { get; init; }
    /// <summary>The share of the room left over that the node takes, by the side of what its neighbours have here; 0 takes none.</summary>
    public double? FlexGrow { get; init; }
    public double? FlexShrink { get; init; }
    public DimensionValue? FlexBasis { get; init; }
    /// <summary>Where the children go along the direction in which they follow each other: at the beginning by default.</summary>
    public JustifyContent? JustifyContent { get; init; }
    /// <summary>Where the children go across that direction: they fill the node by default.</summary>
    public AlignItems? AlignItems { get; init; }
    public AlignSelf? AlignSelf { get; init; }
    public FlexWrap? FlexWrap { get; init; }
    public AlignContent? AlignContent { get; init; }
    /// <summary>Room between the edges of the node and its content, in logical pixels.</summary>
    public Edges? Padding { get; init; }
    /// <summary>Room around the node, in logical pixels. A negative number moves it over its neighbour.</summary>
    public Edges? Margin { get; init; }
    /// <summary>Room between the children, in logical pixels.</summary>
    public Gap? Gap { get; init; }
    /// <summary>
    /// Whether the node stands in line with its siblings, as by default, or only where <see cref="Left"/>, <see cref="Top"/>,
    /// <see cref="Right"/> and <see cref="Bottom"/> put it.
    /// </summary>
    public PositionMode? Position { get; init; }
    /// <summary>How far the node is from the top of its parent with <see cref="PositionMode.Absolute"/>, else how far it moves down.</summary>
    public DimensionValue? Top { get; init; }
    /// <summary>How far the node is from the right edge of its parent with <see cref="PositionMode.Absolute"/>, else how far it moves to the left.</summary>
    public DimensionValue? Right { get; init; }
    /// <summary>How far the node is from the bottom of its parent with <see cref="PositionMode.Absolute"/>, else how far it moves up.</summary>
    public DimensionValue? Bottom { get; init; }
    /// <summary>How far the node is from the left edge of its parent with <see cref="PositionMode.Absolute"/>, else how far it moves to the right.</summary>
    public DimensionValue? Left { get; init; }
    /// <summary>What becomes of content that is larger than the node: it is seen all the same by default, or cut off, or can be scrolled.</summary>
    public OverflowMode? Overflow { get; init; }
    public ScrollAxis? ScrollAxis { get; init; }

    // Paint properties.
    /// <summary>What fills the box: a color or a gradient; nothing by default.</summary>
    public UiFill? Background { get; init; }
    /// <summary>Lines along the edges, drawn inside the box: they take no room from the content.</summary>
    public UiBorder? Border { get; init; }
    /// <summary>How round the corners are, in logical pixels.</summary>
    public Radii? Radius { get; init; }
    /// <summary>A ring around the box, drawn over what is beside it: it takes no room.</summary>
    public UiOutline? Outline { get; init; }
    /// <summary>Shadows that the box throws on what is behind it.</summary>
    public IReadOnlyList<UiShadow>? Shadows { get; init; }
    public double? BackdropBlur { get; init; }
    public double? Opacity { get; init; }
    /// <summary>The color of text, icons and drawn lines, here and in the nodes below that set none; white by default.</summary>
    public UiColor? Color { get; init; }
    public UiColor? ScrollbarColor { get; init; }

    /// <summary>The pointer over the node, by its name in CSS, such as <c>pointer</c> or <c>text</c>.</summary>
    public string? Cursor { get; init; }

    private IgnoredCacheField<UiStyle> _layoutOwner;
    private IgnoredCacheField<LayoutStyle> _layoutStyle;
    private IgnoredCacheField<UiStyle> _noShrinkOwner;
    private IgnoredCacheField<LayoutStyle> _noShrinkStyle;

    public LayoutStyle ToLayoutStyle(bool forceNoShrink = false)
    {
        if (forceNoShrink && !FlexShrink.HasValue)
        {
            if (ReferenceEquals(Volatile.Read(ref _noShrinkOwner.Value), this))
            {
                return _noShrinkStyle.Value!;
            }
            var built = BuildLayoutStyle(0.0);
            _noShrinkStyle.Value = built;
            Volatile.Write(ref _noShrinkOwner.Value, this);
            return built;
        }
        if (ReferenceEquals(Volatile.Read(ref _layoutOwner.Value), this))
        {
            return _layoutStyle.Value!;
        }
        var style = BuildLayoutStyle(FlexShrink);
        _layoutStyle.Value = style;
        Volatile.Write(ref _layoutOwner.Value, this);
        return style;
    }

    private LayoutStyle BuildLayoutStyle(double? flexShrink) => new()
    {
        FlexDirection = FlexDirection,
        Width = Width,
        Height = Height,
        MinWidth = MinWidth,
        MaxWidth = MaxWidth,
        MinHeight = MinHeight,
        MaxHeight = MaxHeight,
        FlexGrow = FlexGrow,
        FlexShrink = flexShrink,
        FlexBasis = FlexBasis,
        JustifyContent = JustifyContent,
        AlignItems = AlignItems,
        AlignSelf = AlignSelf,
        FlexWrap = FlexWrap,
        AlignContent = AlignContent,
        Padding = Padding,
        Margin = Margin,
        Gap = Gap,
        Position = Position,
        Top = Top,
        Right = Right,
        Bottom = Bottom,
        Left = Left,
        Overflow = Overflow,
        ScrollAxis = ScrollAxis,
    };

    /// <summary>Overlays non-null paint properties of <paramref name="variant"/> without changing layout fields.</summary>
    public UiStyle WithPaint(UiPaintStyle variant) => this with
    {
        Background = variant.Background ?? Background,
        Border = variant.Border ?? Border,
        Radius = variant.Radius ?? Radius,
        Outline = variant.Outline ?? Outline,
        Shadows = variant.Shadows ?? Shadows,
        BackdropBlur = variant.BackdropBlur ?? BackdropBlur,
        Opacity = variant.Opacity ?? Opacity,
        Color = variant.Color ?? Color,
        ScrollbarColor = variant.ScrollbarColor ?? ScrollbarColor,
    };
}

/// <summary>Paint-only overrides applied in order: Hover → Press → DropTarget → FocusVisible.</summary>
public sealed record UiVariants
{
    /// <summary>How the node looks while the pointer is over it or a node below it; null for no change.</summary>
    public UiPaintStyle? Hover { get; init; }
    /// <summary>How the node looks while it is pressed, on top of <see cref="Hover"/>; null for no change.</summary>
    public UiPaintStyle? Press { get; init; }
    public UiPaintStyle? DropTarget { get; init; }
    public UiPaintStyle? FocusVisible { get; init; }
}

/// <summary>Semantic interaction states reflected by a node.</summary>
public sealed record UiStates
{
    public bool? Selected { get; init; }
    public UiCheckedState? Checked { get; init; }
    public bool? Expanded { get; init; }
    public bool? Disabled { get; init; }
}

/// <summary>Editable text field configuration; in-flight typed text lives in <see cref="UiTree.State"/>.</summary>
public sealed record UiTextInput
{
    /// <summary>What the field shows. What is typed over it stays until this changes.</summary>
    public required string Value { get; init; }
    /// <summary>The font and the size of the text.</summary>
    public TextStyle? Style { get; init; }
    /// <summary>Shown faintly while the field is empty.</summary>
    public string? Placeholder { get; init; }
    public bool Multiline { get; init; }
    public UiColor? SelectionColor { get; init; }
    public bool? SelectOnFocus { get; init; }
    /// <summary>Told the whole text after every change.</summary>
    public Action<string>? OnChange { get; init; }
    public Action<string>? OnSubmit { get; init; }
    public Action? OnEscape { get; init; }

    /// <summary>
    /// Makes the field an inline edit: what is typed is a draft that lasts only as long as the edit. Enter, Tab, a click
    /// elsewhere, <see cref="UiSurface.EndText"/> and the field going away hand over a draft that differs from
    /// <see cref="Value"/>; Escape drops it. Answers <see langword="false"/> for text that is no good value: Enter then
    /// leaves it in the field, and leaving drops it and calls <see cref="OnReverted"/>.
    /// </summary>
    public Func<string, bool>? OnCommit { get; init; }
    public Action? OnReverted { get; init; }

    /// <summary>
    /// The inline edit is over; told <see langword="true"/> when a key ended it, so the focus is still on the field and
    /// stays there. Without this, Escape also leaves the field.
    /// </summary>
    public Action<bool>? OnEnded { get; init; }
}

public enum UiDropEffect : byte
{
    Move,
    Copy,
    Link,
}

/// <summary>JSON-compatible payload carried by a UI drag operation.</summary>
public sealed record UiDragPayload(string Kind, JsonNode? Data, string Label);

/// <summary>Drop target's acceptance response, including optional feedback data and preview suppression.</summary>
public sealed record UiDropAcceptance(UiDropEffect Effect, JsonNode? Feedback = null, bool HidePreview = false)
{
    public static implicit operator UiDropAcceptance(UiDropEffect effect) => new(effect);
}

public sealed record UiDrag(Func<UiDragPayload> Payload, Func<UiNode>? Preview = null);

public sealed record UiDrop(
    Func<UiDragPayload, (double X, double Y), UiDropAcceptance?> Accept,
    Action<UiDragPayload, (double X, double Y), UiDropEffect> OnDrop);

/// <summary>Pointer dwell timer attached to a node.</summary>
public sealed record UiHoverIntent(
    double Delay,
    Action OnIntent,
    bool DuringDrag = false,
    string? SafeTriangle = null);

/// <summary>Reason an open Portal is asked to close.</summary>
public enum UiDismissReason : byte
{
    Anchor,
    Escape,
    Outside,
    Tab,
    Blur,
}

/// <summary>Preferred side and alignment when placing an anchored Portal.</summary>
public enum UiPlacement : byte
{
    BottomStart,
    Bottom,
    BottomEnd,
    TopStart,
    Top,
    TopEnd,
    RightStart,
    Right,
    LeftStart,
    Left,
}

/// <summary>Anchor target for a Portal: either a mounted node id or a window logical point.</summary>
public readonly record struct UiAnchorTarget
{
    public string? NodeId { get; }
    public (double X, double Y) Point { get; }
    public bool IsNode => NodeId is not null;

    public UiAnchorTarget(string nodeId)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeId);
        NodeId = nodeId;
        Point = default;
    }

    public UiAnchorTarget(double x, double y)
    {
        NodeId = null;
        Point = (x, y);
    }

    public static implicit operator UiAnchorTarget(string nodeId) => new(nodeId);
    public static implicit operator UiAnchorTarget((double X, double Y) point) => new(point.X, point.Y);
}

public sealed record UiPortalAnchor(
    UiAnchorTarget To,
    UiPlacement Placement,
    double Offset = 4.0,
    bool Flip = true,
    double Shift = 8.0,
    bool MatchAnchorWidth = false);

/// <summary>Lifts a node out of parent layout and clipping onto a higher <see cref="UiLayer"/>.</summary>
public sealed record UiPortal
{
    public UiLayer Layer { get; }
    public UiPortalAnchor? Anchor { get; init; }
    public bool Modal { get; init; }
    public Action<UiDismissReason>? OnDismiss { get; init; }

    public UiPortal(
        UiLayer layer,
        UiPortalAnchor? Anchor = null,
        bool Modal = false,
        Action<UiDismissReason>? OnDismiss = null)
    {
        if (layer == UiLayer.Base)
        {
            throw new ArgumentException("Portal layer cannot be Base.", nameof(layer));
        }
        Layer = layer;
        this.Anchor = Anchor;
        this.Modal = Modal;
        this.OnDismiss = OnDismiss;
    }
}

public enum UiTransitionMode : byte
{
    Auto,
    None,
}

public enum UiPresenceMode : byte
{
    Fade,
    FadeSlide,
}

/// <summary>Whether a node can be under the pointer.</summary>
public enum UiPointerEvents : byte
{
    /// <summary>It can when it shows or does something: the pointer then does not reach what is behind it.</summary>
    Auto,
    /// <summary>The pointer goes through it and through everything below it in the tree.</summary>
    None,
}

public enum UiScrollAlign : byte
{
    Nearest,
    Center,
}

public sealed class UiPointerEvent
{
    private readonly Action _stop;
    private readonly Action<bool> _capture;

    public UiPointerEvent(
        string nodeId,
        string targetId,
        string? pressedId,
        double x,
        double y,
        int button,
        InputModifier modifiers,
        int clickCount,
        Action stop,
        Action<bool> capture,
        bool keyboard = false)
    {
        NodeId = nodeId;
        TargetId = targetId;
        PressedId = pressedId;
        X = x;
        Y = y;
        Button = button;
        Modifiers = modifiers;
        ClickCount = clickCount;
        Keyboard = keyboard;
        _stop = stop;
        _capture = capture;
    }

    public string NodeId { get; }
    public string TargetId { get; }
    public string? PressedId { get; }
    public double X { get; }
    public double Y { get; }
    public int Button { get; }
    public InputModifier Modifiers { get; }
    public int ClickCount { get; }
    public bool Keyboard { get; }

    public void Stop() => _stop();
    public void Capture(bool pointerLock = false) => _capture(pointerLock);
}

public sealed class UiDragEvent
{
    private readonly UiPointerEvent _pointer;

    public UiDragEvent(UiPointerEvent pointer, double dx, double dy, double startX, double startY)
    {
        _pointer = pointer;
        Dx = dx;
        Dy = dy;
        StartX = startX;
        StartY = startY;
    }

    public string NodeId => _pointer.NodeId;
    public string TargetId => _pointer.TargetId;
    public string? PressedId => _pointer.PressedId;
    public double X => _pointer.X;
    public double Y => _pointer.Y;
    public int Button => _pointer.Button;
    public InputModifier Modifiers => _pointer.Modifiers;
    public int ClickCount => _pointer.ClickCount;
    public double Dx { get; }
    public double Dy { get; }
    public double StartX { get; }
    public double StartY { get; }
    public void Stop() => _pointer.Stop();
    public void Capture(bool pointerLock = false) => _pointer.Capture(pointerLock);
}

public sealed class UiKeyEvent(
    string nodeId,
    string key,
    string code,
    InputModifier modifiers,
    bool repeat,
    string chord,
    Action stop)
{
    public string NodeId { get; } = nodeId;
    public string Key { get; } = key;
    public string Code { get; } = code;
    public InputModifier Modifiers { get; } = modifiers;
    public bool Repeat { get; } = repeat;
    public string Chord { get; } = chord;
    public void Stop() => stop();
}

public sealed class UiWheelEvent(
    string nodeId,
    double x,
    double y,
    double dx,
    double dy,
    InputModifier modifiers,
    Action stop)
{
    public string NodeId { get; } = nodeId;
    public double X { get; } = x;
    public double Y { get; } = y;
    public double Dx { get; } = dx;
    public double Dy { get; } = dy;
    public InputModifier Modifiers { get; } = modifiers;
    public void Stop() => stop();
}

/// <summary>Hover explanation / documentation tooltip attached to a UI node.</summary>
public sealed record UiTooltip(
    string Title,
    string? Description = null,
    IReadOnlyList<string>? Data = null,
    string? Shortcut = null,
    string? Reason = null,
    string? Doc = null,
    UiPlacement? Placement = null);

/// <summary>
/// Virtualization descriptor for fixed-height lists or fixed-cell grids: which items there are, not which are built.
/// </summary>
/// <param name="Label">The text that typing its first letters finds an item by; <see langword="null"/> when typing finds none.</param>
/// <param name="OnMove">
/// A key or typed letters moved the focus to this item, with these modifiers held. With it, the keys also move while
/// Ctrl is held.
/// </param>
public sealed record UiVirtual(
    int Count,
    double RowHeight,
    Func<int, UiNode> Item,
    double? CellWidth = null,
    double? Gap = null,
    int? Overscan = null,
    Func<int, string>? Label = null,
    Action<int, InputModifier>? OnMove = null);

/// <summary>A piece of the UI: a box with text, a picture or other nodes in it. A node never changes; to show something else, make another.</summary>
public sealed record UiNode
{
    /// <summary>
    /// Its name among its siblings, which has to be unique there: by it a node stays the same one, with its focus and scrolling,
    /// when others come and go; without it its place counts.
    /// </summary>
    public string? Key { get; init; }
    /// <summary>What it is, such as a button: that decides whether it can have the focus, and which keys work on it.</summary>
    public UiRole? Role { get; init; }
    /// <summary>What it is called for tools and tests; it is not shown, and without it the text counts.</summary>
    public string? Name { get; init; }
    /// <summary>Its size, place, colors and the like.</summary>
    public UiStyle? Style { get; init; }
    /// <summary>How it looks otherwise while the pointer is over it, or while it is pressed or focused.</summary>
    public UiVariants? Variants { get; init; }
    public UiStates? States { get; init; }
    /// <summary>A text; the node takes its size when it has none of its own.</summary>
    public UiText? Text { get; init; }
    /// <summary>Makes the node a field to type in.</summary>
    public UiTextInput? TextInput { get; init; }
    /// <summary>A picture that fills the box as <see cref="UiImage.Fit"/> says.</summary>
    public UiImage? Image { get; init; }
    /// <summary>An icon in the middle of the box, in <see cref="UiStyle.Color"/>.</summary>
    public UiIcon? Icon { get; init; }
    /// <summary>Lines drawn over the box, with points in logical pixels from its top left; they take no room.</summary>
    public IReadOnlyList<UiVectorStroke>? VectorPaths { get; init; }
    public UiPortal? Portal { get; init; }
    public UiTransitionMode? Transition { get; init; }
    public bool LayoutTransition { get; init; }
    public UiPresenceMode? Presence { get; init; }
    public UiTooltip? Tooltip { get; init; }
    public bool? Visible { get; init; }
    /// <summary>The nodes in it; where they overlap, a later one is on top.</summary>
    public IReadOnlyList<UiNode>? Children { get; init; }
    public UiVirtual? Virtual { get; init; }
    public bool? Interactive { get; init; }
    /// <summary>Whether it can be under the pointer, as by default; <see cref="UiPointerEvents.None"/> for something that is only shown.</summary>
    public UiPointerEvents? PointerEvents { get; init; }
    public double? HitSlop { get; init; }
    /// <summary>Leaves presses of the middle and right mouse button to what is behind it.</summary>
    public bool PrimaryButtonOnly { get; init; }
    public bool? Focusable { get; init; }
    public string? Panel { get; init; }
    public bool DefaultFocus { get; init; }
    /// <summary>Takes the keyboard when it appears.</summary>
    public bool AutoFocus { get; init; }
    public UiDrag? Drag { get; init; }
    public UiDrop? Drop { get; init; }
    public UiHoverIntent? HoverIntent { get; init; }

    /// <summary>
    /// Called when the node is clicked with the left mouse button or a finger, or when Enter or Space is pressed while it has the
    /// focus. Another button shows in <see cref="OnPointerDown"/>.
    /// </summary>
    public Action<UiPointerEvent>? OnClick { get; init; }
    public Action<UiPointerEvent>? OnRightClick { get; init; }
    public Action<UiPointerEvent>? OnPointerDown { get; init; }
    public Action<UiPointerEvent>? OnPointerUp { get; init; }
    public Action<UiPointerEvent>? OnPointerMove { get; init; }
    public Action? OnPointerCancel { get; init; }
    public Action<UiPointerEvent>? OnCapturePress { get; init; }
    public Action? OnPointerEnter { get; init; }
    public Action? OnPointerLeave { get; init; }
    public Action<UiDragEvent>? OnDrag { get; init; }
    public Action<UiWheelEvent>? OnWheel { get; init; }
    public Action<UiKeyEvent>? OnKeyDown { get; init; }
    public Action? OnFocus { get; init; }
    public Action? OnBlur { get; init; }
}

/// <summary>Laid-out UI node entry positioned in window logical pixels after scroll offsets.</summary>
public sealed record LaidOutUiNode
{
    public required UiNode Node { get; init; }
    public required string Id { get; init; }
    public required string Key { get; init; }
    public required LaidOutUiNode? Parent { get; init; }
    public required UiLayer Layer { get; init; }
    public required double X { get; init; }
    public required double Y { get; init; }
    public required double Width { get; init; }
    public required double Height { get; init; }
    public required double ContentX { get; init; }
    public required double ContentY { get; init; }
    public required double ContentWidth { get; init; }
    public required double ContentHeight { get; init; }
    public required double ScrollWidth { get; init; }
    public required double ScrollHeight { get; init; }
    public required LayoutRect? ClipRect { get; init; }
    public required double EffectiveOpacity { get; init; }
    public required int TreeOrder { get; init; }

    internal ComputedLayout ScrollBox { get; init; } = null!;

    public LayoutRect Rect => new(X, Y, Width, Height);
}

/// <summary>Build context supplying <see cref="Memo"/> build boundaries and persistent <see cref="State"/>.</summary>
public interface IUiBuildContext
{
    /// <summary>
    /// Builds the nodes of <paramref name="build"/> only when a value in <paramref name="deps"/> has changed, and takes those of
    /// the last time otherwise; <paramref name="deps"/> has to name everything that they show.
    /// </summary>
    UiNode Memo(string key, IReadOnlyList<object?> deps, Func<UiNode> build);
    /// <inheritdoc cref="Memo(string, IReadOnlyList{object}, Func{UiNode})"/>
    UiNode Memo<TDeps>(string key, in TDeps deps, Func<UiNode> build)
        where TDeps : struct, IEquatable<TDeps> =>
        Memo(key, [deps], build);
    UiStateStore State { get; }
}

public delegate UiNode UiBuild(IUiBuildContext ctx);

/// <summary>Target parameters for <see cref="UiTree.Paint"/> in device pixels.</summary>
public readonly record struct UiPaintTarget(
    double Width,
    double Height,
    double Scale,
    GlyphAtlas Atlas,
    UiSurface? Surface = null,
    IUiImageResolver? Images = null,
    UiColor? Clear = null,
    double? Time = null);

/// <param name="Retry">Glyphs a full atlas dropped are retried by the next frame, which nothing else may ask for.</param>
public readonly record struct UiPaintResult(bool Changed, bool Retry = false);

/// <summary>Positioned <see cref="TextLayout"/> for an editable text field in window logical pixels.</summary>
public readonly record struct UiTextFieldLayout(TextLayout Layout, double X, double Y);

/// <summary>Node predicates and rounded-box hit geometry helpers.</summary>
public static class UiNodeHelpers
{
    public static bool IsInteractive(UiNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.Visible == false || node.States?.Disabled == true)
        {
            return false;
        }
        if (node.Interactive.HasValue)
        {
            return node.Interactive.Value;
        }
        return node.Role == UiRole.Button
            || node.TextInput is not null
            || node.OnClick is not null
            || node.OnRightClick is not null
            || node.OnPointerDown is not null
            || node.OnDrag is not null
            || node.Drag is not null;
    }

    public static bool IsFocusableRole(UiRole? role) => role is
        UiRole.Button or
        UiRole.Checkbox or
        UiRole.Radio or
        UiRole.Switch or
        UiRole.Slider or
        UiRole.Textbox or
        UiRole.ListItem or
        UiRole.TreeItem or
        UiRole.GridCell or
        UiRole.MenuItem or
        UiRole.Tab;

    public static bool IsFocusable(UiNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.Visible == false || node.States?.Disabled == true)
        {
            return false;
        }
        if (node.Focusable.HasValue)
        {
            return node.Focusable.Value;
        }
        return node.TextInput is not null || IsFocusableRole(node.Role);
    }

    public static bool CatchesPointer(UiNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var s = node.Style;
        return IsInteractive(node)
            || IsFocusable(node)
            || node.States?.Disabled == true
            || node.Tooltip is not null
            || node.OnWheel is not null
            || node.OnPointerMove is not null
            || node.OnPointerEnter is not null
            || node.Drag is not null
            || node.Drop is not null
            || node.HoverIntent is not null
            || node.Panel is not null
            || node.Text is not null
            || node.Image is not null
            || node.Icon is not null
            || s?.Overflow == OverflowMode.Scroll
            || (s?.Background is { } bg && (bg.IsGradient || bg.Color.A > 0.0))
            || s?.Border is not null;
    }

    public static bool ShowsTooltip(UiNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node.Tooltip is { } tip && (node.States?.Disabled != true || tip.Reason is not null);
    }

    public static bool PointInRect(double x, double y, LayoutRect rect) =>
        x >= rect.X && x < rect.X + rect.Width && y >= rect.Y && y < rect.Y + rect.Height;

    /// <summary>Whether <c>(px, py)</c> lies inside <paramref name="entry"/>'s box expanded by <paramref name="slop"/> and within rounded corners.</summary>
    public static bool InRoundedBox(LaidOutUiNode entry, double px, double py, double slop)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return InRoundedBox(entry.Rect, entry.Node, px, py, slop);
    }

    internal static bool InRoundedBox(LayoutRect rect, UiNode node, double px, double py, double slop)
    {
        var x = rect.X - slop;
        var y = rect.Y - slop;
        var w = rect.Width + slop * 2.0;
        var h = rect.Height + slop * 2.0;
        if (px < x || py < y || px >= x + w || py >= y + h)
        {
            return false;
        }
        if (node.Style?.Radius is not { } rad || rad.IsZero)
        {
            return true;
        }
        var grown = new Radii(
            rad.TopLeft > 0.0 ? rad.TopLeft + slop : 0.0,
            rad.TopRight > 0.0 ? rad.TopRight + slop : 0.0,
            rad.BottomRight > 0.0 ? rad.BottomRight + slop : 0.0,
            rad.BottomLeft > 0.0 ? rad.BottomLeft + slop : 0.0);
        var (tl, tr, br, bl) = UiPaint.FitRadii(grown, w, h);

        static bool Outside(double x0, double y0, double cx, double cy, double r)
        {
            var dx = x0 - cx;
            var dy = y0 - cy;
            return dx * dx + dy * dy > r * r;
        }

        if (px < x + tl && py < y + tl) return !Outside(px, py, x + tl, y + tl, tl);
        if (px > x + w - tr && py < y + tr) return !Outside(px, py, x + w - tr, y + tr, tr);
        if (px > x + w - br && py > y + h - br) return !Outside(px, py, x + w - br, y + h - br, br);
        if (px < x + bl && py > y + h - bl) return !Outside(px, py, x + bl, y + h - bl, bl);
        return true;
    }
}

/// <summary>
/// Declarative UI tree supporting memoized <c>BuildBoundary</c> subtrees, stale-boundary verification,
/// 5-layer Portals, virtualized lists and grids, smooth scrolling, and incremental GPU instance emission.
/// </summary>
public sealed class UiTree
{
    public const string DragPreviewPortalId = "~drag";
    public const string TooltipPortalId = "~tooltip";
    public const double CaretRoom = 2.0;
    public const double MinScale = 0.5;
    public const double MaxScale = 2.5;

    public static readonly UiLayer[] Layers =
    [
        UiLayer.Base,
        UiLayer.Overlay,
        UiLayer.Toast,
        UiLayer.Tooltip,
        UiLayer.Drag,
    ];

    private static readonly UiColor DefaultScrollbarColor = new(0.5, 0.52, 0.56, 0.5);
    private static readonly UiColor DefaultSelectionColor = new(0.26, 0.48, 0.92, 0.4);
    private static readonly TextStyle DefaultTextStyle = new("ui", 14.0, 19.0);

    private enum PlacementSide : byte
    {
        Top,
        Bottom,
        Left,
        Right,
    }

    private abstract class MemoEntryBase(UiNode node, List<string> nested)
    {
        public UiNode Node { get; } = node;
        public List<string> Nested { get; } = nested;
    }

    private sealed class ListMemoEntry(object?[] deps, UiNode node, List<string> nested)
        : MemoEntryBase(node, nested)
    {
        public object?[] Deps { get; } = deps;
    }

    private sealed class ValueMemoEntry<TDeps>(TDeps deps, UiNode node, List<string> nested)
        : MemoEntryBase(node, nested)
        where TDeps : struct, IEquatable<TDeps>
    {
        public TDeps Deps { get; } = deps;
    }

    private readonly record struct MountsKey(TextEngine? Engine, int? EngineRevision, string? Locale)
    {
        public bool Equals(MountsKey other) =>
            ReferenceEquals(Engine, other.Engine) &&
            EngineRevision == other.EngineRevision &&
            string.Equals(Locale, other.Locale, StringComparison.Ordinal);

        public override int GetHashCode() =>
            HashCode.Combine(
                Engine is null ? 0 : RuntimeHelpers.GetHashCode(Engine),
                EngineRevision,
                Locale is null ? 0 : StringComparer.Ordinal.GetHashCode(Locale));
    }

    private readonly record struct LayoutKey(
        UiNode? Root,
        double Width,
        double Height,
        TextEngine? Engine,
        string? Locale,
        int? EngineRevision,
        int ScrollGeneration,
        DragPreviewRecord? DragPreview,
        TooltipRecord? Tooltip)
    {
        public bool Equals(LayoutKey other) =>
            ReferenceEquals(Root, other.Root) &&
            DoubleBitsEqual(Width, other.Width) &&
            DoubleBitsEqual(Height, other.Height) &&
            ReferenceEquals(Engine, other.Engine) &&
            string.Equals(Locale, other.Locale, StringComparison.Ordinal) &&
            EngineRevision == other.EngineRevision &&
            ScrollGeneration == other.ScrollGeneration &&
            ReferenceEquals(DragPreview, other.DragPreview) &&
            ReferenceEquals(Tooltip, other.Tooltip);

        public override int GetHashCode() =>
            HashCode.Combine(
                Root is null ? 0 : RuntimeHelpers.GetHashCode(Root),
                Width,
                Height,
                Engine is null ? 0 : RuntimeHelpers.GetHashCode(Engine),
                ScrollGeneration);
    }

    private readonly record struct PaintHeaderKey(
        int LayoutGeneration,
        int AtlasGeneration,
        double Width,
        double Height,
        double Scale,
        UiColor Clear,
        int? SurfaceRevision,
        string? DisplayText)
    {
        public bool Equals(PaintHeaderKey other) =>
            LayoutGeneration == other.LayoutGeneration &&
            AtlasGeneration == other.AtlasGeneration &&
            DoubleBitsEqual(Width, other.Width) &&
            DoubleBitsEqual(Height, other.Height) &&
            DoubleBitsEqual(Scale, other.Scale) &&
            Clear.Equals(other.Clear) &&
            SurfaceRevision == other.SurfaceRevision &&
            string.Equals(DisplayText, other.DisplayText, StringComparison.Ordinal);

        public override int GetHashCode() =>
            HashCode.Combine(LayoutGeneration, AtlasGeneration, Width, Height, Scale, Clear, SurfaceRevision);
    }

    private readonly record struct ScrollbarKey(string Id, int Axis, double Opacity, bool Hovered)
    {
        public bool Equals(ScrollbarKey other) =>
            string.Equals(Id, other.Id, StringComparison.Ordinal) &&
            Axis == other.Axis &&
            DoubleBitsEqual(Opacity, other.Opacity) &&
            Hovered == other.Hovered;

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(Id), Axis, Opacity, Hovered);
    }

    private sealed class Mounted
    {
        public required UiNode Ui { get; init; }
        public required string Id { get; init; }
        public required string Key { get; init; }
        public required LayoutNode LayoutNode { get; init; }
        public required IReadOnlyList<Mounted> Children { get; init; }
    }

    private sealed record MountRecord(
        string Id,
        bool Hidden,
        Mounted Mounted,
        Mounted[] Portals,
        bool Dynamic);

    private sealed record VirtualRow(UiNode Item, UiNode Placed);

    private sealed class VirtualCache(int columns)
    {
        public int Columns { get; } = columns;
        public Dictionary<int, VirtualRow> Rows { get; set; } = [];
    }

    private sealed record DragPreviewRecord(UiNode Node, (double X, double Y) At);
    private sealed record TooltipRecord(string Anchor, bool Closing, UiTooltip? Cut);
    private record struct LayoutRow(
        Mounted Mount, ComputedLayout ScrollBox, int Parent, UiLayer Layer, double Opacity, LayoutRect? ClipRect)
    {
        public UiNode Node => Mount.Ui;
        public string Id => Mount.Id;
        public LayoutRect Rect => new(ScrollBox.X, ScrollBox.Y, ScrollBox.Width, ScrollBox.Height);
        public LaidOutUiNode? Snapshot;
    }

    // Paint reads the computed boxes directly. Materialize immutable nodes only for public queries and input.
    private sealed class LayoutView(List<LayoutRow> rows) : IReadOnlyList<LaidOutUiNode>
    {
        public int Count => rows.Count;

        public LaidOutUiNode this[int index]
        {
            get
            {
                ref var row = ref CollectionsMarshal.AsSpan(rows)[index];
                var box = row.ScrollBox;
                return row.Snapshot ??= new LaidOutUiNode
                {
                    Node = row.Node,
                    Id = row.Id,
                    Key = row.Mount.Key,
                    Parent = row.Parent < 0 ? null : this[row.Parent],
                    Layer = row.Layer,
                    X = box.X,
                    Y = box.Y,
                    Width = box.Width,
                    Height = box.Height,
                    ContentX = box.ContentX,
                    ContentY = box.ContentY,
                    ContentWidth = box.ContentWidth,
                    ContentHeight = box.ContentHeight,
                    ScrollWidth = box.ScrollWidth,
                    ScrollHeight = box.ScrollHeight,
                    ClipRect = row.ClipRect,
                    EffectiveOpacity = row.Opacity,
                    TreeOrder = index,
                    ScrollBox = box,
                };
            }
        }

        public IEnumerator<LaidOutUiNode> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private readonly record struct ScrollbarDraw(int Index, int Axis, double Opacity, bool Hovered);
    private readonly record struct ClipState(int Index, UiClip? Clip);
    private readonly record struct PaintParent(
        int Index, ComputedLayout Placed, UiStyle Style,
        double Opacity, UiColor Color, double Dx, double Dy, ClipState Clip);

    private sealed class BuildContext(UiTree owner) : IUiBuildContext
    {
        public UiStateStore State => owner.State;
        public UiNode Memo(string key, IReadOnlyList<object?> deps, Func<UiNode> build) => owner.MemoList(key, deps, build);
        public UiNode Memo<TDeps>(string key, in TDeps deps, Func<UiNode> build)
            where TDeps : struct, IEquatable<TDeps> => owner.MemoValue(key, in deps, build);
    }

    private readonly UiBuild? _build;
    private readonly Action<Action>? _scope;
    private readonly BuildContext _buildContext;
    private readonly Dictionary<string, int> _virtualIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _portalOpened = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<UiVirtual, VirtualCache> _virtualBuilt = new();
    private readonly Stack<List<string>> _memoNesting = new();
    private readonly List<ScrollbarDraw> _scrollbarScratch = [];
    private readonly List<Action> _paintOutlines = [];
    private readonly Stack<PaintParent> _paintOpen = [];
    private readonly Stack<List<ScrollbarDraw>> _barBucketPool = new();
    private readonly Dictionary<int, List<ScrollbarDraw>> _paintBarsOf = [];
    private ConditionalWeakTable<UiNode, MountRecord> _mounts = new();
    private Dictionary<string, MemoEntryBase> _memo = new(StringComparer.Ordinal);
    private Dictionary<string, MemoEntryBase> _memoNext = new(StringComparer.Ordinal);
    private bool _checkBoundariesActive;
    private bool _checkingBoundary;
    private readonly HashSet<string> _presentScratch = new(StringComparer.Ordinal);
    private readonly List<Mounted> _portalsScratch = [];
    private List<LayoutRow> _paintList = [];
    private List<LayoutRow> _paintListBack = [];
    private IReadOnlyList<LaidOutUiNode> _paintListView = Array.Empty<LaidOutUiNode>();
    private Dictionary<string, int> _byId = new(StringComparer.Ordinal);
    private Dictionary<string, int> _byIdBack = new(StringComparer.Ordinal);

    // Most display-only trees never look up an id. Portals and virtual lists need an index during layout.
    private Dictionary<string, int> LayoutIndex
    {
        get
        {
            if (_byId.Count == 0 && _paintList.Count > 0)
            {
                _byId.EnsureCapacity(_paintList.Count);
                for (var i = 0; i < _paintList.Count; i++) _byId[_paintList[i].Id] = i;
            }
            return _byId;
        }
    }
    private readonly List<(string Id, double ViewWidth, double ViewHeight, double PadH)> _virtualSizes = [];
    private MountsKey _mountsFor;
    private bool _hasMountsFor;
    private LayoutKey _layoutKey;
    private bool _hasLayoutKey;
    private UiInstanceList? _paintedList;
    private PaintHeaderKey _paintedHeader;
    private List<IGpuTexture?> _paintedImages = [];
    private List<IGpuTexture?> _currentImages = [];
    private List<ScrollbarKey> _paintedBars = [];
    private List<ScrollbarKey> _currentBars = [];
    private bool _hasPainted;
    private bool _paintDroppedGlyphs;
    private readonly Dictionary<UiIcon, (int Instance, int Glyph)> _iconGlyphs = [];
    private TextEngine? _iconEngine;
    private int _iconRevision;
    private DragPreviewRecord? _dragPreview;
    private TooltipRecord? _tooltip;
    private TextEngine? _engine;
    private UiNode _root;
    private double _ownScale;
    private bool? _checkBoundaries;
    private bool _dirty;
    private bool _clocked = true;
    private bool _scrollAnimating;
    private int _modalFloor;
    private int _layoutGeneration;
    private int _scrollGeneration;
    private int _portalSeq;

    /// <summary>The width in logical pixels, which each drawing takes from the window.</summary>
    public double Width { get; set; }
    /// <summary>The height in logical pixels, which each drawing takes from the window.</summary>
    public double Height { get; set; }
    public double SystemScale { get; set; } = 1.0;
    public UiStateStore State { get; } = new();
    public UiAnimationStore Motion { get; }
    public Func<UiTooltip, UiNode>? TooltipView { get; set; }
    public string? Locale { get; set; }
    public double Time { get; set; }
    public double WheelStep { get; set; } = 72.0;
    public double ScrollT95 { get; set; } = 120.0;

    /// <summary>
    /// When <see langword="true"/> (or when <c>ICICLE_CHECK_BOUNDARIES</c> is set in the environment and this
    /// property was not explicitly set), reused Build Boundaries are rebuilt and diffed against their cached output.
    /// </summary>
    public bool CheckBoundaries
    {
        get => _checkBoundaries ?? Environment.GetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES") is not null;
        set => _checkBoundaries = value;
    }

    /// <summary>How many pixels of the window one logical pixel takes: divide the place of an input event by it to find a node.</summary>
    public double Scale => SystemScale * _ownScale;
    public IReadOnlyList<LaidOutUiNode> PaintList => _paintListView;
    internal UiNode NodeAt(int index) => _paintList[index].Node;

    internal bool ContainsPoint(int index, double x, double y)
    {
        var row = _paintList[index];
        return (row.ClipRect is not { } clip || UiNodeHelpers.PointInRect(x, y, clip))
            && UiNodeHelpers.InRoundedBox(row.Rect, row.Node, x, y, row.Node.HitSlop ?? 0.0);
    }
    public int ModalFloor => _modalFloor;
    public TextEngine? TextEngine => _engine;

    public UiTree(UiNode root, double width = 0.0, double height = 0.0, double scale = 1.0)
    {
        ArgumentNullException.ThrowIfNull(root);
        Width = width;
        Height = height;
        _ownScale = ClampScale(scale);
        _root = root;
        _buildContext = new BuildContext(this);
        Motion = CreateMotion();
    }

    /// <summary>
    /// A tree made by <paramref name="build"/>. Every call that makes Nodes runs in <paramref name="scope"/>, also for the
    /// items of virtual lists and grids, which are built only while laying out.
    /// </summary>
    public UiTree(UiBuild build, double width = 0.0, double height = 0.0, double scale = 1.0, Action<Action>? scope = null)
    {
        ArgumentNullException.ThrowIfNull(build);
        Width = width;
        Height = height;
        _ownScale = ClampScale(scale);
        _build = build;
        _scope = scope;
        _root = new UiNode();
        _dirty = true;
        _buildContext = new BuildContext(this);
        Motion = CreateMotion();
    }

    private UiAnimationStore CreateMotion() => new(State, id =>
    {
        if (id == TooltipPortalId && _tooltip?.Closing == true)
        {
            _tooltip = null;
        }
    });

    /// <summary>A function makes the Nodes of this tree, so <see cref="Root"/> cannot be set from outside.</summary>
    internal bool IsBuilt => _build is not null;

    public UiNode Root
    {
        get
        {
            Build();
            return _root;
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _root = value;
        }
    }

    /// <summary>
    /// Has a tree made by a function build its nodes again before the next drawing: call it whenever something that they show has
    /// changed.
    /// </summary>
    public void Invalidate() => _dirty = true;

    public void SetViewport(double width, double height)
    {
        if (Width == width && Height == height) return;
        Width = width;
        Height = height;
        Invalidate();
    }

    public void SetScale(double scale) => _ownScale = ClampScale(scale);

    /// <summary>Creates a vertically scrolling virtual list (default overscan 6).</summary>
    public static UiNode VirtualList(
        string key,
        int count,
        double rowHeight,
        Func<int, UiNode> row,
        int? overscan = null,
        UiStyle? style = null,
        Func<int, string>? label = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        var baseStyle = style ?? UiStyle.Empty;
        return new UiNode
        {
            Key = key,
            Role = UiRole.List,
            Style = baseStyle with
            {
                FlexDirection = baseStyle.FlexDirection ?? FlexDirection.Column,
                Overflow = OverflowMode.Scroll,
                ScrollAxis = ScrollAxis.Y,
            },
            Virtual = new UiVirtual(count, rowHeight, row, Overscan: overscan, Label: label),
        };
    }

    /// <summary>Creates a vertically scrolling virtual grid of fixed-size cells (default overscan 2).</summary>
    public static UiNode VirtualGrid(
        string key,
        int count,
        double cellWidth,
        double cellHeight,
        Func<int, UiNode> cell,
        double gap = 0.0,
        int? overscan = null,
        UiStyle? style = null,
        Func<int, string>? label = null)
    {
        ArgumentNullException.ThrowIfNull(cell);
        var baseStyle = style ?? UiStyle.Empty;
        return new UiNode
        {
            Key = key,
            Role = UiRole.Grid,
            Style = baseStyle with
            {
                FlexDirection = baseStyle.FlexDirection ?? FlexDirection.Column,
                Overflow = OverflowMode.Scroll,
                ScrollAxis = ScrollAxis.Y,
            },
            Virtual = new UiVirtual(count, cellHeight, cell, CellWidth: cellWidth, Gap: gap, Overscan: overscan, Label: label),
        };
    }

    /// <summary>Horizontal scroll offset kept by a focused single-line text box.</summary>
    public static double TextScroll(UiTree tree, string id)
    {
        ArgumentNullException.ThrowIfNull(tree);
        return tree.State.TryGet<double>(id, "scrollX", out var s) ? s : 0.0;
    }

    /// <summary>Lays out a text field's contents in window logical coordinates.</summary>
    public static UiTextFieldLayout? TextFieldLayout(
        TextEngine engine,
        LaidOutUiNode entry,
        string content,
        string? locale = null,
        double scrollX = 0.0)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(entry);
        var edit = entry.Node.TextInput;
        if (edit is null)
        {
            return null;
        }
        var text = new UiText(
            content,
            edit.Style ?? DefaultTextStyle,
            Wrap: edit.Multiline ? TextWrap.Word : null);
        var layout = UiText.LayoutUiText(engine, text, edit.Multiline ? entry.ContentWidth : null, locale);
        var y = layout.LineCount == 1
            ? entry.ContentY + Math.Max(0.0, (entry.ContentHeight - layout.Height) * 0.5)
            : entry.ContentY;
        return new UiTextFieldLayout(layout, entry.ContentX - (edit.Multiline ? 0.0 : scrollX), y);
    }

    /// <summary>Places a Portal beside <paramref name="anchor"/>, flipping when space is tighter and shifting inside <paramref name="shift"/>.</summary>
    public static (double X, double Y) PlacePortal(
        LayoutRect anchor,
        double width,
        double height,
        double viewportWidth,
        double viewportHeight,
        UiPlacement placement,
        double offset = 4.0,
        bool flip = true,
        double shift = 8.0)
    {
        var side = SideOf(placement);
        var align = placement is UiPlacement.BottomStart or UiPlacement.TopStart or UiPlacement.RightStart or UiPlacement.LeftStart
            ? 0
            : placement is UiPlacement.BottomEnd or UiPlacement.TopEnd
                ? 2
                : 1;
        double Room(PlacementSide s) => s switch
        {
            PlacementSide.Bottom => viewportHeight - shift - (anchor.Y + anchor.Height + offset),
            PlacementSide.Top => anchor.Y - offset - shift,
            PlacementSide.Right => viewportWidth - shift - (anchor.X + anchor.Width + offset),
            PlacementSide.Left => anchor.X - offset - shift,
            _ => 0.0,
        };
        static PlacementSide Opposite(PlacementSide s) => s switch
        {
            PlacementSide.Bottom => PlacementSide.Top,
            PlacementSide.Top => PlacementSide.Bottom,
            PlacementSide.Right => PlacementSide.Left,
            _ => PlacementSide.Right,
        };

        var need = side is PlacementSide.Top or PlacementSide.Bottom ? height : width;
        var opp = Opposite(side);
        if (flip && Room(side) < need && Room(opp) > Room(side))
        {
            side = opp;
        }

        double Along(double start, double length, double size) => align switch
        {
            0 => start,
            2 => start + length - size,
            _ => start + (length - size) * 0.5,
        };

        double x, y;
        if (side is PlacementSide.Top or PlacementSide.Bottom)
        {
            x = Along(anchor.X, anchor.Width, width);
            y = side == PlacementSide.Bottom ? anchor.Y + anchor.Height + offset : anchor.Y - offset - height;
        }
        else
        {
            y = Along(anchor.Y, anchor.Height, height);
            x = side == PlacementSide.Right ? anchor.X + anchor.Width + offset : anchor.X - offset - width;
        }

        static double Clamp(double v, double size, double limit, double margin) =>
            Math.Max(margin, Math.Min(v, limit - margin - size));

        return (Clamp(x, width, viewportWidth, shift), Clamp(y, height, viewportHeight, shift));
    }

    /// <summary>Re-runs the build callback if invalidated; returns whether a build occurred.</summary>
    public bool Build()
    {
        if (_build is null || !_dirty)
        {
            return false;
        }
        _dirty = false;
        _memoNext.Clear();
        _memoNesting.Clear();
        _checkBoundariesActive = CheckBoundaries;
        _checkingBoundary = false;

        try
        {
            _root = Scoped(() => _build(_buildContext));
        }
        catch
        {
            _memoNext.Clear();
            _memoNesting.Clear();
            _checkingBoundary = false;
            throw;
        }

        (_memo, _memoNext) = (_memoNext, _memo);
        _memoNext.Clear();
        return true;
    }

    private UiNode Scoped(Func<UiNode> make)
    {
        if (_scope is null) return make();
        UiNode? made = null;
        _scope(() => made = make());
        return made!;
    }

    private UiNode BuildItem(UiVirtual v, int index) => Scoped(() => v.Item(index));

    private void ClaimMemo(string key)
    {
        if (_memoNext.ContainsKey(key))
        {
            throw new InvalidOperationException($"Build Boundary key \"{key}\" is used twice in one build");
        }
        if (_memoNesting.Count > 0)
        {
            _memoNesting.Peek().Add(key);
        }
    }

    private void KeepMemo(string key, MemoEntryBase entry)
    {
        if (_memoNext.ContainsKey(key))
        {
            throw new InvalidOperationException($"Build Boundary key \"{key}\" is used twice in one build");
        }
        _memoNext[key] = entry;
        for (var i = 0; i < entry.Nested.Count; i++)
        {
            var inner = entry.Nested[i];
            if (_memo.TryGetValue(inner, out var kept))
            {
                KeepMemo(inner, kept);
            }
        }
    }

    private void CheckMemoStale(string key, UiNode kept, Func<UiNode> buildNode)
    {
        _checkingBoundary = true;
        try
        {
            var fresh = buildNode();
            var stale = FindNodeDifference(kept, fresh);
            if (stale is not null)
            {
                throw new InvalidOperationException($"Build Boundary \"{key}\" is stale at {stale}");
            }
        }
        finally
        {
            _checkingBoundary = false;
        }
    }

    private UiNode MemoList(string key, IReadOnlyList<object?> deps, Func<UiNode> buildNode)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(deps);
        ArgumentNullException.ThrowIfNull(buildNode);
        if (_checkingBoundary)
        {
            return buildNode();
        }
        ClaimMemo(key);
        if (_memo.TryGetValue(key, out var raw) && raw is ListMemoEntry last && SameKeyList(last.Deps, deps))
        {
            if (_checkBoundariesActive)
            {
                CheckMemoStale(key, last.Node, buildNode);
            }
            KeepMemo(key, last);
            return last.Node;
        }
        var nested = new List<string>();
        _memoNesting.Push(nested);
        UiNode built;
        try
        {
            built = buildNode();
        }
        finally
        {
            _memoNesting.Pop();
        }
        var copy = new object?[deps.Count];
        for (var i = 0; i < deps.Count; i++)
        {
            copy[i] = deps[i];
        }
        _memoNext[key] = new ListMemoEntry(copy, built, nested);
        return built;
    }

    private UiNode MemoValue<TDeps>(string key, in TDeps deps, Func<UiNode> buildNode)
        where TDeps : struct, IEquatable<TDeps>
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(buildNode);
        if (_checkingBoundary)
        {
            return buildNode();
        }
        ClaimMemo(key);
        if (_memo.TryGetValue(key, out var raw) && raw is ValueMemoEntry<TDeps> last && last.Deps.Equals(deps))
        {
            if (_checkBoundariesActive)
            {
                CheckMemoStale(key, last.Node, buildNode);
            }
            KeepMemo(key, last);
            return last.Node;
        }
        var nested = new List<string>();
        _memoNesting.Push(nested);
        UiNode built;
        try
        {
            built = buildNode();
        }
        finally
        {
            _memoNesting.Pop();
        }
        _memoNext[key] = new ValueMemoEntry<TDeps>(deps, built, nested);
        return built;
    }

    /// <summary>Builds when stale, mounts and lays out base tree and all Portals in layer/open order.</summary>
    public IReadOnlyList<LaidOutUiNode> Layout(TextEngine? engine = null)
    {
        Build();
        var (present, dismissals, resized) = LayoutPass(engine);
        if (resized)
        {
            (present, dismissals, _) = LayoutPass(engine);
        }
        State.Sweep(present);
        if (dismissals is not null)
        {
            for (var i = 0; i < dismissals.Count; i++)
            {
                dismissals[i]();
            }
        }
        return _paintListView;
    }

    public (double X, double Y) ScrollPosition(string id)
    {
        var state = State.TryGet<UiScrollState>(id, "scroll", out var s) ? (UiScrollState?)s : null;
        var (x, y) = UiScroll.ScrollAt(state, Time);
        return FindLayout(id) is { } entry ? UiScroll.ClampScroll(entry.ScrollBox, x, y) : (x, y);
    }

    public void ScrollTo(string id, double x, double y, bool smooth = false)
    {
        if (FindLayout(id) is not { } entry)
        {
            return;
        }
        var to = UiScroll.ClampScroll(entry.ScrollBox, x, y);
        var t95 = smooth ? SmoothScrollT95() : 0.0;
        var from = t95 > 0.0 ? ScrollPosition(id) : to;
        State.Set(id, "scroll", new UiScrollState(from.X, from.Y, to.X, to.Y, Time, t95));
        _scrollGeneration++;
    }

    public void ScrollBy(string id, double dx, double dy, bool smooth = false)
    {
        var has = State.TryGet<UiScrollState>(id, "scroll", out var state);
        var (x, y) = smooth && has && state.T95 > 0.0 ? (state.ToX, state.ToY) : ScrollPosition(id);
        ScrollTo(id, x + dx, y + dy, smooth);
    }

    public void ScrollIntoView(string id, UiScrollAlign align = UiScrollAlign.Nearest)
    {
        if (FindLayout(id) is not { } entry)
        {
            return;
        }
        var box = entry.Parent;
        while (box is not null && box.Node.Style?.Overflow != OverflowMode.Scroll)
        {
            box = box.Parent;
        }
        if (box is null)
        {
            return;
        }
        var (sx, sy) = ScrollPosition(box.Id);
        double Along(double offset, double size, double view)
        {
            if (align == UiScrollAlign.Center)
            {
                return offset + size * 0.5 - view * 0.5;
            }
            if (offset < 0.0)
            {
                return offset;
            }
            return Math.Max(0.0, Math.Min(offset, offset + size - view));
        }
        ScrollTo(
            box.Id,
            sx + Along(entry.X - box.X, entry.Width, box.Width),
            sy + Along(entry.Y - box.Y, entry.Height, box.Height));
    }

    public bool Wheel(LaidOutUiNode? target, double x, double y, double dx, double dy, InputModifier modifiers)
    {
        var ctrl = (modifiers & InputModifier.Control) != 0;
        var (wx, wy) = (modifiers & InputModifier.Shift) != 0 && dx == 0.0 ? (dy, 0.0) : (dx, dy);
        var smooth = double.IsInteger(wx) && double.IsInteger(wy) && SmoothScrollT95() > 0.0;
        var mx = -wx * WheelStep;
        var my = -wy * WheelStep;
        var handled = false;
        var stopped = false;
        void Stop() => stopped = true;

        for (var e = target; e is not null; e = e.Parent)
        {
            if (e.Node.OnWheel is { } onWheel)
            {
                onWheel(new UiWheelEvent(e.Id, x, y, dx, dy, modifiers, Stop));
                handled = true;
                if (stopped)
                {
                    return true;
                }
            }
            if (ctrl || e.Node.Style?.Overflow != OverflowMode.Scroll)
            {
                continue;
            }
            var has = State.TryGet<UiScrollState>(e.Id, "scroll", out var state);
            var (bx, by) = smooth && has && state.T95 > 0.0 ? (state.ToX, state.ToY) : ScrollPosition(e.Id);
            var (nx, ny) = UiScroll.ClampScroll(e.ScrollBox, bx + mx, by + my);
            if (nx != bx || ny != by)
            {
                ScrollTo(e.Id, nx, ny, smooth);
                return true;
            }
        }
        return handled;
    }

    public void SetDragPreview(UiNode? node, (double X, double Y) at = default) =>
        _dragPreview = node is null ? null : new DragPreviewRecord(node, at);

    public void ShowTooltip(string? anchor, bool instant = false)
    {
        var was = _tooltip;
        if (anchor is null)
        {
            if (was is null || was.Closing)
            {
                return;
            }
            var fades = _hasPainted && _clocked;
            _tooltip = fades && Motion.Presence(TooltipPortalId, false).Mounted
                ? was with { Closing = true }
                : null;
            return;
        }
        if (was is { Closing: false } && string.Equals(was.Anchor, anchor, StringComparison.Ordinal))
        {
            return;
        }
        var entry = FindLayout(anchor);
        var cut = entry is not null && entry.Node.Tooltip is null ? CutText(entry) : null;
        _tooltip = new TooltipRecord(anchor, Closing: false, cut);
        if (instant)
        {
            Motion.Show(TooltipPortalId);
        }
        else
        {
            Motion.Presence(TooltipPortalId, true);
        }
    }

    public UiTooltip? CutText(LaidOutUiNode entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var text = entry.Node.Text;
        if (text is null || entry.Node.TextInput is not null || _engine is null)
        {
            return null;
        }
        var laid = UiText.LayoutUiText(_engine, text, entry.ContentWidth, Locale);
        return laid.Truncated ? new UiTooltip(text.PlainText) : null;
    }

    public int? VirtualIndexOf(string id) =>
        _virtualIndex.TryGetValue(id, out var idx) ? idx : null;

    /// <summary>Brings an item of a virtual list or grid into view; one in view stays where it is.</summary>
    public void ScrollToIndex(string id, int index, UiScrollAlign align = UiScrollAlign.Nearest)
    {
        if (FindLayout(id) is not { Node.Virtual: { } v } entry) return;
        var (x, y) = ScrollPosition(id);
        var to = GeometryOf(v, entry).Reveal(index, y, align);
        if (to != y) ScrollTo(id, x, to);
    }

    /// <summary>The geometry of <paramref name="v"/> in the box <paramref name="entry"/> last had; none before the first layout.</summary>
    internal static VirtualGeometry GeometryOf(UiVirtual v, LaidOutUiNode? entry) =>
        new(v, entry?.ContentWidth ?? 0.0, entry?.Height ?? 0.0);

    /// <summary>Item <paramref name="index"/> of a virtual list or grid, or <see langword="null"/> while it is not built.</summary>
    internal LaidOutUiNode? VirtualItem(LaidOutUiNode list, int index) =>
        list.Node.Virtual is { } v && _virtualBuilt.TryGetValue(v, out var built) && built.Rows.TryGetValue(index, out var row)
            ? FindLayout($"{list.Id}/{row.Placed.Key}")
            : null;

    /// <summary>Handles a primary press on an overlay scrollbar thumb or track; returns a drag handler when hit.</summary>
    public Action<double, double>? PressScrollbar(double x, double y)
    {
        bool Leaves(int at)
        {
            while (at >= 0 && !Motion.Leaving(_paintList[at].Id)) at = _paintList[at].Parent;
            return at >= 0;
        }
        for (var i = _paintList.Count - 1; i >= _modalFloor; i--)
        {
            var box = _paintList[i];
            if (box.Node.Style?.Overflow != OverflowMode.Scroll || Leaves(i))
            {
                continue;
            }
            if (box.ClipRect is { } clip && !UiNodeHelpers.PointInRect(x, y, clip))
            {
                continue;
            }
            for (var axis = 1; axis >= 0; axis--)
            {
                if (!UiScroll.OnScrollbar(box.ScrollBox, axis, x, y))
                {
                    continue;
                }
                var start = ScrollPosition(box.Id);
                var startAxis = axis == 1 ? start.Y : start.X;
                var thumb = UiScroll.ScrollThumb(box.ScrollBox, axis, startAxis, ScrollbarMetrics.HoverThumb);
                if (thumb is not { } th)
                {
                    continue;
                }
                var at = axis == 1 ? y : x;
                var from = axis == 1 ? th.Rect.Y : th.Rect.X;
                var length = axis == 1 ? th.Rect.Height : th.Rect.Width;
                if (at >= from && at < from + length)
                {
                    var rangePair = UiScroll.ScrollRange(box.ScrollBox);
                    var range = axis == 1 ? rangePair.Y : rangePair.X;
                    var capturedAxis = axis;
                    return (nx, ny) =>
                    {
                        var moved = ((capturedAxis == 1 ? ny : nx) - at) * (range / Math.Max(1.0, th.Travel));
                        var (cx, cy) = ScrollPosition(box.Id);
                        if (capturedAxis == 1)
                        {
                            ScrollTo(box.Id, cx, start.Y + moved);
                        }
                        else
                        {
                            ScrollTo(box.Id, start.X + moved, cy);
                        }
                    };
                }
                var page = (at < from ? -1.0 : 1.0) * (axis == 1 ? box.ScrollBox.Height : box.ScrollBox.Width);
                ScrollBy(box.Id, axis == 0 ? page : 0.0, axis == 1 ? page : 0.0, ScrollT95 > 0.0);
                return static (_, _) => { };
            }
        }
        return null;
    }

    public LaidOutUiNode? FindLayout(string id) =>
        LayoutIndex.TryGetValue(id, out var index) ? _paintListView[index] : null;

    public UiNode? FindNode(string id) =>
        LayoutIndex.TryGetValue(id, out var index) ? NodeAt(index) : null;

    public LaidOutUiNode? FindKey(string key)
    {
        for (var i = 0; i < _paintList.Count; i++)
        {
            if (string.Equals(_paintList[i].Mount.Key, key, StringComparison.Ordinal))
            {
                return _paintListView[i];
            }
        }
        return null;
    }

    public LaidOutUiNode? FindKey(int key) => FindKey(key.ToString(CultureInfo.InvariantCulture));

    /// <summary>Builds, lays out, and paints into <paramref name="list"/> in device pixels when inputs changed.</summary>
    public UiPaintResult Paint(UiInstanceList list, UiPaintTarget target)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(target.Atlas);
        var dw = target.Width;
        var dh = target.Height;
        var s = target.Scale;
        var atlas = target.Atlas;
        var surface = target.Surface;
        var images = target.Images;

        var animating = Motion.Active;
        Motion.BeginFrame(target.Time);
        _clocked = target.Time.HasValue;
        if (target.Time.HasValue)
        {
            Time = target.Time.Value * 1000.0;
        }
        SetViewport(dw / s, dh / s);
        Build();
        var engine = atlas.Engine;
        var layoutKey = new LayoutKey(
            _root,
            Width,
            Height,
            engine,
            Locale,
            engine.Revision,
            _scrollGeneration,
            _dragPreview,
            _tooltip);
        if (_scrollAnimating || !_hasLayoutKey || !_layoutKey.Equals(layoutKey))
        {
            Layout(engine);
        }

        var input = surface?.State;
        var focused = input?.FocusedId is { } fid ? FindLayout(fid) : null;

        // Resolve image sources every frame so cached uploads stay alive and replaced window textures invalidate paint.
        var headerKey = new PaintHeaderKey(
            _layoutGeneration,
            atlas.Generation,
            dw,
            dh,
            s,
            target.Clear ?? UiColor.Transparent,
            surface?.Revision,
            focused is not null && surface is not null ? surface.DisplayTextFor(focused) : null);
        _currentImages.Clear();
        for (var i = 0; i < _paintList.Count; i++)
        {
            if (_paintList[i].Node.Image is { } img)
            {
                _currentImages.Add(images?.Resolve(img.Source));
            }
        }
        var bars = CollectScrollbars(input);
        _currentBars.Clear();
        for (var i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            _currentBars.Add(new ScrollbarKey(_paintList[bar.Index].Id, bar.Axis, bar.Opacity, bar.Hovered));
        }
        if (!animating && _hasPainted && !_paintDroppedGlyphs && ReferenceEquals(_paintedList, list) &&
            _paintedHeader.Equals(headerKey) &&
            SameTextureList(_paintedImages, _currentImages) &&
            SameScrollbarList(_paintedBars, _currentBars))
        {
            _currentImages.Clear();
            // The cached list is drawn again this frame, so its atlas pages must not be evicted by later paints.
            atlas.MarkUsed(list);
            return new UiPaintResult(false);
        }

        list.Reset();
        if (target.Clear is { A: > 0.0 } clear)
        {
            list.Rect(new DeviceRect(0.0, 0.0, dw, dh), Radii.Zero, clear);
        }
        var dropped = atlas.Dropped;
        list.Viewport = (dw, dh);
        try
        {
            PaintInto(list, s, atlas, surface, images, bars);
        }
        finally
        {
            list.Viewport = null;
        }
        // Glyphs the full atlas dropped are retried by repainting next frame, asked for once so a full atlas does not spin.
        var retried = _paintDroppedGlyphs;
        _paintDroppedGlyphs = atlas.Dropped != dropped;
        _paintedList = list;
        _paintedHeader = headerKey;
        (_paintedImages, _currentImages) = (_currentImages, _paintedImages);
        _currentImages.Clear();
        (_paintedBars, _currentBars) = (_currentBars, _paintedBars);
        _currentBars.Clear();
        _hasPainted = true;
        return new UiPaintResult(true, Retry: _paintDroppedGlyphs && !retried);
    }

    private double SmoothScrollT95() =>
        _clocked && Motion.Tokens.Hover.T95Ms > 0.0 ? ScrollT95 : 0.0;

    private IReadOnlyList<UiNode> VirtualRows(UiNode node, UiVirtual v, string id)
    {
        var pad = Icicle.UI.Layout.ResolveEdges(node.Style?.Padding);
        var geometry = GeometryOf(v, FindLayout(id));
        var columns = geometry.Columns;
        var extent = geometry.Extent;
        var (first, end) = geometry.RowsAt(ScrollPosition(id).Y);

        if (!_virtualBuilt.TryGetValue(v, out var built) || built.Columns != columns)
        {
            built = new VirtualCache(columns);
            _virtualBuilt.AddOrUpdate(v, built);
        }
        var rows = new Dictionary<int, VirtualRow>();
        var result = new List<UiNode>(1 + Math.Max(0, (end - first) * columns) + (node.Children?.Count ?? 0))
        {
            new()
            {
                Key = "virtual:extent",
                Style = new UiStyle
                {
                    Width = extent.Width,
                    Height = extent.Height,
                    FlexShrink = 0.0,
                },
            },
        };

        for (var row = first; row < end; row++)
        {
            for (var col = 0; col < columns; col++)
            {
                var index = row * columns + col;
                if (index >= v.Count)
                {
                    break;
                }
                if (!built.Rows.TryGetValue(index, out var shown))
                {
                    var item = BuildItem(v, index);
                    var itemStyle = item.Style ?? UiStyle.Empty;
                    var key = item.Key ?? index.ToString(CultureInfo.InvariantCulture);
                    var placedStyle = v.CellWidth.HasValue
                        ? itemStyle with
                        {
                            Position = PositionMode.Absolute,
                            Top = pad.Top + row * geometry.RowPitch,
                            Height = v.RowHeight,
                            Left = pad.Left + col * geometry.ColumnPitch,
                            Width = v.CellWidth.Value,
                        }
                        : itemStyle with
                        {
                            Position = PositionMode.Absolute,
                            Top = pad.Top + row * geometry.RowPitch,
                            Height = v.RowHeight,
                            Left = pad.Left,
                            Right = pad.Right,
                        };
                    shown = new VirtualRow(item, item with { Key = key, Style = placedStyle });
                }
                rows[index] = shown;
                _virtualIndex[$"{id}/{shown.Placed.Key}"] = index;
                result.Add(shown.Placed);
            }
        }
        built.Rows = rows;
        _virtualSizes.Add((id, geometry.Width, geometry.Height, pad.Left + pad.Right));
        if (node.Children is not null)
        {
            for (var i = 0; i < node.Children.Count; i++)
            {
                result.Add(node.Children[i]);
            }
        }
        return result;
    }

    private (HashSet<string> Present, List<Action>? Dismissals, bool Resized) LayoutPass(TextEngine? engine)
    {
        _virtualSizes.Clear();
        _virtualIndex.Clear();
        var present = _presentScratch;
        present.Clear();
        var portals = _portalsScratch;
        portals.Clear();
        try
        {
        var measuredBy = new MountsKey(engine, engine?.Revision, Locale);
        if (!_hasMountsFor || !_mountsFor.Equals(measuredBy))
        {
            _mounts = new ConditionalWeakTable<UiNode, MountRecord>();
            _mountsFor = measuredBy;
            _hasMountsFor = true;
        }
        var mounts = _mounts;

        void Visit(Mounted m)
        {
            present.Add(m.Id);
            for (var i = 0; i < m.Children.Count; i++)
            {
                Visit(m.Children[i]);
            }
        }

        var dynamic = 0;
        Mounted Mount(UiNode node, string id, string key, bool hidden)
        {
            if (mounts.TryGetValue(node, out var last)
                && string.Equals(last.Id, id, StringComparison.Ordinal)
                && last.Hidden == hidden
                && !last.Dynamic)
            {
                for (var i = 0; i < last.Portals.Length; i++)
                {
                    portals.Add(last.Portals[i]);
                }
                return last.Mounted;
            }
            var firstPortal = portals.Count;
            var dynamicBefore = dynamic;
            var childrenHidden = hidden || node.Visible == false;
            if (node.Virtual is not null)
            {
                dynamic++;
            }
            var content = node.Virtual is not null
                ? VirtualRows(node, node.Virtual, id)
                : node.Children;
            IReadOnlyList<Mounted> children;
            IReadOnlyList<LayoutNode> layoutChildren;
            if (content is null || content.Count == 0)
            {
                children = Array.Empty<Mounted>();
                layoutChildren = Array.Empty<LayoutNode>();
            }
            else
            {
                var childList = new List<Mounted>(content.Count);
                var layoutList = new List<LayoutNode>(content.Count);
                var seen = content.Count > 1 ? new HashSet<string>(content.Count, StringComparer.Ordinal) : null;
                for (var i = 0; i < content.Count; i++)
                {
                    var child = content[i];
                    var childKey = child.Key ?? i.ToString(CultureInfo.InvariantCulture);
                    if (seen is not null && !seen.Add(childKey))
                    {
                        throw new InvalidOperationException($"Duplicate UI key \"{childKey}\" under \"{id}\"");
                    }
                    var childId = $"{id}/{childKey}";
                    if (child.Portal is not null && !childrenHidden)
                    {
                        // Reserve slot so outer Portals stay ahead of inner ones in tree order.
                        var slot = portals.Count;
                        portals.Add(null!);
                        portals[slot] = Mount(child, childId, childKey, hidden: false);
                    }
                    else
                    {
                        var mountedChild = Mount(child, childId, childKey, childrenHidden);
                        childList.Add(mountedChild);
                        layoutList.Add(mountedChild.LayoutNode);
                    }
                }
                children = childList.Count == 0 ? Array.Empty<Mounted>() : childList;
                layoutChildren = layoutList.Count == 0 ? Array.Empty<LayoutNode>() : layoutList;
            }
            var text = TextOf(node);
            var iconSize = node.Icon?.Size;
            LayoutMeasure? measure = null;
            if (children.Count == 0)
            {
                if (text is not null)
                {
                    measure = engine is not null
                        ? UiText.UiTextMeasure(engine, text, Locale)
                        : (_, _) => EstimateText(text);
                }
                else if (iconSize.HasValue)
                {
                    var sz = (double)iconSize.Value;
                    measure = (_, _) => (sz, sz);
                }
            }
            var layoutStyle = iconSize.HasValue
                ? (node.Style ?? UiStyle.Empty).ToLayoutStyle(forceNoShrink: true)
                : node.Style?.ToLayoutStyle();
            var layoutNode = new LayoutNode
            {
                Id = id,
                Style = layoutStyle,
                Measure = measure,
                Children = layoutChildren,
                Visible = node.Visible != false,
            };
            var mounted = new Mounted
            {
                Ui = node,
                Id = id,
                Key = key,
                LayoutNode = layoutNode,
                Children = children,
            };
            var sliceCount = portals.Count - firstPortal;
            var slice = sliceCount == 0 ? [] : portals.GetRange(firstPortal, sliceCount).ToArray();
            mounts.AddOrUpdate(node, new MountRecord(id, hidden, mounted, slice, dynamic != dynamicBefore));
            return mounted;
        }

        var rootKey = _root.Key ?? "root";
        var baseMounted = Mount(_root, rootKey, rootKey, hidden: false);

        if (_dragPreview is { } preview)
        {
            var at = (preview.At.X + 12.0, preview.At.Y + 12.0);
            var holder = new UiNode
            {
                Key = DragPreviewPortalId,
                PointerEvents = UiPointerEvents.None,
                Portal = new UiPortal(
                    UiLayer.Drag,
                    Anchor: new UiPortalAnchor(at, UiPlacement.BottomStart, Offset: 0.0, Flip: false)),
                Children = [preview.Node],
            };
            portals.Add(Mount(holder, DragPreviewPortalId, DragPreviewPortalId, hidden: false));
        }

        if (_tooltip is { } tip && TooltipView is not null)
        {
            var targetMounted = MountedById(baseMounted, tip.Anchor) ?? MountedById(portals, tip.Anchor);
            var anchored = targetMounted is not null ? targetMounted.Ui.Tooltip ?? tip.Cut : null;
            if (anchored is not null)
            {
                var holder = new UiNode
                {
                    Key = TooltipPortalId,
                    PointerEvents = UiPointerEvents.None,
                    Presence = UiPresenceMode.Fade,
                    Portal = new UiPortal(
                        UiLayer.Tooltip,
                        Anchor: new UiPortalAnchor(tip.Anchor, anchored.Placement ?? UiPlacement.Bottom, Offset: 8.0)),
                    Children = [TooltipView(anchored)],
                };
                portals.Add(Mount(holder, TooltipPortalId, TooltipPortalId, hidden: false));
            }
        }

        // State survives hidden nodes, so only walk the mounted tree when something needs sweeping.
        if (State.HasEntries || portals.Count != 0 || _portalOpened.Count != 0 || _dismissed.Count != 0)
        {
            Visit(baseMounted);
            foreach (var portal in portals) Visit(portal);
        }

        for (var i = 0; i < portals.Count; i++)
        {
            var pid = portals[i].Id;
            if (!_portalOpened.ContainsKey(pid))
            {
                _portalOpened[pid] = _portalSeq++;
            }
        }
        PruneMissing(_portalOpened, present);
        PruneMissing(_dismissed, present);

        portals.Sort((a, b) =>
        {
            var la = (int)(a.Ui.Portal?.Layer ?? UiLayer.Base);
            var lb = (int)(b.Ui.Portal?.Layer ?? UiLayer.Base);
            var cmp = la.CompareTo(lb);
            if (cmp != 0)
            {
                return cmp;
            }
            return _portalOpened.GetValueOrDefault(a.Id).CompareTo(_portalOpened.GetValueOrDefault(b.Id));
        });

        // Double-buffered so the prior PaintList snapshot and _byId remain intact until Collect succeeds.
        var flat = _paintListBack;
        flat.Clear();
        flat.EnsureCapacity(_paintList.Count);
        var byId = _byIdBack;
        byId.Clear();
        var indexDuringLayout = portals.Count != 0 || _virtualSizes.Count != 0;
        var modalFloor = 0;
        var animating = false;

        void Collect(
            Mounted m,
            ComputedLayout box,
            int parent,
            UiLayer layer,
            double parentOpacity,
            double dx = 0.0,
            double dy = 0.0,
            LayoutRect? clip = null)
        {
            if (m.Ui.Visible == false)
            {
                return;
            }
            var opacity = parentOpacity * (m.Ui.Style?.Opacity ?? 1.0);
            var x = box.X - dx;
            var y = box.Y - dy;
            var overflow = m.Ui.Style?.Overflow ?? OverflowMode.Visible;
            var ownClip = overflow == OverflowMode.Visible
                ? clip
                : Icicle.UI.Layout.IntersectRects(clip, new LayoutRect(x, y, box.Width, box.Height));
            var scrollBox = dx == 0.0 && dy == 0.0
                ? box
                : new ComputedLayout
                {
                    Node = box.Node,
                    X = x,
                    Y = y,
                    Width = box.Width,
                    Height = box.Height,
                    ContentX = box.ContentX - dx,
                    ContentY = box.ContentY - dy,
                    ContentWidth = box.ContentWidth,
                    ContentHeight = box.ContentHeight,
                    ScrollWidth = box.ScrollWidth,
                    ScrollHeight = box.ScrollHeight,
                    ClipRect = ownClip,
                    Children = box.Children,
                };
            var index = flat.Count;
            flat.Add(new LayoutRow(m, scrollBox, parent, layer, opacity, ownClip));
            if (indexDuringLayout) byId[m.Id] = index;
            var sx = 0.0;
            var sy = 0.0;
            if (overflow == OverflowMode.Scroll)
            {
                var has = State.TryGet<UiScrollState>(m.Id, "scroll", out var st);
                var at = UiScroll.ScrollAt(has ? st : null, Time);
                if (has && (at.X != st.ToX || at.Y != st.ToY))
                {
                    animating = true;
                }
                (sx, sy) = UiScroll.ClampScroll(scrollBox, at.X, at.Y);
            }
            for (var i = 0; i < m.Children.Count && i < box.Children.Count; i++)
            {
                Collect(m.Children[i], box.Children[i], index, layer, opacity, dx + sx, dy + sy, ownClip);
            }
        }

        Collect(baseMounted, Icicle.UI.Layout.ComputeLayout(baseMounted.LayoutNode, Width, Height), -1, UiLayer.Base, 1.0);

        List<Action>? dismissals = null;
        var vw = Width;
        var vh = Height;

        ComputedLayout InWindow(Mounted m, Func<LayoutStyle, LayoutStyle> overrideStyle)
        {
            var baseStyle = m.LayoutNode.Style ?? LayoutStyle.Empty;
            var lifted = new LayoutNode
            {
                Id = m.Id,
                Style = overrideStyle(baseStyle) with { Position = PositionMode.Absolute },
                Measure = m.LayoutNode.Measure,
                Children = m.LayoutNode.Children,
                Visible = m.LayoutNode.Visible,
            };
            var frame = new LayoutNode
            {
                Style = new LayoutStyle { Width = vw, Height = vh },
                Children = [lifted],
            };
            return Icicle.UI.Layout.ComputeLayout(frame, vw, vh).Children[0];
        }

        static DimensionValue CapDim(DimensionValue? own, double room) =>
            own is { Kind: DimensionKind.Pixels } p ? Math.Min(p.Value, room) : room;

        for (var i = 0; i < portals.Count; i++)
        {
            var portal = portals[i];
            var spec = portal.Ui.Portal!;
            ComputedLayout box;
            if (spec.Anchor is { } anchor)
            {
                LayoutRect? anchorRect;
                if (anchor.To.IsNode)
                {
                    anchorRect = byId.TryGetValue(anchor.To.NodeId!, out var found) ? flat[found].Rect : null;
                }
                else
                {
                    anchorRect = new LayoutRect(anchor.To.Point.X, anchor.To.Point.Y, 0.0, 0.0);
                }
                if (anchorRect is not { } rect)
                {
                    if (_dismissed.Add(portal.Id) && spec.OnDismiss is { } onDismiss)
                    {
                        (dismissals ??= []).Add(() => onDismiss(UiDismissReason.Anchor));
                    }
                    continue;
                }
                _dismissed.Remove(portal.Id);
                var shift = anchor.Shift;
                var maxW = Math.Max(0.0, vw - shift * 2.0);
                var maxH = Math.Max(0.0, vh - shift * 2.0);
                var measured = InWindow(portal, s => s with
                {
                    Left = 0.0,
                    Top = 0.0,
                    MaxWidth = CapDim(s.MaxWidth, maxW),
                    MaxHeight = CapDim(s.MaxHeight, maxH),
                    Width = anchor.MatchAnchorWidth ? rect.Width : s.Width,
                });
                var (left, top) = PlacePortal(
                    rect,
                    measured.Width,
                    measured.Height,
                    vw,
                    vh,
                    anchor.Placement,
                    anchor.Offset,
                    anchor.Flip,
                    shift);
                box = InWindow(portal, s => s with
                {
                    Left = left,
                    Top = top,
                    MaxWidth = CapDim(s.MaxWidth, maxW),
                    MaxHeight = CapDim(s.MaxHeight, maxH),
                    Width = measured.Width,
                    Height = measured.Height,
                });
            }
            else
            {
                box = InWindow(portal, static s => s);
            }
            if (spec.Modal && portal.Ui.Visible != false && !Motion.Leaving(portal.Id))
            {
                modalFloor = flat.Count;
            }
            Collect(portal, box, -1, spec.Layer, 1.0);
        }

        (_paintList, _paintListBack) = (flat, _paintList);
        (_byId, _byIdBack) = (byId, _byId);
        // Fresh wrapper identity preserves ReferenceEquals change detection (e.g. UiSurface.Update) without reallocating backing lists.
        _paintListView = new LayoutView(flat);
        _modalFloor = modalFloor;
        _layoutKey = new LayoutKey(
            _root,
            Width,
            Height,
            engine,
            Locale,
            engine?.Revision,
            _scrollGeneration,
            _dragPreview,
            _tooltip);
        _hasLayoutKey = true;
        _engine = engine;
        _scrollAnimating = animating;
        _layoutGeneration++;

        var resized = false;
        for (var i = 0; i < _virtualSizes.Count; i++)
        {
            var (id, viewW, viewH, padH) = _virtualSizes[i];
            if (!byId.TryGetValue(id, out var index)) continue;
            var box = flat[index].ScrollBox;
            if (Math.Max(0.0, box.Width - padH) != viewW || box.Height != viewH)
            {
                resized = true;
                break;
            }
        }
        return (present, dismissals, resized);
        }
        finally
        {
            portals.Clear();
        }
    }

    private List<ScrollbarDraw> CollectScrollbars(UiInputState? input)
    {
        var bars = _scrollbarScratch;
        bars.Clear();
        var now = Time;
        var px = input?.PointerX ?? double.NaN;
        var py = input?.PointerY ?? double.NaN;
        var fade = Motion.Tokens.Exit.DurationMs;
        for (var i = 0; i < _paintList.Count; i++)
        {
            var entry = _paintList[i];
            if (entry.Node.Style?.Overflow != OverflowMode.Scroll)
            {
                continue;
            }
            var (rx, ry) = UiScroll.ScrollRange(entry.ScrollBox);
            if (rx <= 0.0 && ry <= 0.0)
            {
                continue;
            }
            var over = UiNodeHelpers.PointInRect(px, py, entry.Rect)
                && (entry.ClipRect is null || UiNodeHelpers.PointInRect(px, py, entry.ClipRect.Value));
            if (over)
            {
                State.Set(entry.Id, "scrollbarSeen", now);
            }
            var seen = State.TryGet<double>(entry.Id, "scrollbarSeen", out var sv) ? sv : double.NegativeInfinity;
            var scrolled = State.TryGet<UiScrollState>(entry.Id, "scroll", out var st) ? st.T0 : double.NegativeInfinity;
            var age = now - Math.Max(seen, scrolled) - ScrollbarMetrics.Linger;
            var opacity = age <= 0.0 ? 1.0 : fade > 0.0 ? Math.Max(0.0, 1.0 - age / fade) : 0.0;
            if (opacity <= 0.0)
            {
                continue;
            }
            if (ry > 0.0)
            {
                bars.Add(new ScrollbarDraw(i, 1, opacity, UiScroll.OnScrollbar(entry.ScrollBox, 1, px, py)));
            }
            if (rx > 0.0)
            {
                bars.Add(new ScrollbarDraw(i, 0, opacity, UiScroll.OnScrollbar(entry.ScrollBox, 0, px, py)));
            }
        }
        return bars;
    }

    private void PaintInto(
        UiInstanceList list,
        double s,
        GlyphAtlas atlas,
        UiSurface? surface,
        IUiImageResolver? images,
        List<ScrollbarDraw> bars)
    {
        var input = surface?.State;
        var outlines = _paintOutlines;
        var barsOf = _paintBarsOf;
        var open = _paintOpen;
        var hoverLambda = Motion.Tokens.Hover.Lambda;
        var pressLambda = Motion.Tokens.Press.Lambda;
        var layoutSpring = Motion.Tokens.Layout;

        try
        {
        double? LambdaOf(in LayoutRow entry)
        {
            var mode = entry.Node.Transition ?? (UiNodeHelpers.IsInteractive(entry.Node) ? UiTransitionMode.Auto : UiTransitionMode.None);
            if (mode == UiTransitionMode.None)
            {
                return null;
            }
            return string.Equals(input?.ActiveId, entry.Id, StringComparison.Ordinal) ? pressLambda : hoverLambda;
        }

        UiStyle StyleOf(in LayoutRow entry, double? transition)
        {
            var style = entry.Node.Style ?? UiStyle.Empty;
            if (entry.Node.Variants is { } v && input is not null && entry.Node.States?.Disabled != true)
            {
                var id = entry.Id;
                if (v.Hover is not null && input.Hovered.Contains(id)) style = style.WithPaint(v.Hover);
                if (v.Press is not null && string.Equals(input.ActiveId, id, StringComparison.Ordinal)) style = style.WithPaint(v.Press);
                if (v.DropTarget is not null && string.Equals(input.Drag?.TargetId, id, StringComparison.Ordinal)) style = style.WithPaint(v.DropTarget);
                if (v.FocusVisible is not null && input.FocusVisible && string.Equals(input.FocusedId, id, StringComparison.Ordinal))
                {
                    style = style.WithPaint(v.FocusVisible);
                }
            }
            if (transition is { } lambda)
            {
                var ring = Motion.DampColor(entry.Id, "outline", style.Outline?.Color, lambda);
                UiFill? bg = style.Background;
                var bgChanged = false;
                if (style.Background is { IsGradient: false } solid)
                {
                    var dampedBg = Motion.DampColor(entry.Id, "background", solid.Color, lambda);
                    if (dampedBg is { } dc)
                    {
                        if (!dc.Equals(solid.Color))
                        {
                            bg = dc;
                            bgChanged = true;
                        }
                    }
                    else
                    {
                        bg = null;
                        bgChanged = true;
                    }
                }
                UiBorder? border = style.Border;
                var borderChanged = false;
                if (style.Border is { } b)
                {
                    var dampedBorder = Motion.DampColor(entry.Id, "border", b.Color, lambda) ?? b.Color;
                    if (!dampedBorder.Equals(b.Color))
                    {
                        border = b with { Color = dampedBorder };
                        borderChanged = true;
                    }
                }
                UiOutline? outline = style.Outline;
                var outlineChanged = false;
                if (style.Outline is { } o)
                {
                    if (ring is { } rc)
                    {
                        if (!rc.Equals(o.Color))
                        {
                            outline = o with { Color = rc };
                            outlineChanged = true;
                        }
                    }
                    else
                    {
                        outline = null;
                        outlineChanged = true;
                    }
                }
                var baseOpacity = style.Opacity ?? 1.0;
                var dampedOpacity = Motion.Damp(entry.Id, "opacity", baseOpacity, lambda);
                var opacityChanged = !DoubleBitsEqual(dampedOpacity, baseOpacity);
                if (bgChanged || borderChanged || outlineChanged || opacityChanged)
                {
                    style = style with
                    {
                        Background = bg,
                        Border = border,
                        Opacity = opacityChanged ? dampedOpacity : style.Opacity,
                        Outline = outline,
                    };
                }
            }
            return style;
        }

        ClipState ChildClip(ComputedLayout at, UiStyle style, UiTextInput? field, ClipState outer)
        {
            if (style.Overflow is OverflowMode.Clip or OverflowMode.Scroll || (field is not null && !field.Multiline))
            {
                var rect = UiPaint.SnapRect(at.X, at.Y, at.Width, at.Height, s);
                var bw = SnapSides(style.Border?.Widths, s);
                var radii = UiPaint.FitRadii(ScaleRadii(style.Radius, s), rect.Width, rect.Height);
                var inner = new Radii(
                    Math.Max(0.0, radii.TopLeft - Math.Max(bw.Top, bw.Left)),
                    Math.Max(0.0, radii.TopRight - Math.Max(bw.Top, bw.Right)),
                    Math.Max(0.0, radii.BottomRight - Math.Max(bw.Bottom, bw.Right)),
                    Math.Max(0.0, radii.BottomLeft - Math.Max(bw.Bottom, bw.Left)));
                var clip = UiPaint.IntersectClip(
                    outer.Clip,
                    new DeviceRect(rect.X + bw.Left, rect.Y + bw.Top, rect.Width - bw.Left - bw.Right, rect.Height - bw.Top - bw.Bottom),
                    inner);
                return new ClipState(list.Clip(clip), clip);
            }
            return outer;
        }

        for (var i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            if (!barsOf.TryGetValue(bar.Index, out var bucket))
            {
                bucket = _barBucketPool.Count > 0 ? _barBucketPool.Pop() : [];
                barsOf[bar.Index] = bucket;
            }
            bucket.Add(bar);
        }

        void PaintBars(in PaintParent parent)
        {
            var opacity = parent.Opacity;
            if (opacity <= 0.0 || !barsOf.TryGetValue(parent.Index, out var bucket))
            {
                return;
            }
            var baseColor = parent.Style.ScrollbarColor ?? DefaultScrollbarColor;
            var clip = parent.Clip.Index;
            var targetBox = parent.Placed;
            foreach (var bar in bucket)
            {
                var width = bar.Hovered ? ScrollbarMetrics.HoverThumb : ScrollbarMetrics.Thumb;
                var posPair = ScrollPosition(_paintList[parent.Index].Id);
                var pos = bar.Axis == 1 ? posPair.Y : posPair.X;
                var thumb = UiScroll.ScrollThumb(targetBox, bar.Axis, pos, width);
                if (thumb is not { } th)
                {
                    continue;
                }
                var r = width * s * 0.5;
                list.Rect(
                    UiPaint.SnapRect(th.Rect.X, th.Rect.Y, th.Rect.Width, th.Rect.Height, s),
                    Radii.All(r),
                    WithOpacity(baseColor, opacity * bar.Opacity),
                    clip);
            }
        }

        // Layout emits each subtree in preorder. Only its ancestors still supply inherited paint state.
        var currentLayer = UiLayer.Base;
        for (var i = 0; i < _paintList.Count; i++)
        {
            var row = _paintList[i];
            var item = row.ScrollBox;
            PaintParent parent;
            while (open.TryPeek(out parent) && parent.Index != row.Parent)
            {
                open.Pop();
                if (bars.Count != 0) PaintBars(parent);
            }
            if (row.Layer != currentLayer)
            {
                FlushOutlines(outlines);
                currentLayer = row.Layer;
            }
            var lambda = LambdaOf(row);
            var own = StyleOf(row, lambda);
            var opacity = (row.Parent < 0 ? 1.0 : parent.Opacity) * (own.Opacity ?? 1.0);
            var dx = parent.Dx;
            var dy = parent.Dy;
            var width = item.Width;
            var height = item.Height;
            var node = row.Node;
            if (node.Presence is { } presenceMode)
            {
                var shown = Motion.Presence(row.Id).Value;
                opacity *= shown;
                if (presenceMode == UiPresenceMode.FadeSlide)
                {
                    var slide = (1.0 - shown) * 4.0;
                    var side = SideOf(node.Portal?.Anchor?.Placement ?? UiPlacement.Bottom);
                    if (side == PlacementSide.Bottom) dy -= slide;
                    else if (side == PlacementSide.Top) dy += slide;
                    else if (side == PlacementSide.Right) dx -= slide;
                    else dx += slide;
                }
            }
            if (node.LayoutTransition)
            {
                var eps = 0.01 / s;
                dx += Motion.Spring(row.Id, "x", item.X, layoutSpring, eps) - item.X;
                dy += Motion.Spring(row.Id, "y", item.Y, layoutSpring, eps) - item.Y;
                width = Motion.Spring(row.Id, "width", width, layoutSpring, eps);
                height = Motion.Spring(row.Id, "height", height, layoutSpring, eps);
            }
            var moved = dx == 0.0 && dy == 0.0 && width == item.Width && height == item.Height
                ? item
                : new ComputedLayout
                {
                    Node = item.Node,
                    X = item.X + dx,
                    Y = item.Y + dy,
                    Width = width,
                    Height = height,
                    ContentX = item.ContentX + dx,
                    ContentY = item.ContentY + dy,
                    ContentWidth = item.ContentWidth,
                    ContentHeight = item.ContentHeight,
                    ScrollWidth = item.ScrollWidth,
                    ScrollHeight = item.ScrollHeight,
                    ClipRect = row.ClipRect,
                    Children = item.Children,
                };
            var inherited = own.Color ?? (row.Parent < 0 ? UiColor.White : parent.Color);
            var color = lambda.HasValue
                ? Motion.DampColor(row.Id, "color", inherited, lambda.Value) ?? inherited
                : inherited;
            var keep = (i + 1 < _paintList.Count && _paintList[i + 1].Parent == i)
                || (bars.Count != 0 && barsOf.ContainsKey(i));
            var clip = opacity > 0.0 && (keep || node.TextInput is not null)
                ? ChildClip(moved, own, node.TextInput, parent.Clip) : parent.Clip;
            if (opacity > 0.0)
            {
                var parentClip = parent.Clip.Index;
                var textClip = node.TextInput is not null ? clip.Index : parentClip;
                PaintNode(list, atlas, surface, images, input, s, i, moved, own, color, opacity, parentClip, textClip, outlines);
            }
            if (keep)
            {
                open.Push(new PaintParent(i, moved, own, opacity, color, dx, dy, clip));
            }
        }
        while (open.TryPop(out var remaining)) PaintBars(remaining);
        FlushOutlines(outlines);
        }
        finally
        {
            outlines.Clear();
            open.Clear();
            foreach (var bucket in barsOf.Values)
            {
                bucket.Clear();
                _barBucketPool.Push(bucket);
            }
            barsOf.Clear();
            bars.Clear();
        }
    }

    private void PaintNode(
        UiInstanceList list,
        GlyphAtlas atlas,
        UiSurface? surface,
        IUiImageResolver? images,
        UiInputState? input,
        double s,
        int index,
        ComputedLayout item,
        UiStyle style,
        UiColor effectiveColor,
        double opacity,
        int clip,
        int textClip,
        List<Action> outlines)
    {
        var row = _paintList[index];
        var node = row.Node;
        var box = UiPaint.SnapRect(item.X, item.Y, item.Width, item.Height, s);
        var radii = UiPaint.FitRadii(ScaleRadii(style.Radius, s), box.Width, box.Height);
        var focused = string.Equals(input?.FocusedId, row.Id, StringComparison.Ordinal);

        var background = style.Background;
        var borderWidths = SnapSides(style.Border?.Widths, s);
        UiBorder? border = borderWidths.HasAnyPositive
            ? new UiBorder(borderWidths, WithOpacity(style.Border?.Color ?? UiColor.Transparent, opacity))
            : null;

        List<DeviceShadow>? insets = null;
        if (style.Shadows is { Count: > 0 } shadowList)
        {
            for (var i = 0; i < shadowList.Count; i++)
            {
                var sh = UiPaint.SnapShadow(shadowList[i] with { Color = WithOpacity(shadowList[i].Color, opacity) }, s);
                if (!sh.Inset)
                {
                    list.Shadow(box, radii, sh, clip);
                }
                else
                {
                    insets ??= [];
                    insets.Add(sh);
                }
            }
        }

        var backdropBlur = (style.BackdropBlur ?? 0.0) * s;
        if (backdropBlur > 0.0)
        {
            list.Backdrop(box, radii, backdropBlur, clip, opacity);
        }
        if (insets is not null)
        {
            if (background is { } bg)
            {
                list.Rect(box, radii, FillOpacity(bg, opacity), clip);
            }
            for (var i = 0; i < insets.Count; i++)
            {
                list.Shadow(box, radii, insets[i], clip);
            }
            if (border is not null)
            {
                list.Rect(box, radii, UiColor.Transparent, clip, border);
            }
        }
        else if (background is not null || border is not null)
        {
            list.Rect(box, radii, FillOpacity(background ?? UiColor.Transparent, opacity), clip, border);
        }

        if (node.Image is { } image && images?.Resolve(image.Source) is { } texture)
        {
            var ns = image.NineSlice;
            var fitted = ns.HasValue
                ? new FittedImage(box, Sides.UnitUv, false)
                : UiImageCache.FitImage(box, texture.Width, texture.Height, image.Fit);
            var nearest = image.Sampling == UiImageSampling.Nearest
                || (image.Sampling == UiImageSampling.Auto && fitted.TexelExact);
            var opaque = image.Opaque || image.Source.WindowTexture.HasValue;
            var flags = (nearest ? UiImageFlag.Nearest : UiImageFlag.None)
                | (opaque ? UiImageFlag.Opaque : UiImageFlag.None)
                | (ns.HasValue ? UiImageFlag.NineSlice : UiImageFlag.None);
            list.Image(fitted.Rect, texture, new UiImageInstance(
                Radii: UiPaint.FitRadii(radii, fitted.Rect.Width, fitted.Rect.Height),
                Uv: fitted.Uv,
                Tint: WithOpacity(image.Tint ?? UiColor.White, opacity),
                Clip: clip,
                Flags: flags,
                NineSlice: ns is { } slice ? new Sides(slice.Top, slice.Right, slice.Bottom, slice.Left) : null,
                Size: ns is { } sz ? (sz.TexWidth ?? texture.Width, sz.TexHeight ?? texture.Height) : null));
        }

        if (style.Outline is { } o)
        {
            // Keep closure captures block-scoped so Release Roslyn does not hoist a display class onto every PaintNode call.
            var outlineList = list;
            var outlineClip = clip;
            var w = UiPaint.SnapStroke(o.Width, s);
            var ring = UiPaint.OutlineRect(box, radii, w, UiPaint.JsRound(o.Offset * s));
            var ringColor = WithOpacity(o.Color, opacity);
            outlines.Add(() => outlineList.Rect(ring.Rect, ring.Radii, UiColor.Transparent, outlineClip, new UiBorder(Sides.All(w), ringColor)));
        }

        var strokeColor = WithOpacity(effectiveColor, opacity);
        if (node.VectorPaths is { Count: > 0 } strokes)
        {
            for (var k = 0; k < strokes.Count; k++)
            {
                var stroke = strokes[k];
                var pts = stroke.Points;
                if (pts.Count < 2)
                {
                    continue;
                }
                var width = UiPaint.SnapStroke(stroke.Width ?? 1.5, s);
                var color = stroke.Color is { } sc ? WithOpacity(sc, opacity) : strokeColor;
                if (stroke.Curve == UiStrokeCurve.Quadratic)
                {
                    for (var i = 0; i + 2 < pts.Count; i += 2)
                    {
                        list.Bezier(
                            new DevicePoint((item.X + pts[i].X) * s, (item.Y + pts[i].Y) * s),
                            new DevicePoint((item.X + pts[i + 1].X) * s, (item.Y + pts[i + 1].Y) * s),
                            new DevicePoint((item.X + pts[i + 2].X) * s, (item.Y + pts[i + 2].Y) * s),
                            width,
                            color,
                            clip);
                    }
                    continue;
                }
                var count = stroke.Closed ? pts.Count : pts.Count - 1;
                for (var i = 0; i < count; i++)
                {
                    var a = pts[i];
                    var b = pts[(i + 1) % pts.Count];
                    var (p0, p1) = UiPaint.SnapLine(
                        new DevicePoint(item.X + a.X, item.Y + a.Y),
                        new DevicePoint(item.X + b.X, item.Y + b.Y),
                        width,
                        s);
                    list.Segment(p0, p1, width, color, clip, stroke.Cap != UiStrokeCap.Butt);
                }
            }
        }

        if (node.Icon is { } icon)
        {
            var p = UiPaint.JsRound(icon.Size * s);
            var (inst, glyph) = IconGlyph(atlas.Engine, icon);
            if (atlas.Glyph(inst, glyph, (int)(p * 64.0), 0) is { Width: > 0 } entry)
            {
                var gx = box.X + Math.Floor((box.Width - p) * 0.5) + entry.Left;
                var gy = box.Y + Math.Floor((box.Height - p) * 0.5) + p - entry.Top;
                list.Glyph(
                    new DeviceRect(gx, gy, entry.Width, entry.Height),
                    new Sides(entry.X, entry.Y, entry.X + entry.Width, entry.Y + entry.Height),
                    strokeColor,
                    clip,
                    entry.Page);
            }
        }

        if (node.Text is not null || node.TextInput is not null)
        {
            PaintText(list, atlas, surface, input, s, index, item, effectiveColor, textClip, opacity, focused);
        }
    }

    // Icon instance and glyph ids depend only on the icon and the loaded faces, so repaints skip the locked engine calls.
    private (int Instance, int Glyph) IconGlyph(TextEngine engine, UiIcon icon)
    {
        var revision = engine.Revision;
        if (!ReferenceEquals(_iconEngine, engine) || _iconRevision != revision)
        {
            _iconGlyphs.Clear();
            _iconEngine = engine;
            _iconRevision = revision;
        }
        if (!_iconGlyphs.TryGetValue(icon, out var hit))
        {
            var inst = engine.Primary(new ShapeStyle("icon", icon.Size));
            hit = (inst, engine.GlyphFor(inst, (uint)UiIcons.IconCodePoint(icon.Name, icon.Size)));
            _iconGlyphs[icon] = hit;
        }
        return hit;
    }

    private void PaintText(
        UiInstanceList list,
        GlyphAtlas atlas,
        UiSurface? surface,
        UiInputState? input,
        double s,
        int index,
        ComputedLayout item,
        UiColor baseColor,
        int clip,
        double opacity,
        bool focused)
    {
        var row = _paintList[index];
        var node = row.Node;
        var edit = node.TextInput;
        var raw = edit is not null
            ? surface is not null ? surface.DisplayTextFor(_paintListView[index]) : edit.Value
            : node.Text!.PlainText;
        var shown = raw.Length > 0 ? raw : edit?.Placeholder ?? string.Empty;
        var placeholder = raw.Length == 0 && shown.Length > 0;
        var editStyle = edit?.Style ?? DefaultTextStyle;
        var editWrap = edit?.Multiline == true ? (TextWrap?)TextWrap.Word : null;
        UiText MakeText(string content) =>
            edit is not null
                ? new UiText(content, editStyle, Wrap: editWrap)
                : node.Text!;

        double? width = edit is not null && !edit.Multiline ? null : item.ContentWidth;
        var left = item.ContentX - (edit is not null && focused ? TextScroll(this, row.Id) : 0.0);
        var laid = UiText.LayoutUiText(atlas.Engine, MakeText(shown), width, Locale);
        var top = laid.LineCount == 1
            ? item.ContentY + Math.Max(0.0, (item.ContentHeight - laid.Height) * 0.5)
            : item.ContentY;
        var field = edit is not null && focused && input is not null
            ? UiText.LayoutUiText(atlas.Engine, MakeText(raw), width, Locale)
            : null;
        var (from, to) = input?.Selection ?? (0, 0);
        if (field is not null && from != to && !input!.ImeComposing)
        {
            var fill = WithOpacity(edit!.SelectionColor ?? DefaultSelectionColor, opacity);
            var rects = field.SelectionRects(from, to);
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                list.Rect(UiPaint.SnapRect(left + r.X, top + r.Y, r.Width, r.Height, s), Radii.Zero, fill, clip);
            }
        }
        if (shown.Length > 0)
        {
            var color = WithOpacity(
                placeholder ? baseColor with { A = baseColor.A * 0.48 } : baseColor,
                opacity);
            TextRun.PaintTextLayout(list, atlas, laid, s, left, top, color, clip);
        }
        if (field is not null && input!.ImeComposing && !string.IsNullOrEmpty(input.ImePreedit))
        {
            var preStart = Math.Clamp(input.Caret, 0, raw.Length);
            var preEnd = Math.Clamp(preStart + input.ImePreedit.Length, preStart, raw.Length);
            var underline = WithOpacity(baseColor with { A = baseColor.A * 0.72 }, opacity);
            var rects = field.SelectionRects(preStart, preEnd);
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                list.Rect(UiPaint.SnapRect(left + r.X, top + r.Y + r.Height - 1.0, r.Width, 1.0, s), Radii.Zero, underline, clip);
            }
        }
        if (field is not null && input!.CaretVisible)
        {
            var caretAt = field.CaretRect(input.Caret + (input.ImeComposing ? input.ImeCursor : 0));
            var caret = UiPaint.SnapRect(left + caretAt.X, top + caretAt.Y, 1.5, caretAt.Height, s);
            list.Rect(caret, Radii.Zero, WithOpacity(baseColor, opacity), clip);
        }
    }

    // ---- BuildBoundary zero-reflection structural diff (paths materialized only on mismatch) ----

    private string? FindNodeDifference(UiNode? a, UiNode? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);

        return DiffValue(a.Key, b.Key, "key")
            ?? DiffValue(a.Role, b.Role, "role")
            ?? DiffValue(a.Name, b.Name, "name")
            ?? Prefix("style", DiffStyle(a.Style, b.Style))
            ?? Prefix("variants", DiffVariants(a.Variants, b.Variants))
            ?? DiffValue(a.States, b.States, "states")
            ?? Prefix("text", DiffUiText(a.Text, b.Text))
            ?? Prefix("textInput", DiffTextInput(a.TextInput, b.TextInput))
            ?? Prefix("image", DiffImage(a.Image, b.Image))
            ?? DiffValue(a.Icon, b.Icon, "icon")
            ?? Prefix("vectorPaths", DiffVectorPaths(a.VectorPaths, b.VectorPaths))
            ?? Prefix("portal", DiffPortal(a.Portal, b.Portal))
            ?? DiffValue(a.Transition, b.Transition, "transition")
            ?? DiffValue(a.LayoutTransition, b.LayoutTransition, "layoutTransition")
            ?? DiffValue(a.Presence, b.Presence, "presence")
            ?? Prefix("tooltip", DiffTooltip(a.Tooltip, b.Tooltip))
            ?? DiffValue(a.Visible, b.Visible, "visible")
            ?? Prefix("children", DiffChildren(a.Children, b.Children))
            ?? Prefix("virtual", DiffVirtual(a.Virtual, b.Virtual))
            ?? DiffValue(a.Interactive, b.Interactive, "interactive")
            ?? DiffValue(a.PointerEvents, b.PointerEvents, "pointerEvents")
            ?? DiffValue(a.HitSlop, b.HitSlop, "hitSlop")
            ?? DiffValue(a.PrimaryButtonOnly, b.PrimaryButtonOnly, "primaryButtonOnly")
            ?? DiffValue(a.Focusable, b.Focusable, "focusable")
            ?? DiffValue(a.Panel, b.Panel, "panel")
            ?? DiffValue(a.DefaultFocus, b.DefaultFocus, "defaultFocus")
            ?? DiffValue(a.AutoFocus, b.AutoFocus, "autoFocus")
            ?? Prefix("drag", DiffDrag(a.Drag, b.Drag))
            ?? Prefix("drop", DiffDrop(a.Drop, b.Drop))
            ?? Prefix("hoverIntent", DiffHoverIntent(a.HoverIntent, b.HoverIntent))
            ?? DiffDelegate(a.OnClick, b.OnClick, "onClick")
            ?? DiffDelegate(a.OnRightClick, b.OnRightClick, "onRightClick")
            ?? DiffDelegate(a.OnPointerDown, b.OnPointerDown, "onPointerDown")
            ?? DiffDelegate(a.OnPointerUp, b.OnPointerUp, "onPointerUp")
            ?? DiffDelegate(a.OnPointerMove, b.OnPointerMove, "onPointerMove")
            ?? DiffDelegate(a.OnPointerCancel, b.OnPointerCancel, "onPointerCancel")
            ?? DiffDelegate(a.OnCapturePress, b.OnCapturePress, "onCapturePress")
            ?? DiffDelegate(a.OnPointerEnter, b.OnPointerEnter, "onPointerEnter")
            ?? DiffDelegate(a.OnPointerLeave, b.OnPointerLeave, "onPointerLeave")
            ?? DiffDelegate(a.OnDrag, b.OnDrag, "onDrag")
            ?? DiffDelegate(a.OnWheel, b.OnWheel, "onWheel")
            ?? DiffDelegate(a.OnKeyDown, b.OnKeyDown, "onKeyDown")
            ?? DiffDelegate(a.OnFocus, b.OnFocus, "onFocus")
            ?? DiffDelegate(a.OnBlur, b.OnBlur, "onBlur");
    }

    private string? DiffChildren(IReadOnlyList<UiNode>? a, IReadOnlyList<UiNode>? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        var max = Math.Max(a.Count, b.Count);
        for (var i = 0; i < max; i++)
        {
            var ca = i < a.Count ? a[i] : null;
            var cb = i < b.Count ? b[i] : null;
            var found = FindNodeDifference(ca, cb);
            if (found is not null) return PrefixIndex(i, found);
        }
        return null;
    }

    private string? DiffVirtual(UiVirtual? a, UiVirtual? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        var basic = DiffValue(a.Count, b.Count, "count")
            ?? DiffValue(a.RowHeight, b.RowHeight, "rowHeight")
            ?? DiffValue(a.CellWidth, b.CellWidth, "cellWidth")
            ?? DiffValue(a.Gap, b.Gap, "gap")
            ?? DiffValue(a.Overscan, b.Overscan, "overscan")
            ?? DiffDelegate(a.Item, b.Item, "item")
            ?? DiffDelegate(a.Label, b.Label, "label")
            ?? DiffDelegate(a.OnMove, b.OnMove, "onMove");
        if (basic is not null) return basic;
        for (var i = 0; a.Label is not null && i < a.Count; i++)
        {
            var found = DiffValue(a.Label(i), b.Label!(i), string.Create(CultureInfo.InvariantCulture, $"label {i}"));
            if (found is not null) return found;
        }
        if (_virtualBuilt.TryGetValue(a, out var cache))
        {
            foreach (var (index, row) in cache.Rows)
            {
                var found = FindNodeDifference(row.Item, b.Item(index));
                if (found is not null) return Prefix(string.Create(CultureInfo.InvariantCulture, $"row {index}"), found);
            }
        }
        return null;
    }

    private static string? DiffStyle(UiStyle? a, UiStyle? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return DiffValue(a.FlexDirection, b.FlexDirection, "flexDirection")
            ?? DiffValue(a.Width, b.Width, "width")
            ?? DiffValue(a.Height, b.Height, "height")
            ?? DiffValue(a.MinWidth, b.MinWidth, "minWidth")
            ?? DiffValue(a.MaxWidth, b.MaxWidth, "maxWidth")
            ?? DiffValue(a.MinHeight, b.MinHeight, "minHeight")
            ?? DiffValue(a.MaxHeight, b.MaxHeight, "maxHeight")
            ?? DiffValue(a.FlexGrow, b.FlexGrow, "flexGrow")
            ?? DiffValue(a.FlexShrink, b.FlexShrink, "flexShrink")
            ?? DiffValue(a.FlexBasis, b.FlexBasis, "flexBasis")
            ?? DiffValue(a.JustifyContent, b.JustifyContent, "justifyContent")
            ?? DiffValue(a.AlignItems, b.AlignItems, "alignItems")
            ?? DiffValue(a.AlignSelf, b.AlignSelf, "alignSelf")
            ?? DiffValue(a.FlexWrap, b.FlexWrap, "flexWrap")
            ?? DiffValue(a.AlignContent, b.AlignContent, "alignContent")
            ?? DiffValue(a.Padding, b.Padding, "padding")
            ?? DiffValue(a.Margin, b.Margin, "margin")
            ?? DiffValue(a.Gap, b.Gap, "gap")
            ?? DiffValue(a.Position, b.Position, "position")
            ?? DiffValue(a.Top, b.Top, "top")
            ?? DiffValue(a.Right, b.Right, "right")
            ?? DiffValue(a.Bottom, b.Bottom, "bottom")
            ?? DiffValue(a.Left, b.Left, "left")
            ?? DiffValue(a.Overflow, b.Overflow, "overflow")
            ?? DiffValue(a.ScrollAxis, b.ScrollAxis, "scrollAxis")
            ?? Prefix("background", DiffFill(a.Background, b.Background))
            ?? DiffValue(a.Border, b.Border, "border")
            ?? DiffValue(a.Radius, b.Radius, "radius")
            ?? DiffValue(a.Outline, b.Outline, "outline")
            ?? Prefix("shadows", DiffList(a.Shadows, b.Shadows))
            ?? DiffValue(a.BackdropBlur, b.BackdropBlur, "backdropBlur")
            ?? DiffValue(a.Opacity, b.Opacity, "opacity")
            ?? DiffValue(a.Color, b.Color, "color")
            ?? DiffValue(a.ScrollbarColor, b.ScrollbarColor, "scrollbarColor")
            ?? DiffValue(a.Cursor, b.Cursor, "cursor");
    }

    private static string? DiffPaintStyle(UiPaintStyle? a, UiPaintStyle? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return Prefix("background", DiffFill(a.Background, b.Background))
            ?? DiffValue(a.Border, b.Border, "border")
            ?? DiffValue(a.Radius, b.Radius, "radius")
            ?? DiffValue(a.Outline, b.Outline, "outline")
            ?? Prefix("shadows", DiffList(a.Shadows, b.Shadows))
            ?? DiffValue(a.BackdropBlur, b.BackdropBlur, "backdropBlur")
            ?? DiffValue(a.Opacity, b.Opacity, "opacity")
            ?? DiffValue(a.Color, b.Color, "color")
            ?? DiffValue(a.ScrollbarColor, b.ScrollbarColor, "scrollbarColor");
    }

    private static string? DiffVariants(UiVariants? a, UiVariants? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return Prefix("hover", DiffPaintStyle(a.Hover, b.Hover))
            ?? Prefix("press", DiffPaintStyle(a.Press, b.Press))
            ?? Prefix("dropTarget", DiffPaintStyle(a.DropTarget, b.DropTarget))
            ?? Prefix("focusVisible", DiffPaintStyle(a.FocusVisible, b.FocusVisible));
    }

    private static string? DiffFill(UiFill? a, UiFill? b)
    {
        if (a is null && b is null) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        if (a.Value.IsGradient != b.Value.IsGradient) return Diff(string.Empty, a, b);
        if (!a.Value.IsGradient) return DiffValue(a.Value.Color, b.Value.Color, string.Empty);
        var ga = a.Value.Gradient!;
        var gb = b.Value.Gradient!;
        return DiffValue(ga.Kind, gb.Kind, "kind")
            ?? DiffValue(ga.Angle, gb.Angle, "angle")
            ?? DiffValue(ga.Center, gb.Center, "center")
            ?? DiffValue(ga.Radius, gb.Radius, "radius")
            ?? DiffValue(ga.Space, gb.Space, "space")
            ?? Prefix("stops", DiffList(ga.Stops, gb.Stops));
    }

    private static string? DiffTextStyle(TextStyle? a, TextStyle? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return DiffValue(a.Family, b.Family, "family")
            ?? DiffValue(a.Size, b.Size, "size")
            ?? DiffValue(a.LineHeight, b.LineHeight, "lineHeight")
            ?? DiffValue(a.Weight, b.Weight, "weight")
            ?? Prefix("features", DiffList(a.Features, b.Features))
            ?? DiffValue(a.Lang, b.Lang, "lang");
    }

    private static string? DiffTextStyleOverride(TextStyleOverride? a, TextStyleOverride? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return DiffValue(a.Family, b.Family, "family")
            ?? DiffValue(a.Size, b.Size, "size")
            ?? DiffValue(a.LineHeight, b.LineHeight, "lineHeight")
            ?? DiffValue(a.Weight, b.Weight, "weight")
            ?? Prefix("features", DiffList(a.Features, b.Features))
            ?? DiffValue(a.Lang, b.Lang, "lang");
    }

    private static string? DiffUiText(UiText? a, UiText? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        var d = DiffValue(a.Text, b.Text, "content")
            ?? Prefix("style", DiffTextStyle(a.Style, b.Style))
            ?? DiffValue(a.Verbatim, b.Verbatim, "verbatim")
            ?? DiffValue(a.Wrap, b.Wrap, "wrap")
            ?? DiffValue(a.MaxLines, b.MaxLines, "maxLines")
            ?? DiffValue(a.Overflow, b.Overflow, "overflow")
            ?? DiffValue(a.Align, b.Align, "align");
        if (d is not null) return d;
        if (ReferenceEquals(a.Spans, b.Spans)) return null;
        if (a.Spans is null || b.Spans is null) return Diff("spans", a.Spans, b.Spans);
        var max = Math.Max(a.Spans.Count, b.Spans.Count);
        for (var i = 0; i < max; i++)
        {
            if (i >= a.Spans.Count || i >= b.Spans.Count)
                return Diff(string.Create(CultureInfo.InvariantCulture, $"spans.{i}"), i < a.Spans.Count ? a.Spans[i] : null, i < b.Spans.Count ? b.Spans[i] : null);
            var sa = a.Spans[i];
            var sb = b.Spans[i];
            var sd = DiffValue(sa.Text, sb.Text, "text")
                ?? Prefix("style", DiffTextStyleOverride(sa.Style, sb.Style))
                ?? DiffValue(sa.Decoration, sb.Decoration, "decoration");
            if (sd is not null) return Prefix("spans", PrefixIndex(i, sd));
        }
        return null;
    }

    private static string? DiffTextInput(UiTextInput? a, UiTextInput? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return DiffValue(a.Value, b.Value, "value")
            ?? Prefix("style", DiffTextStyle(a.Style, b.Style))
            ?? DiffValue(a.Placeholder, b.Placeholder, "placeholder")
            ?? DiffValue(a.Multiline, b.Multiline, "multiline")
            ?? DiffValue(a.SelectionColor, b.SelectionColor, "selectionColor")
            ?? DiffValue(a.SelectOnFocus, b.SelectOnFocus, "selectOnFocus")
            ?? DiffDelegate(a.OnChange, b.OnChange, "onChange")
            ?? DiffDelegate(a.OnSubmit, b.OnSubmit, "onSubmit")
            ?? DiffDelegate(a.OnEscape, b.OnEscape, "onEscape")
            ?? DiffDelegate(a.OnCommit, b.OnCommit, "onCommit")
            ?? DiffDelegate(a.OnReverted, b.OnReverted, "onReverted")
            ?? DiffDelegate(a.OnEnded, b.OnEnded, "onEnded");
    }

    private static string? DiffImage(UiImage? a, UiImage? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        var sa = a.Source;
        var sb = b.Source;
        if (!ReferenceEquals(sa.Texture, sb.Texture)) return Diff("source.texture", sa.Texture, sb.Texture);
        return DiffValue(sa.WindowTexture, sb.WindowTexture, "source.windowTexture")
            ?? DiffValue(sa.CacheKey, sb.CacheKey, "source.cacheKey")
            ?? DiffValue(sa.Pixels?.Width, sb.Pixels?.Width, "source.pixels.width")
            ?? DiffValue(sa.Pixels?.Height, sb.Pixels?.Height, "source.pixels.height")
            ?? (!ReferenceEquals(sa.Pixels?.Pixels, sb.Pixels?.Pixels) ? Diff("source.pixels.data", sa.Pixels?.Pixels, sb.Pixels?.Pixels) : null)
            ?? DiffValue(a.Fit, b.Fit, "fit")
            ?? DiffValue(a.Sampling, b.Sampling, "sampling")
            ?? DiffValue(a.Opaque, b.Opaque, "opaque")
            ?? DiffValue(a.Tint, b.Tint, "tint")
            ?? DiffValue(a.NineSlice, b.NineSlice, "nineSlice");
    }

    private static string? DiffVectorPaths(IReadOnlyList<UiVectorStroke>? a, IReadOnlyList<UiVectorStroke>? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        var max = Math.Max(a.Count, b.Count);
        for (var i = 0; i < max; i++)
        {
            if (i >= a.Count || i >= b.Count)
                return Diff(i.ToString(CultureInfo.InvariantCulture), i < a.Count ? a[i] : null, i < b.Count ? b[i] : null);
            var va = a[i];
            var vb = b[i];
            var d = Prefix("points", DiffList(va.Points, vb.Points))
                ?? DiffValue(va.Width, vb.Width, "width")
                ?? DiffValue(va.Color, vb.Color, "color")
                ?? DiffValue(va.Closed, vb.Closed, "closed")
                ?? DiffValue(va.Cap, vb.Cap, "cap")
                ?? DiffValue(va.Curve, vb.Curve, "curve");
            if (d is not null) return PrefixIndex(i, d);
        }
        return null;
    }

    private static string? DiffPortal(UiPortal? a, UiPortal? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return DiffValue(a.Layer, b.Layer, "layer")
            ?? DiffValue(a.Anchor, b.Anchor, "anchor")
            ?? DiffValue(a.Modal, b.Modal, "modal")
            ?? DiffDelegate(a.OnDismiss, b.OnDismiss, "onDismiss");
    }

    private static string? DiffTooltip(UiTooltip? a, UiTooltip? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return DiffValue(a.Title, b.Title, "title")
            ?? DiffValue(a.Description, b.Description, "description")
            ?? Prefix("data", DiffList(a.Data, b.Data))
            ?? DiffValue(a.Shortcut, b.Shortcut, "shortcut")
            ?? DiffValue(a.Reason, b.Reason, "reason")
            ?? DiffValue(a.Doc, b.Doc, "doc")
            ?? DiffValue(a.Placement, b.Placement, "placement");
    }

    private static string? DiffDrag(UiDrag? a, UiDrag? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return DiffDelegate(a.Payload, b.Payload, "payload")
            ?? DiffDelegate(a.Preview, b.Preview, "preview");
    }

    private static string? DiffDrop(UiDrop? a, UiDrop? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return DiffDelegate(a.Accept, b.Accept, "accept")
            ?? DiffDelegate(a.OnDrop, b.OnDrop, "onDrop");
    }

    private static string? DiffHoverIntent(UiHoverIntent? a, UiHoverIntent? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        return DiffValue(a.Delay, b.Delay, "delay")
            ?? DiffValue(a.DuringDrag, b.DuringDrag, "duringDrag")
            ?? DiffValue(a.SafeTriangle, b.SafeTriangle, "safeTriangle")
            ?? DiffDelegate(a.OnIntent, b.OnIntent, "onIntent");
    }

    private static string? DiffDelegate(Delegate? a, Delegate? b, string field) =>
        (a is null) == (b is null) ? null : Diff(field, a is null ? null : "<delegate>", b is null ? null : "<delegate>");

    private static string? DiffList<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b)
    {
        if (ReferenceEquals(a, b)) return null;
        if (a is null || b is null) return Diff(string.Empty, a, b);
        var max = Math.Max(a.Count, b.Count);
        for (var i = 0; i < max; i++)
        {
            if (i >= a.Count || i >= b.Count)
                return Diff(i.ToString(CultureInfo.InvariantCulture), i < a.Count ? a[i] : default, i < b.Count ? b[i] : default);
            if (!EqualityComparer<T>.Default.Equals(a[i], b[i]))
                return Diff(i.ToString(CultureInfo.InvariantCulture), a[i], b[i]);
        }
        return null;
    }

    private static string? DiffValue<T>(T a, T b, string field) =>
        EqualityComparer<T>.Default.Equals(a, b) ? null : Diff(field, a, b);

    private static string? Prefix(string field, string? diff) =>
        diff is null ? null : diff.StartsWith(':') ? $"{field}{diff}" : $"{field}.{diff}";

    private static string PrefixIndex(int index, string diff) =>
        diff.StartsWith(':')
            ? string.Create(CultureInfo.InvariantCulture, $"{index}{diff}")
            : string.Create(CultureInfo.InvariantCulture, $"{index}.{diff}");

    private static string Diff(string path, object? a, object? b) =>
        $"{path}: {ShortText(a)}, not {ShortText(b)}";

    private static string ShortText(object? value)
    {
        var text = value switch
        {
            null => "null",
            string s => $"\"{s}\"",
            _ => value.ToString() ?? string.Empty,
        };
        return text.Length > 80 ? text[..80] : text;
    }

    // ---- Helpers ----

    private static double ClampScale(double scale) => Math.Clamp(scale, MinScale, MaxScale);

    private static bool DoubleBitsEqual(double a, double b) =>
        (double.IsNaN(a) && double.IsNaN(b)) ||
        BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

    private static bool SameTextureList(List<IGpuTexture?> a, List<IGpuTexture?> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!ReferenceEquals(a[i], b[i])) return false;
        }
        return true;
    }

    private static bool SameScrollbarList(List<ScrollbarKey> a, List<ScrollbarKey> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!a[i].Equals(b[i])) return false;
        }
        return true;
    }

    private static bool SameKeyList(IReadOnlyList<object?> a, IReadOnlyList<object?> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!SameKeyItem(a[i], b[i])) return false;
        }
        return true;
    }

    private static bool SameKeyItem(object? a, object? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a is double da && b is double db)
        {
            return (double.IsNaN(da) && double.IsNaN(db))
                || BitConverter.DoubleToInt64Bits(da) == BitConverter.DoubleToInt64Bits(db);
        }
        if (a is float fa && b is float fb)
        {
            return (float.IsNaN(fa) && float.IsNaN(fb))
                || BitConverter.SingleToInt32Bits(fa) == BitConverter.SingleToInt32Bits(fb);
        }
        if (a is string sa && b is string sb)
        {
            return string.Equals(sa, sb, StringComparison.Ordinal);
        }
        if (a is ValueType && a.GetType() == b.GetType())
        {
            return a.Equals(b);
        }
        return false;
    }

    private static PlacementSide SideOf(UiPlacement placement) => placement switch
    {
        UiPlacement.BottomStart or UiPlacement.Bottom or UiPlacement.BottomEnd => PlacementSide.Bottom,
        UiPlacement.TopStart or UiPlacement.Top or UiPlacement.TopEnd => PlacementSide.Top,
        UiPlacement.RightStart or UiPlacement.Right => PlacementSide.Right,
        _ => PlacementSide.Left,
    };

    private static UiText? TextOf(UiNode node)
    {
        if (node.TextInput is not { } edit)
        {
            return node.Text;
        }
        return new UiText(
            edit.Value.Length > 0 ? edit.Value : edit.Placeholder ?? string.Empty,
            edit.Style ?? DefaultTextStyle,
            Wrap: edit.Multiline ? TextWrap.Word : null);
    }

    private static (double Width, double Height) EstimateText(UiText text)
    {
        var size = text.Style.Size;
        var lineHeight = text.Style.LineHeight;
        var lines = text.PlainText.Split('\n');
        var widest = 0.0;
        for (var i = 0; i < lines.Length; i++)
        {
            var units = 0.0;
            foreach (var rune in lines[i].EnumerateRunes())
            {
                units += rune.Value > 0xff ? 1.0 : 0.6;
            }
            if (units > widest)
            {
                widest = units;
            }
        }
        return (widest * size, lines.Length * lineHeight);
    }

    private static Mounted? MountedById(Mounted root, string id)
    {
        if (string.Equals(root.Id, id, StringComparison.Ordinal))
        {
            return root;
        }
        if (id.StartsWith(root.Id, StringComparison.Ordinal) && id.Length > root.Id.Length && id[root.Id.Length] == '/')
        {
            return MountedById(root.Children, id);
        }
        return null;
    }

    private static Mounted? MountedById(IReadOnlyList<Mounted> list, string id)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var found = MountedById(list[i], id);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    private static void PruneMissing(Dictionary<string, int> map, HashSet<string> present)
    {
        List<string>? dead = null;
        foreach (var id in map.Keys)
        {
            if (!present.Contains(id))
            {
                dead ??= [];
                dead.Add(id);
            }
        }
        if (dead is not null)
        {
            for (var i = 0; i < dead.Count; i++) map.Remove(dead[i]);
        }
    }

    private static void PruneMissing(HashSet<string> set, HashSet<string> present) =>
        set.RemoveWhere(id => !present.Contains(id));

    private static UiColor WithOpacity(UiColor color, double opacity) =>
        color with { A = color.A * opacity };

    private static UiFill FillOpacity(UiFill fill, double opacity)
    {
        if (opacity >= 1.0)
        {
            return fill;
        }
        if (!fill.IsGradient)
        {
            return WithOpacity(fill.Color, opacity);
        }
        var g = fill.Gradient!;
        var stops = new UiColorStop[g.Stops.Count];
        for (var i = 0; i < stops.Length; i++)
        {
            stops[i] = new UiColorStop(g.Stops[i].Offset, WithOpacity(g.Stops[i].Color, opacity));
        }
        return g with { Stops = stops };
    }

    private static Sides SnapSides(Sides? sides, double scale) => sides is { } s
        ? new Sides(
            UiPaint.SnapStroke(s.Top, scale),
            UiPaint.SnapStroke(s.Right, scale),
            UiPaint.SnapStroke(s.Bottom, scale),
            UiPaint.SnapStroke(s.Left, scale))
        : Sides.Zero;

    private static Radii ScaleRadii(Radii? radii, double scale) => radii is { } r
        ? new Radii(r.TopLeft * scale, r.TopRight * scale, r.BottomRight * scale, r.BottomLeft * scale)
        : Radii.Zero;

    private static void FlushOutlines(List<Action> outlines)
    {
        for (var i = 0; i < outlines.Count; i++)
        {
            outlines[i]();
        }
        outlines.Clear();
    }
}
