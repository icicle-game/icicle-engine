using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Editor.Undo;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Timeline;

// What the Panel shows and does while a Cutscene is open.
public sealed partial class TimelinePanel
{
    private const double EdgePx = 5.0;
    /// <summary>How far to the right of its second an event can be pressed, where its name is.</summary>
    private const double EventPx = 96.0;

    private enum BlockZone { Whole, Start, End }

    private sealed record CutsceneTarget(string Id) : TargetState;

    private sealed class BlocksGesture(
        AssetDocument<CutsceneData> document, CutsceneData from, ImmutableArray<CutscenePart> parts, CutscenePart pressed, BlockZone zone, double x) : GestureState
    {
        public AssetDocument<CutsceneData> Document { get; } = document;
        public CutsceneData From { get; } = from;
        public ImmutableArray<CutscenePart> Parts { get; } = parts;
        public CutscenePart Pressed { get; } = pressed;
        public BlockZone Zone { get; } = zone;
        public double X { get; } = x;
        public UndoableDrag<CutsceneData>? Drag { get; set; }
    }

    // Who is previewed in the App, and how often a preview was ended: an answer from before that is late.
    private string? _previewed;
    private int _ended;
    private int _shownTurn;
    private (double Width, double Duration) _shown;
    // Whoever was selected when a file was opened by hand does not take the Panel back.
    private string? _openedOver;

    private CutsceneSession Cutscenes => _options.Cutscenes;

    private ImmutableArray<CutsceneRow> CutsceneRows => Cutscenes.Data is { } data ? CutsceneEditor.Rows(data, Cutscenes.LengthOf) : [];

    private static IEnumerable<CutscenePart> PartsOf(CutsceneData data, CutsceneRow row) => row.List switch
    {
        CutsceneList.Keys => Enumerable.Range(0, data.Keys[row.Blocks[0]].Times.Length).Select(key => new CutscenePart(row.List, row.Blocks[0], key)),
        CutsceneList.Fade => Enumerable.Range(0, data.Fade!.Times.Length).Select(key => new CutscenePart(row.List, 0, key)),
        _ => row.Blocks.Select(index => new CutscenePart(row.List, index)),
    };

    /// <summary>Whether what is selected now leaves the Panel to the Cutscene: a shot or a mark is selected to be put in its place in it.</summary>
    private bool KeepsCutscene(TargetState? next)
    {
        if (next is CutsceneTarget { Id: var player })
        {
            if (_posed) EditorAsync.Track(EndPreviewAsync(), "timeline.end_preview");
            ShowClip(null);
            _openedOver = null;
            Cutscenes.Show(player);
            return true;
        }
        if (!Cutscenes.IsOpen) return false;
        if (next is not PlayerTarget || (_openedOver is not null && _openedOver == _options.Selection().Active)) return true;
        Cutscenes.Close();
        return false;
    }

    // ---- Preview ----

    private void FrameCutscene(in PanelFrame frame)
    {
        Cutscenes.Frame(frame.Now);
        if (Cutscenes.Turns != _shownTurn)
        {
            _shownTurn = Cutscenes.Turns;
            if (_gesture is BlocksGesture) CancelBlocks();
            (_view, _time, _playing) = (null, 0.0, false);
            Bump();
        }
        if (Cutscenes.Data is not null && _time > Duration) Seek(Duration);
        // All of it stays in view with the size of the Panel and with its own length, until the author looks at a part of it.
        if (Cutscenes.Data is not null && _gesture is null && LaneOrigin() is { Width: > 0.0 } lane && (lane.Width, Duration) != _shown)
        {
            if (_view == TimelineTime.FrameAll(_shown.Duration, _shown.Width)) _view = null;
            _shown = (lane.Width, Duration);
        }
        if (_previewed is not null && (_previewed != Cutscenes.Player || Cutscenes.Data is null || !frame.Visible || _options.Play.Playing))
            EditorAsync.Track(EndCutscenePreviewAsync(), "timeline.end_preview");
    }

