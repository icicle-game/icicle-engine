using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Editor.Settings;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor;

public enum StatusItemKey
{
    Play,
    Message,
    Counts,
    Publish,
    Jobs,
    Selection,
    Frame,
    Gpu,
    Upscaler,
    UiScale,
}

public sealed record StatusReceipt(int Id, Func<MessageCatalog, string> Text, bool Leaving = false);

public sealed record StatusBarViewModel(
    PlayState Play,
    StatusReceipt? Receipt,
    IStatusFeedSnapshot Feed,
    int Selected,
    int Entities,
    double UiScale,
    Action<string, JsonNode?> Run,
    string? CodeError = null,
    double? Publishing = null);

public sealed record StatusBarFit(double Width, Func<UiText, double> Measure);

/// <summary>Builds the 24 px bottom status bar with priority-based responsive hiding.</summary>
public static class StatusBarView
{
    private const double Pad = 12.0;
    private const double Gap = 16.0;
    private const double LeadGap = 6.0;
    private const double DotSize = 6.0;
    private const int IconSize = 12;
    private const double MessageMinWidth = 160.0;

    private static readonly ImmutableArray<StatusItemKey> HideOrder =
    [
        StatusItemKey.UiScale,
        StatusItemKey.Upscaler,
        StatusItemKey.Gpu,
        StatusItemKey.Jobs,
    ];

    public static readonly FrozenDictionary<string, string> Upscalers =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tsr"] = "TSR",
            ["wgsl-fsr1"] = "FSR1",
            ["wgsl-fsr"] = "FSR",
            ["dlss"] = "DLSS",
            ["fsr3"] = "FSR3",
            ["fsr4"] = "FSR4",
            ["xess"] = "XeSS",
            ["directsr"] = "DirectSR",
            ["metalfx"] = "MetalFX",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Returns the status items that fit within <paramref name="available"/> logical pixels.</summary>
    public static ImmutableArray<StatusItemKey> ShownItems(
        IReadOnlyList<(StatusItemKey Key, double Width)> items,
        double available,
        double gap)
    {
        ArgumentNullException.ThrowIfNull(items);
        var shown = items.ToList();
        double Needed() => shown.Count == 0 ? 0.0 : shown.Sum(static i => i.Width) + gap * (shown.Count - 1);
        foreach (var drop in HideOrder)
        {
            if (Needed() <= available) break;
            shown.RemoveAll(i => i.Key == drop);
        }
        return [.. shown.Select(static i => i.Key)];
    }

    public static UiNode Build(BuildContext ctx, StatusBarViewModel view, StatusBarFit? fit = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(view);
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var measure = fit?.Measure ?? (static _ => 0.0);

        UiText Caption(string content, bool verbatim = false) =>
            new(content, EditorControls.TextStyleOf(t.Type.Caption, ["tnum"]), Verbatim: verbatim);

        UiNode Item(
            string key,
            IReadOnlyList<UiNode> children,
            UiTooltip? tooltip = null,
            string? name = null,
            string? command = null,
            JsonNode? args = null,
            UiPresenceMode? presence = null,
            UiStyle? extraStyle = null)
        {
            var baseStyle = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexShrink = 0,
                Gap = LeadGap,
                Height = 20,
                Padding = Edges.Symmetric(0, 4),
                Margin = Edges.Symmetric(0, -4),
                Radius = t.Radius.Sm,
            };
            return new UiNode
            {
                Key = key,
                Role = command is not null ? UiRole.Button : null,
                Name = name,
                Tooltip = tooltip is null ? null : tooltip with { Placement = UiPlacement.Top },
                Presence = presence,
                OnClick = command is not null ? _ => view.Run(command, args) : null,
                Variants = command is not null ? new UiVariants { Hover = new UiPaintStyle { Background = t.Color.State.Hover } } : null,
                Style = EditorControls.MergeStyle(baseStyle, extraStyle),
                Children = children,
            };
        }

        var items = new List<(StatusItemKey Key, double Width, UiNode Node)>();

