using System.Globalization;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor;

/// <summary>
/// The row under the picture of a Play App: its last Steps on a slider, to look at them again. It is there as long as the
/// game plays, so that pausing does not change the size of the picture.
/// </summary>
public sealed class PlayTimeline
{
    private const double CompactWidth = 620.0;
    private const double Thumb = 12.0;
    private const string RowKey = "play-timeline";

    private readonly PlaySession _play;
    private readonly Func<UiSurface?> _surface;
    private readonly Action<string> _run;
    private readonly Action _changed;
    private bool _compact;
    private bool _dragging;

    /// <param name="changed">Told whenever <see cref="Build"/> would build something else.</param>
    public PlayTimeline(PlaySession play, Func<UiSurface?> surface, Action<string> run, Action changed)
    {
        (_play, _surface, _run, _changed) = (play, surface, run, changed);
        play.OnMoved(changed);
    }

    /// <summary>Once per frame: follows the width of the row.</summary>
    public void Frame()
    {
        if (_surface()?.Tree.FindKey(RowKey)?.Rect.Width is not { } width || width < CompactWidth == _compact) return;
        _compact = !_compact;
        _changed();
    }

    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        var m = ctx.Messages;

        UiNode Icon(string key, string command, IconName icon) => EditorControls.IconButton(t, new IconButtonSpec(
            key, icon, ctx.CommandTooltip(command), Size: t.Size.Control, OnClick: _ => _run(command)));