    private async Task SendCutsceneAsync()
    {
        if (!_poseDue || _posing || _options.Play.Playing || Cutscenes.Data is null || Cutscenes.Player is not { } player) return;
        (_poseDue, _posing) = (false, true);
        var ended = _ended;
        try
        {
            await _options.Main.CallAsync("cutscene.preview", new JsonObject { ["entity"] = player, ["time"] = _time });
            if (ended != _ended) return;
            _previewed = player;
            if (Cutscenes.Player != player || Cutscenes.IsPreviewed) return;
            Cutscenes.IsPreviewed = true;
            Bump();
        }
        catch (Exception ex) when (IsErrorCode(ex, IcicleErrorCodes.BadState))
        {
            // It may still be loading. If it cannot be played, its problem is shown.
            if (Cutscenes.Problem is null && _retries-- > 0) _poseDue = true;
            else if (_previewed is null) Cutscenes.Through = _playing = false;
            Bump();
        }
        finally
        {
            _posing = false;
            _options.RequestFrame();
        }
    }

    private async Task EndCutscenePreviewAsync()
    {
        _ended++;
        (_previewed, _playing, _poseDue) = (null, false, false);
        Cutscenes.IsPreviewed = Cutscenes.Through = false;
        Bump();
        await _options.Main.CallAsync("cutscene.clear_preview");
    }

    private async Task FollowCutsceneAsync()
    {
        if (_following || Cutscenes.Player is not { } player) return;
        _following = true;
        try
        {
            var read = await _options.Play.Game.CallAsync("cutscene.state", new JsonObject { ["entity"] = player });
            if (read?["updates"]?[0] is JsonObject now && now["state"]?.GetValue<string>() != "stopped" &&
                JsonNodeHelpers.TryGetDouble(now["time"], out var at) && at != _time && Cutscenes.Player == player)
            {
                _time = at;
                Bump();
            }
        }
        catch (Exception ex)
        {
            // The Game may be on its way out.
            EditorAsync.ReportIfUnexpected("timeline.follow_play", ex);
        }
        finally
        {
            _following = false;
        }
    }

    // ---- Pointer gestures ----

    /// <summary>What is at a point of a row, and which part of it; the one that is drawn last lies on top.</summary>
    private (CutscenePart Part, BlockZone Zone)? PartAt(CutsceneData data, CutsceneRow row, double laneX)
    {
        if (_view is not { } v) return null;
        (CutscenePart, BlockZone)? near = null;
        var gap = KeyHitPx;
        foreach (var part in PartsOf(data, row).Reverse())
        {
            var (at, end) = CutsceneEditor.SpanOf(data, part, Cutscenes.LengthOf);
            var (x0, x1) = (TimelineTime.TimeToX(v, at), TimelineTime.TimeToX(v, end));
            if (part.List >= CutsceneList.Events)
            {
                var distance = part.List == CutsceneList.Events && laneX > x0 ? Math.Max(0.0, laneX - x0 - EventRoom(data, part, v)) : Math.Abs(laneX - x0);
                if (distance > gap || (near is not null && distance == gap)) continue;
                (near, gap) = ((part, BlockZone.Whole), distance);
            }
            else if (laneX >= x0 && laneX < x1)
            {
                var edge = Math.Min(EdgePx, (x1 - x0) / 4.0);
                return (part, laneX - x0 < edge ? BlockZone.Start : x1 - laneX <= edge ? BlockZone.End : BlockZone.Whole);
            }
        }
        return near;
    }

    /// <summary>How wide an event with its name may be before the next one begins.</summary>
    private static double EventRoom(CutsceneData data, CutscenePart part, TimeView v)
    {
        var at = data.Events[part.Index].At;
        var next = data.Events.Select(static e => e.At).Where(other => other > at).DefaultIfEmpty(float.PositiveInfinity).Min();
        return Math.Min(EventPx, (next - at) * v.Scale - KeyHitPx);
    }