        // 1. Play state.
        var (playTitle, playDot, playColor) = view.Play switch
        {
            PlayState.Running => (msg.Get(I18nKeys.ShellPlayStatePlaying), (UiColor?)t.Color.Play.Running, (UiColor?)null),
            PlayState.Paused => (msg.Get(I18nKeys.ShellPlayStatePaused), (UiColor?)t.Color.Play.Paused, (UiColor?)null),
            _ => (msg.Get(I18nKeys.ShellPlayStateEdit), (UiColor?)null, (UiColor?)t.Color.Text.Tertiary),
        };
        var playText = Caption(playTitle);
        items.Add((
            StatusItemKey.Play,
            DotSize + LeadGap + measure(playText),
            Item(
                "play",
                [
                    new UiNode
                    {
                        Key = "dot",
                        Style = new UiStyle
                        {
                            Width = DotSize,
                            Height = DotSize,
                            Radius = DotSize / 2.0,
                            Background = playDot,
                            Border = playDot.HasValue ? null : new UiBorder(t.Stroke.Hairline, t.Color.Text.Tertiary),
                        },
                    },
                    new UiNode { Key = "label", Text = playText },
                ],
                tooltip: new UiTooltip(msg.Get(I18nKeys.ShellPlayState)),
                extraStyle: playColor.HasValue ? new UiStyle { Color = playColor } : null)));

        // 2. Receipt, else code error or newest warning/error.
        var feed = view.Feed;
        UiText? message = view.Receipt is not null
            ? Caption(view.Receipt.Text(msg))
            : view.CodeError is not null
                ? Caption(view.CodeError, verbatim: true)
                : feed.Problem is not null
                    ? Caption(feed.Problem, verbatim: true)
                    : null;
        if (message is not null)
        {
            var content = message.PlainText;
            var msgKey = view.Receipt is not null
                ? string.Create(CultureInfo.InvariantCulture, $"receipt-{view.Receipt.Id}")
                : "problem";
            items.Add((
                StatusItemKey.Message,
                Math.Min(measure(message), MessageMinWidth),
                Item(
                    msgKey,
                    [new UiNode { Key = "label", Text = message }],
                    tooltip: new UiTooltip(content, Description: msg.Get(I18nKeys.ShellOpenConsole)),
                    name: content,
                    command: "panel.focus.console",
                    presence: UiPresenceMode.Fade,
                    extraStyle: new UiStyle
                    {
                        FlexShrink = 1,
                        MinWidth = 0,
                        Opacity = view.Receipt?.Leaving == true ? 0.0 : 1.0,
                    })));
        }