        var children = new List<UiNode>
        {
            Icon("step-back", "play.step-back", IconName.ChevronLeft),
            Icon("step-forward", "play.step-forward", IconName.ChevronRight),
            new()
            {
                Key = "at",
                Text = new UiText(
                    _play.Past is { Continuing: { } done } past
                        ? m.Format(I18nKeys.CommandsPlayContinuing, ("percent", m.Formatters.Percent((double)done / Math.Max(1, past.Shown))))
                        : m.Format(I18nKeys.ShellPlayedStep, ("seconds", _play.Clock.Time), ("step", _play.Clock.Frame)),
                    EditorControls.TextStyleOf(t.Type.Body, ["tnum"]),
                    MaxLines: 1),
                Style = new UiStyle { Width = 136.0, FlexShrink = 0.0, Color = t.Color.Text.Secondary, Margin = Edges.Symmetric(0.0, t.Space[1]) },
            },
            Slider(ctx, _play.Past),
            _compact
                ? Icon("now", "play.now", IconName.SkipForward)
                : EditorControls.Button(t, new ButtonSpec("now", ctx.CommandTooltip("play.now").Title, _ => _run("play.now"), Tooltip: ctx.CommandTooltip("play.now"))),
            Continue(ctx, _play.Past),
        };
        return new UiNode
        {
            Key = RowKey,
            Role = UiRole.Toolbar,
            Name = m.Get(I18nKeys.CommandsPlayPast),
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexShrink = 0.0,
                Gap = t.Space[1],
                Height = t.Size.Toolbar + t.Space[2],
                Padding = Edges.Symmetric(0.0, t.Space[2]),
            },
            Children = children,
        };
    }

    private UiNode Continue(BuildContext ctx, PlayPast? past)
    {
        var (t, m) = (ctx.Tokens, ctx.Messages);
        void Cancel(UiPointerEvent _) => EditorAsync.Track(_play.ShowStepAsync(static kept => kept.Shown), "play.show_step");
        var tooltip = ctx.CommandTooltip("play.continue");
        var cancel = new UiTooltip(m.Get(I18nKeys.CommandsPlayContinueCancel), Description: m.Get(I18nKeys.CommandsPlayContinueBusy));
        var continuing = past?.Continuing is not null;
        if (_compact)
        {
            return EditorControls.IconButton(t, continuing
                ? new IconButtonSpec("cancel", IconName.Close, cancel, Size: t.Size.Control, OnClick: Cancel)
                : new IconButtonSpec("continue", IconName.Play, tooltip, Size: t.Size.Control, OnClick: _ => _run("play.continue")));
        }

        var beside = new UiStyle { Margin = new Edges(0.0, 0.0, 0.0, t.Space[1]) };
        var button = EditorControls.Button(t, new ButtonSpec("continue", tooltip.Title, _ => _run("play.continue"), Tooltip: tooltip, Style: beside));
        if (!continuing) return button;
        // It stays unseen below the other one, so that the slider keeps its length.
        return new UiNode
        {
            Key = "continuing",
            Style = beside with { Position = PositionMode.Relative, FlexShrink = 0.0 },
            Children =
            [
                button with { Interactive = false, Tooltip = null, Style = button.Style! with { Opacity = 0.0, Margin = null } },
                EditorControls.Button(t, new ButtonSpec("cancel", m.Get(I18nKeys.CommandsCancel), Cancel, Tooltip: cancel,
                    Style: new UiStyle { Position = PositionMode.Absolute, Left = 0.0, Right = 0.0 })),
            ],
        };
    }

    private UiNode Slider(BuildContext ctx, PlayPast? past)
    {
        var t = ctx.Tokens;
        var share = past is { } p && p.Last > p.First ? (double)(p.Shown - p.First) / (p.Last - p.First) : 1.0;
        var at = DimensionValue.Percent(Math.Clamp(share, 0.0, 1.0) * 100.0);

        void Slide(string slider, double x)
        {
            if (_surface()?.Tree.FindLayout($"{slider}/rail")?.Rect is not { Width: > 0.0 } rail) return;
            var to = Math.Clamp((x - rail.X) / rail.Width, 0.0, 1.0);
            EditorAsync.Track(_play.ShowStepAsync(kept => kept.First + (long)Math.Round(to * (kept.Last - kept.First))), "play.show_step");
        }

        return new UiNode
        {
            Key = "steps",
            Role = UiRole.Slider,
            Name = ctx.Messages.Get(I18nKeys.CommandsPlayPast),
            Interactive = true,
            Tooltip = new UiTooltip(ctx.Messages.Get(I18nKeys.CommandsPlayPast), Description: ctx.Messages.Get(I18nKeys.CommandsPlayPastHint)),
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                FlexBasis = 0.0,
                MinWidth = 40.0,
                Height = t.Size.Control,
                FlexDirection = FlexDirection.Column,
                JustifyContent = JustifyContent.Center,
                Padding = Edges.Symmetric(0.0, Thumb / 2.0),
                Cursor = "ew-resize",
            },
            OnPointerDown = e =>
            {
                if (e.Button != 0) return;
                e.Capture();
                _dragging = true;
                Slide(e.NodeId, e.X);
            },
            OnDrag = e =>
            {
                if (_dragging) Slide(e.NodeId, e.X);
            },
            OnPointerUp = _ => _dragging = false,
            OnPointerCancel = () => _dragging = false,
            Children =
            [
                new UiNode
                {
                    Key = "rail",
                    Style = new UiStyle { Position = PositionMode.Relative, Height = 4.0, Radius = 2.0, Background = t.Color.Border.Strong },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "fill",
                            Style = new UiStyle { Width = at, Height = 4.0, Radius = 2.0, Background = t.Color.Accent.Solid },
                        },
                        new UiNode
                        {
                            Key = "thumb",
                            Style = new UiStyle
                            {
                                Position = PositionMode.Absolute,
                                Left = at,
                                Top = (4.0 - Thumb) / 2.0,
                                Margin = new Edges(0.0, 0.0, 0.0, -Thumb / 2.0),
                                Width = Thumb,
                                Height = Thumb,
                                Radius = Thumb / 2.0,
                                Background = t.Color.Text.Primary,
                            },
                        },
                    ],
                },
            ],
        };
    }
}