    private void PressBlocks(UiPointerEvent e)
    {
        if (e.Button != 0 || Cutscenes.Data is not { } data) return;
        _gesture = null;
        var additive = (e.Modifiers & (InputModifier.Control | InputModifier.Shift)) != 0;
        if (TrackAt(e.X, e.Y) is not { } hit)
        {
            if (!additive) Cutscenes.Select();
            return;
        }
        Reveal();
        var row = CutsceneRows[hit.Row];
        if (hit.LaneX < 0.0)
        {
            Cutscenes.Select([.. (additive ? Cutscenes.Selected : []).Union(PartsOf(data, row))]);
            return;
        }
        if (PartAt(data, row, hit.LaneX) is not var (part, zone))
        {
            if (!additive) Cutscenes.Select();
            _gesture = new BoxGesture(e.X, e.Y, []) { Parts = Cutscenes.Selected };
            Bump();
            return;
        }
        var selected = Cutscenes.Selected.Contains(part);
        if (selected && (e.Modifiers & InputModifier.Control) != 0)
        {
            Cutscenes.Select(Cutscenes.Selected.Remove(part));
            return;
        }
        if (!selected) Cutscenes.Select(additive ? Cutscenes.Selected.Add(part) : [part]);
        if (Cutscenes.Open is { Editable: true, File: { } from } open) _gesture = new BlocksGesture(open, from, Cutscenes.Selected, part, zone, e.X);
    }

    /// <summary>Selects what the Inspector shows the selected block below: the Entity that plays the Cutscene, or its file.</summary>
    private void Reveal()
    {
        if (_registry is null || _options.Play.Playing) return;
        if (Cutscenes.Player is { } player)
        {
            if (_options.Selection().Active == player) return;
            EditorAsync.Track(_registry.RunAsync("selection.set", new JsonObject { ["entities"] = JsonUtil.StringArray([player]) }, CommandSource.Button, interactive: false), "timeline.reveal");
        }
        else if (Cutscenes.Open is { } open)
        {
            EditorAsync.Track(_registry.RunAsync("assets.select", new JsonObject { ["paths"] = JsonUtil.StringArray([open.Path]) }, CommandSource.Button, interactive: false), "timeline.reveal");
        }
    }

    private void DragBlocks(UiDragEvent e)
    {
        if (_view is not { } v) return;
        if (_gesture is BoxGesture box)
        {
            (box.ToX, box.ToY) = (e.X, e.Y);
            Cutscenes.Select([.. box.Parts.Union(PartsInRect(box))]);
            return;
        }
        if (_gesture is not BlocksGesture g || (g.Drag is null && Math.Abs(e.X - g.X) <= DragThresholdPx)) return;
        var by = (e.X - g.X) / v.Scale;
        var span = CutsceneEditor.SpanOf(g.From, g.Pressed, Cutscenes.LengthOf);
        // Where it cannot go it stays at the last place that it could.
        if ((g.Zone switch
        {
            BlockZone.Whole => CutsceneEditor.Move(g.From, g.Parts, by),
            BlockZone.Start => CutsceneEditor.Trim(g.From, g.Pressed, atEnd: false, span.At + by, Cutscenes.LengthOf) is { } next ? (next, g.Parts) : null,
            _ => CutsceneEditor.Trim(g.From, g.Pressed, atEnd: true, span.End + by, Cutscenes.LengthOf) is { } next ? (next, g.Parts) : null,
        }) is not var (moved, parts)) return;
        g.Drag ??= new UndoableDrag<CutsceneData>(new DragTarget<CutsceneData>(
            Label: g.Zone == BlockZone.Whole ? static m => m.Get(I18nKeys.TimelineMove) : static m => m.Get(I18nKeys.TimelineTrim),
            Undo: _options.Main.Undo,
            Preview: (cutscene, _) =>
            {
                g.Document.Preview(cutscene);
                return Task.CompletedTask;
            },
            Write: (cutscene, group) => g.Document.CommitAsync(cutscene, group),
            Revert: () =>
            {
                _gesture = null;
                Cutscenes.Select(g.Parts);
                return g.Document.RevertAsync();
            },
            Toast: _options.Toast));
        g.Drag.Move(moved);
        if (!Cutscenes.Selected.SequenceEqual(parts)) Cutscenes.Select(parts);
    }