        // 3. Error / warning counts.
        (double Width, UiNode Node) CountChip(string key, int n, IconName icon, UiColor color)
        {
            var txt = Caption(msg.Format(I18nKeys.ShellCount, ("n", n)));
            return (
                IconSize + 4.0 + measure(txt),
                new UiNode
                {
                    Key = key,
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        Gap = 4,
                        Color = n > 0 ? color : null,
                    },
                    Children =
                    [
                        EditorControls.IconNode("icon", icon, IconSize),
                        new UiNode { Key = "label", Text = txt },
                    ],
                });
        }
        var errChip = CountChip("errors", feed.Errors, IconName.Error, t.Color.Status.Danger);
        var warnChip = CountChip("warnings", feed.Warnings, IconName.Warning, t.Color.Status.Warning);
        var filterArgs = new JsonObject
        {
            ["levels"] = new JsonArray((JsonNode?)JsonValue.Create("warn"), (JsonNode?)JsonValue.Create("error")),
        };
        items.Add((
            StatusItemKey.Counts,
            errChip.Width + Pad + warnChip.Width,
            Item(
                "counts",
                [errChip.Node, warnChip.Node],
                tooltip: new UiTooltip(msg.Get(I18nKeys.ShellErrorsAndWarnings), Description: msg.Get(I18nKeys.ShellOpenConsole)),
                name: msg.Get(I18nKeys.ShellErrorsAndWarnings),
                command: "console.filter",
                args: filterArgs,
                extraStyle: new UiStyle { Gap = Pad })));

        void AddPlain(StatusItemKey key, string nodeKey, UiText shown, UiTooltip tip, string? command = null, JsonNode? args = null, UiStyle? extra = null) =>
            items.Add((key, measure(shown), Item(nodeKey, [new UiNode { Key = "label", Text = shown }], tip, command: command, args: args, extraStyle: extra)));

        // 4. The publish that goes on.
        if (view.Publishing is { } share)
        {
            const double BarWidth = 56.0;
            var shown = Caption(msg.Format(I18nKeys.PublishStatus, ("share", ctx.Formatters.Percent(share))));
            items.Add((
                StatusItemKey.Publish,
                measure(shown) + LeadGap + BarWidth,
                Item(
                    "publish",
                    [new UiNode { Key = "label", Text = shown }, EditorControls.ProgressBar(t, "bar", shown.PlainText, share, height: 4.0, width: BarWidth)],
                    tooltip: new UiTooltip(shown.PlainText, Description: msg.Get(I18nKeys.PublishStatusHint)),
                    name: shown.PlainText,
                    command: "project.show-publish")));
        }

        // 5. Jobs.
        if (feed.Jobs is { } jobs)
        {
            AddPlain(
                StatusItemKey.Jobs,
                "jobs",
                Caption(msg.Format(I18nKeys.ShellImporting, ("done", jobs.Done), ("total", jobs.Total))),
                new UiTooltip(msg.Get(I18nKeys.ShellBackgroundJobs), Description: msg.Get(I18nKeys.ShellOpenConsole)),
                command: "panel.focus.console");
        }

        // 6. Selection count.
        AddPlain(
            StatusItemKey.Selection,
            "selection",
            Caption(msg.Format(I18nKeys.ShellEntities, ("selected", view.Selected), ("entities", view.Entities))),
            new UiTooltip(msg.Get(I18nKeys.ShellSelection), Description: msg.Get(I18nKeys.ShellSelectionHint)));

        // 7. FPS.
        if (feed.Fps is { } fps)
        {
            var fpsText = fps > 0.0
                ? msg.Format(I18nKeys.ShellFrame, ("fps", fps), ("ms", 1000.0 / fps))
                : msg.Get(I18nKeys.ShellIdle);
            AddPlain(
                StatusItemKey.Frame,
                "frame",
                Caption(fpsText),
                new UiTooltip(msg.Get(I18nKeys.ShellFrameRate), Description: msg.Get(I18nKeys.ShellFrameRateHint)),
                command: "settings.open",
                args: new JsonObject { ["page"] = "viewport" });
        }

        // 8. GPU.
        if (feed.Gpu is { } gpu)
        {
            var gpuText = gpu.Software
                ? msg.Format(I18nKeys.ShellSoftwareAdapter, ("name", gpu.Name))
                : msg.Format(I18nKeys.ShellGpu, ("name", gpu.Name), ("tier", gpu.Tier));
            AddPlain(
                StatusItemKey.Gpu,
                "gpu",
                Caption(gpuText),
                new UiTooltip(msg.Get(I18nKeys.ShellGpuTitle), Description: msg.Get(I18nKeys.ShellGpuHint)),
                command: "project.settings",
                args: new JsonObject { ["page"] = ProjectSettingsModal.RenderPage },
                extra: gpu.Software ? new UiStyle { Color = t.Color.Status.Warning } : null);
        }

        // 9. Upscaler.
        if (feed.Upscaler is { } up)
        {
            var upName = Upscalers.TryGetValue(up.Backend, out var nice) ? nice : up.Backend;
            AddPlain(
                StatusItemKey.Upscaler,
                "upscaler",
                Caption(msg.Format(I18nKeys.ShellUpscaling, ("name", upName), ("ratio", up.RenderScale))),
                new UiTooltip(msg.Get(I18nKeys.ShellUpscalingTitle), Description: msg.Get(I18nKeys.ShellUpscalingHint)),
                command: "project.settings",
                args: new JsonObject { ["page"] = ProjectSettingsModal.RenderPage });
        }

        // 10. UI Scale (only shown when != 100%).
        if (Math.Abs(view.UiScale - 1.0) > 1e-6)
        {
            AddPlain(
                StatusItemKey.UiScale,
                "uiScale",
                Caption(msg.Format(I18nKeys.ShellUiScale, ("ratio", view.UiScale))),
                ctx.CommandTooltip("view.ui-scale"),
                command: "view.ui-scale");
        }

        var visibleSet = fit is not null
            ? ShownItems(items.Select(static i => (i.Key, i.Width)).ToArray(), fit.Width - 2.0 * Pad, Gap).ToHashSet()
            : items.Select(static i => i.Key).ToHashSet();

        static bool IsLeft(StatusItemKey k) => k is StatusItemKey.Play or StatusItemKey.Message or StatusItemKey.Counts;

        return new UiNode
        {
            Key = "status",
            Style = new UiStyle
            {
                Height = t.Size.StatusBar,
                FlexShrink = 0,
                Margin = new Edges(t.Size.Island.Gap, 0, 0, 0),
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.SpaceBetween,
                Gap = Gap,
                Padding = Edges.Symmetric(0, Pad),
                Color = t.Color.Text.Secondary,
            },
            Children =
            [
                new UiNode
                {
                    Key = "left",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = Gap, FlexShrink = 1, MinWidth = 0 },
                    Children = items.Where(i => visibleSet.Contains(i.Key) && IsLeft(i.Key)).Select(static i => i.Node).ToArray(),
                },
                new UiNode
                {
                    Key = "right",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = Gap, FlexShrink = 0 },
                    Children = items.Where(i => visibleSet.Contains(i.Key) && !IsLeft(i.Key)).Select(static i => i.Node).ToArray(),
                },
            ],
        };
    }
}