    private IEnumerable<CutscenePart> PartsInRect(BoxGesture box)
    {
        if (_view is not { } v || Cutscenes.Data is not { } data || LaneOrigin() is not { } lane) yield break;
        var rows = CutsceneRows;
        var (x0, x1) = (Math.Min(box.X, box.ToX) - lane.X, Math.Max(box.X, box.ToX) - lane.X);
        var (first, last) = (RowAt(Math.Min(box.Y, box.ToY)), RowAt(Math.Max(box.Y, box.ToY)));
        for (var i = Math.Max(first, 0); i <= last && i < rows.Length; i++)
        {
            foreach (var part in PartsOf(data, rows[i]))
            {
                var (at, end) = CutsceneEditor.SpanOf(data, part, Cutscenes.LengthOf);
                if (TimelineTime.TimeToX(v, end) >= x0 && TimelineTime.TimeToX(v, at) <= x1) yield return part;
            }
        }
    }

    private async Task ReleaseBlocksAsync()
    {
        var gesture = _gesture;
        _gesture = null;
        if (gesture is BoxGesture) Bump();
        if (gesture is BlocksGesture { Drag: { } drag }) await drag.ReleaseAsync();
    }

    private void CancelBlocks()
    {
        var gesture = _gesture;
        _gesture = null;
        if (gesture is BlocksGesture { Drag: { } drag }) EditorAsync.Track(drag.CancelAsync(), "timeline.cancel_blocks");
        Bump();
    }

    // ---- UI construction ----

    private IReadOnlyList<UiNode> BuildCutscene(BuildContext ctx)
    {
        var msg = ctx.Messages;
        if (Cutscenes.IsGone || Cutscenes.Open?.Error is not null)
            return [EditorControls.EmptyState(ctx, "timeline-empty", msg.Get(I18nKeys.TimelineCutsceneFailed), detail: Cutscenes.Open?.Error ?? Cutscenes.Problem, detailVerbatim: true)];
        if (Cutscenes.Open is not { } open) return [BuildEmpty(ctx, msg.Get(I18nKeys.TimelineNoCutscene), command: "assets.new-cutscene")];
        if (open.Doc is not { } data) return [BuildEmpty(ctx, msg.Get(I18nKeys.TimelineLoadingCutscene))];

        var rows = CutsceneRows;
        var (width, focused) = (_laidOut.Lane?.Width ?? 0.0, IsFocused);
        var list = BuildRows(ctx, i => BuildCutsceneRow(ctx, data, i < rows.Length ? rows[i] : rows[^1], i, width, focused)) with
        {
            OnPointerDown = PressBlocks,
            OnDrag = DragBlocks,
            OnPointerUp = _ => EditorAsync.Track(ReleaseBlocksAsync(), "timeline.release_blocks"),
            OnPointerCancel = CancelBlocks,
            Drop = new UiDrop(AcceptDrop, OnDrop),
        };
        var body = data.Shots.Count == 0 && rows.Length == 1
            ? BuildBody(
                ctx,
                list with { Style = new UiStyle { Height = ctx.Tokens.Size.Row, FlexShrink = 0.0 } },
                BuildEmpty(ctx, msg.Get(I18nKeys.TimelineEmptyCutscene), command: "timeline.add-shot"))
            : BuildBody(ctx, list, BuildAfterEnd(ctx));
        return [BuildCutsceneToolbar(ctx, open.Path, Cutscenes.Problem), body];
    }

    private UiNode BuildCutsceneToolbar(BuildContext ctx, string path, string? problem)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var children = BuildTransport(ctx, ctx.Formatters.Quantity(Duration, LocaleUnits.Seconds, 2));
        children.Insert(3, CommandButton(ctx, "timeline.stop", IconName.Stop));
        children.Add(new UiNode
        {
            Key = "problem",
            Tooltip = problem is null ? null : new UiTooltip(problem),
            Style = new UiStyle { FlexGrow = 1.0, FlexShrink = 1.0, FlexBasis = 0.0, MinWidth = 0.0, FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = 4.0, Color = t.Color.Text.Secondary },
            Children = problem is null ? [] :
            [
                EditorControls.IconNode("icon", IconName.Warning, t.Size.IconSm, new UiStyle { FlexShrink = 0.0, Color = t.Color.Status.Warning }),
                new UiNode
                {
                    Key = "text",
                    Style = new UiStyle { FlexShrink = 1.0, MinWidth = 0.0 },
                    Text = new UiText(problem, EditorControls.TextStyleOf(t.Type.Body), Verbatim: true, MaxLines: 1, Overflow: TextOverflow.Ellipsis),
                },
            ],
        });
        children.Add(CommandButton(ctx, "timeline.look-through", IconName.Visible, Cutscenes.Through));
        children.Add(CommandButton(ctx, "timeline.add-key", IconName.AddKeyframe));
        children.Add(BuildAddMenu(ctx));
        var name = _options.Assets.NameOf(path);
        var id = _options.Assets.IdOf(path);
        children.Add(FileChip(
            ctx, "cutscene-picker", "timeline.open", CutsceneData.KindId, name,
            msg.Format(I18nKeys.AssetsTyped, ("name", name), ("type", msg.Get("assetTypes", CutsceneData.KindId))), id is null ? [path] : [path, id]));
        return Toolbar(ctx, children);
    }

    /// <summary>A veil over the time that the Cutscene does not have.</summary>
    private UiNode BuildAfterEnd(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var (lane, corner) = _laidOut;
        var x = lane is null || corner is null || _view is not { } v ? 0.0 : lane.X - corner.Value.X + Math.Max(0.0, Math.Round(TimelineTime.TimeToX(v, Duration)));
        return new UiNode
        {
            Key = "after-end",
            Visible = x > 0.0,
            PointerEvents = UiPointerEvents.None,
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = x,
                Right = 0.0,
                Top = RulerHeight,
                Bottom = 0.0,
                Background = ColorMath.WithAlpha(t.Color.Surface.App, 0.5),
                Border = new UiBorder(new Sides(0.0, 0.0, 0.0, t.Stroke.Hairline), t.Color.Border.Default),
            },
        };
    }

    private (string Name, string? Kind) NamesOf(MessageCatalog msg, CutsceneRow row) => row.List switch
    {
        CutsceneList.Shots => (msg.Get(I18nKeys.TimelineShots), null),
        CutsceneList.Clips => (row.Who!, msg.Get(I18nKeys.TimelineClips)),
        CutsceneList.Keys => (row.Who!, FieldOf(msg, row.Path!)),
        CutsceneList.Sounds => (msg.Get(I18nKeys.TimelineSounds), null),
        CutsceneList.Texts => (msg.Get(I18nKeys.TimelineTexts), null),
        CutsceneList.Events => (msg.Get(I18nKeys.TimelineEvents), null),
        _ => (msg.Get(I18nKeys.TimelineFade), null),
    };

    /// <summary>The field of a Property Path, by the name that the Inspector has for it.</summary>
    private static string FieldOf(MessageCatalog msg, string path) => path.LastIndexOf('.') is > 0 and var dot
        ? InspectorSchema.FieldLabel(path[..dot], new Inspector.SchemaField(path[(dot + 1)..], InspectorSchema.Humanize(path[(dot + 1)..]), null, new JsonFieldShape()), msg, out _)
        : path;

    private UiNode BuildCutsceneRow(BuildContext ctx, CutsceneData data, CutsceneRow row, int index, double width, bool focused)
    {
        var t = ctx.Tokens;
        var (name, kind) = NamesOf(ctx.Messages, row);
        var children = new List<UiNode>();
        if (_view is { } v)
        {
            if (row.List == CutsceneList.Fade) children.Add(BuildFadeLine(t, data.Fade!, v));
            foreach (var part in PartsOf(data, row))
            {
                if (row.List >= CutsceneList.Events) children.AddRange(BuildMoment(ctx, data, part, v, width));
                else if (BuildBlock(ctx, data, part, v, width) is { } block) children.Add(block);
            }
        }
        // The keys of a field show no name, so what is wrong with them is said where the name of the figure is.
        var problem = row.List == CutsceneList.Keys ? Cutscenes.ProblemOf(ctx.Messages, new(row.List, row.Blocks[0])) : null;
        var picked = row.List >= CutsceneList.Keys && PartsOf(data, row).Any(Cutscenes.Selected.Contains);
        var names = new List<UiNode>
        {
            new()
            {
                Key = "who",
                Style = new UiStyle { FlexShrink = 1.0, MinWidth = 0.0, Color = t.Color.Text.Primary },
                Text = new UiText(name, EditorControls.TextStyleOf(t.Type.Body), Verbatim: true, MaxLines: 1, Overflow: TextOverflow.Ellipsis),
            },
        };
        if (kind is not null)
        {
            names.Add(new UiNode
            {
                Key = "kind",
                Style = new UiStyle { FlexShrink = 0.0, Color = t.Color.Text.Secondary },
                Text = new UiText(kind, EditorControls.TextStyleOf(t.Type.Caption), Verbatim: true),
            });
        }
        if (problem is not null) names.Add(EditorControls.IconNode("problem", IconName.Warning, t.Size.IconXs, new UiStyle { FlexShrink = 0.0, Color = t.Color.Status.Warning }));
        return new UiNode
        {
            Key = string.Create(CultureInfo.InvariantCulture, $"track-{index}"),
            Role = UiRole.ListItem,
            Focusable = false,
            Name = kind is null ? name : ctx.Messages.Format(I18nKeys.TimelineTrack, ("target", name), ("path", kind)),
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center },
            Children =
            [
                new UiNode
                {
                    Key = "name",
                    Tooltip = problem is null ? null : new UiTooltip(problem),
                    Style = new UiStyle
                    {
                        // With its margins it is as wide as the ruler's corner, so blocks sit under their time.
                        Width = NamesWidth - 8.0,
                        Height = DimensionValue.Percent(100),
                        FlexShrink = 0.0,
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        Gap = 6.0,
                        Padding = new Edges(0.0, 8.0, 0.0, 12.0),
                        Margin = Edges.Symmetric(0.0, 4.0),
                        Radius = t.Radius.Sm,
                        Background = !picked ? null : focused ? t.Color.Selection.Focused : t.Color.Selection.Unfocused,
                        Color = picked ? t.Color.Text.Primary : t.Color.Text.Secondary,
                    },
                    Children = names,
                },
                new UiNode
                {
                    Key = "lane",
                    Style = new UiStyle { Position = PositionMode.Relative, FlexGrow = 1.0, Height = DimensionValue.Percent(100), Overflow = OverflowMode.Clip },
                    Children = children,
                },
            ],
        };
    }

    private string LabelOf(MessageCatalog msg, CutsceneData data, CutscenePart part) => part.List switch
    {
        CutsceneList.Shots => data.Shots[part.Index].View ?? msg.Get(I18nKeys.TimelineGameCamera),
        CutsceneList.Clips => ShortNameOf(data.Clips[part.Index].Clip),
        CutsceneList.Sounds => ShortNameOf(data.Sounds[part.Index].Sound),
        CutsceneList.Texts => data.Texts[part.Index].Text,
        CutsceneList.Events => data.Events[part.Index].Name,
        CutsceneList.Keys => FieldOf(msg, data.Keys[part.Index].Path),
        _ => msg.Get(I18nKeys.TimelineFade),
    };

    /// <summary>Without the model that an Asset is in: the row says already whose it is.</summary>
    private string ShortNameOf(string reference) =>
        PathOf(reference) is var path && path.IndexOf('#', StringComparison.Ordinal) is >= 0 and var inside ? Paths.BaseName(path[(inside + 1)..]) : NameOf(reference);

    private UiNode? BuildBlock(BuildContext ctx, CutsceneData data, CutscenePart part, TimeView v, double width)
    {
        var t = ctx.Tokens;
        var fmt = ctx.Formatters;
        var (at, end) = CutsceneEditor.SpanOf(data, part, Cutscenes.LengthOf);
        var (x0, x1) = (Math.Round(TimelineTime.TimeToX(v, at)), Math.Round(TimelineTime.TimeToX(v, end)));
        if (x1 < 0.0 || x0 > width) return null;
        var selected = Cutscenes.Selected.Contains(part);
        var problem = Cutscenes.ProblemOf(ctx.Messages, part);
        // The game's own Camera is no shot that somebody made, so its block is only an outline.
        var isGame = part.List == CutsceneList.Shots && data.Shots[part.Index].View is null;
        var label = LabelOf(ctx.Messages, data, part);
        // A pixel stays free for the block after it.
        var (length, height) = (Math.Max(x1 - x0 - 1.0, 2.0), t.Size.Row - 4.0);
        var (fadeIn, fadeOut) = part.List switch
        {
            CutsceneList.Shots => (data.Shots[part.Index].Blend, 0f),
            CutsceneList.Clips => (data.Clips[part.Index].FadeIn, data.Clips[part.Index].FadeOut),
            CutsceneList.Sounds => (data.Sounds[part.Index].FadeIn, data.Sounds[part.Index].FadeOut),
            _ => (0f, 0f),
        };
        // A line along the foot of the block, where it does not run through the name, and inside its round corners.
        var fades = new List<UiVectorStroke>(2);
        void Fade(double from, double to)
        {
            (from, to) = (Math.Max(from, 3.0), Math.Min(to, length - 3.0));
            if (from < to) fades.Add(new UiVectorStroke([(from, height - 2.0), (to, height - 2.0)], Width: t.Stroke.Focus, Color: t.Color.Border.Strong));
        }
        if (fadeIn > 0f) Fade(0.0, fadeIn * v.Scale);
        if (fadeOut > 0f) Fade(length - fadeOut * v.Scale, length);

        var children = new List<UiNode>();
        if (problem is not null) children.Add(EditorControls.IconNode("problem", IconName.Warning, t.Size.IconXs, new UiStyle { FlexShrink = 0.0, Color = t.Color.Status.Warning }));
        if (length > 20.0)
        {
            children.Add(new UiNode
            {
                Key = "label",
                Style = new UiStyle { FlexShrink = 1.0, MinWidth = 0.0 },
                Text = new UiText(label, EditorControls.TextStyleOf(t.Type.Caption), Verbatim: true, MaxLines: 1, Overflow: TextOverflow.Ellipsis),
            });
        }
        if (Cutscenes.Open is { Editable: true } && length >= 4.0 * EdgePx)
        {
            children.Add(Edge("start", left: 0.0, right: null));
            children.Add(Edge("end", left: null, right: 0.0));
        }
        return new UiNode
        {
            Key = string.Create(CultureInfo.InvariantCulture, $"{CutsceneEditor.NameOf(part.List)}-{part.Index}"),
            Name = label,
            States = new UiStates { Selected = selected },
            Tooltip = new UiTooltip(label, problem, [$"{fmt.Decimal(at, 2)} – {fmt.Quantity(end, LocaleUnits.Seconds, 2)}"]),
            VectorPaths = fades,
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = x0,
                Top = 2.0,
                Width = length,
                Height = height,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 4.0,
                Overflow = OverflowMode.Clip,
                // A name begins where the block does, or where the lane does when the block begins before it.
                Padding = new Edges(0.0, 4.0, 0.0, Math.Max(6.0, 6.0 - x0)),
                Radius = t.Radius.Sm,
                Background = isGame ? null : t.Color.Surface.Control,
                Border = new UiBorder(t.Stroke.Hairline, selected ? t.Color.Accent.Base : isGame ? t.Color.Border.Default : UiColor.Transparent),
                Color = selected ? t.Color.Text.Primary : t.Color.Text.Secondary,
            },
            Children = children,
        };

        static UiNode Edge(string key, double? left, double? right) => new()
        {
            Key = key,
            Style = new UiStyle { Position = PositionMode.Absolute, Left = left, Right = right, Top = 0.0, Bottom = 0.0, Width = EdgePx, Cursor = "ew-resize" },
        };
    }

    /// <summary>What has no length: an event with its name, or a key.</summary>
    private IEnumerable<UiNode> BuildMoment(BuildContext ctx, CutsceneData data, CutscenePart part, TimeView v, double width)
    {
        var t = ctx.Tokens;
        var at = CutsceneEditor.SpanOf(data, part, Cutscenes.LengthOf).At;
        var x = Math.Round(TimelineTime.TimeToX(v, at));
        if (x < -EventPx || x > width + KeyHitPx) yield break;
        var selected = Cutscenes.Selected.Contains(part);
        var key = string.Create(CultureInfo.InvariantCulture, $"{CutsceneEditor.NameOf(part.List)}-{part.Index}-{part.Key}");
        var label = LabelOf(ctx.Messages, data, part);
        yield return EditorControls.IconNode(key, IconName.Keyframe, t.Size.IconXs, new UiStyle
        {
            Position = PositionMode.Absolute,
            Left = x - t.Size.IconXs / 2.0,
            Top = (t.Size.Row - t.Size.IconXs) / 2.0,
            Color = selected ? t.Color.Accent.Base : t.Color.Text.Secondary,
        }) with
        {
            Name = label,
            States = new UiStates { Selected = selected },
            Tooltip = new UiTooltip(label, Data: [ctx.Formatters.Quantity(at, LocaleUnits.Seconds, 2)]),
        };
        // Without room for more than a letter or two there is only the key, whose tooltip has the name.
        if (part.List != CutsceneList.Events || EventRoom(data, part, v) is not (> 24.0 and var room) || width - x < 24.0) yield break;
        yield return new UiNode
        {
            Key = $"{key}-label",
            PointerEvents = UiPointerEvents.None,
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = x + 10.0,
                Top = 0.0,
                Height = t.Size.Row,
                MaxWidth = room - 10.0,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Color = selected ? t.Color.Text.Primary : t.Color.Text.Secondary,
            },
            Children =
            [
                new UiNode
                {
                    Key = "text",
                    Style = new UiStyle { FlexShrink = 1.0, MinWidth = 0.0 },
                    Text = new UiText(label, EditorControls.TextStyleOf(t.Type.Caption), Verbatim: true, MaxLines: 1, Overflow: TextOverflow.Ellipsis),
                },
            ],
        };
    }

    /// <summary>How much of the color lies over the picture, as a line from the bottom of the row to its top.</summary>
    private static UiNode BuildFadeLine(DesignTokens t, CutsceneFade fade, TimeView v)
    {
        double Y(float value) => t.Size.Row - 5.0 - value * (t.Size.Row - 10.0);
        return new UiNode
        {
            Key = "line",
            PointerEvents = UiPointerEvents.None,
            Style = new UiStyle { Position = PositionMode.Absolute, Left = 0.0, Top = 0.0, Width = DimensionValue.Percent(100), Height = t.Size.Row },
            VectorPaths = [new UiVectorStroke([.. fade.Times.Select((time, i) => (TimelineTime.TimeToX(v, time), Y(fade.Values[i])))], Width: t.Stroke.Hairline, Color: t.Color.Border.Strong)],
        };
    }
}
