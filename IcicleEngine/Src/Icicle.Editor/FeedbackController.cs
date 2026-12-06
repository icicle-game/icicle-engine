using System.Globalization;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor;

/// <summary>An active or leaving toast entry with repeat collapse count.</summary>
public sealed record ShownToast(string Id, EditorToast Toast, int Count);

/// <summary>Status receipt, timed toast stack (max 3 visible, 10 s repeat deduplication, hover pause), and fade-out tracking.</summary>
public sealed class FeedbackController
{
    public const int MaxToasts = 3;
    public const double RepeatWindowMs = 10_000.0;
    public const double AfterHoverMs = 2_000.0;
    private const double ToastWidth = 360.0;
    private const double KindSize = 16.0;
    private const double CloseSize = 16.0;
    private const double CountWidth = 24.0;

    private sealed record ToastEntry(
        string Id,
        EditorToast Toast,
        int Count,
        string Key,
        double At,
        double Closes,
        double? Left = null);

    private readonly Func<double> _now;
    private readonly double _statusReceiptMs;
    private readonly double _toastInfoMs;
    private readonly double _toastWarningMs;
    private readonly double _exitMs;

    private (int Id, Func<MessageCatalog, string> Text, double Until)? _receipt;
    private int _receiptSeq;
    private List<ToastEntry> _entries = [];
    private List<(ShownToast Shown, double Until)> _leaving = [];
    private int _seq;

    public FeedbackController(
        Func<double> now,
        double statusReceiptMs = 4000.0,
        double toastInfoMs = 4000.0,
        double toastWarningMs = 8000.0,
        double exitMs = 0.0)
    {
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _statusReceiptMs = statusReceiptMs;
        _toastInfoMs = toastInfoMs;
        _toastWarningMs = toastWarningMs;
        _exitMs = exitMs;
    }

    public FeedbackController(Func<double> now, MotionDelayTokens delay, double exitMs = 0.0)
        : this(now, delay.StatusReceipt, delay.ToastInfo, delay.ToastWarning, exitMs)
    {
    }

    public Func<MessageCatalog, string>? Receipt => _receipt?.Text;
    public int ReceiptId => _receipt?.Id ?? 0;
    public IReadOnlyList<ShownToast> Toasts => _entries.Select(static e => new ShownToast(e.Id, e.Toast, e.Count)).ToArray();
    public IReadOnlyList<ShownToast> Leaving => _leaving.Select(static l => l.Shown).ToArray();

    public void Status(Func<MessageCatalog, string> receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        _receipt = (++_receiptSeq, receipt, _now() + _statusReceiptMs);
    }

    public void Toast(EditorToast toast)
    {
        ArgumentNullException.ThrowIfNull(toast);
        var t = _now();
        var key = KeyOf(toast);
        var closes = t + DurationOf(toast);
        var idx = _entries.FindIndex(e => string.Equals(e.Key, key, StringComparison.Ordinal));
        if (idx >= 0 && t - _entries[idx].At < RepeatWindowMs)
        {
            var same = _entries[idx];
            _entries[idx] = same with { Toast = toast, Count = same.Count + 1, At = t, Closes = closes, Left = null };
            return;
        }
        var id = string.Create(CultureInfo.InvariantCulture, $"toast-{++_seq}");
        var next = _entries.Where(e => !string.Equals(e.Key, key, StringComparison.Ordinal)).ToList();
        next.Add(new ToastEntry(id, toast, 1, key, t, closes));
        if (next.Count > MaxToasts)
            next.RemoveRange(0, next.Count - MaxToasts);
        Keep(next);
    }

    /// <summary>Pauses expiration while hovered; after hover ends keeps toast open for at least <see cref="AfterHoverMs"/>.</summary>
    public void Hover(string id, bool hovered)
    {
        var t = _now();
        for (var i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (!string.Equals(e.Id, id, StringComparison.Ordinal)) continue;
            if (hovered)
            {
                if (!e.Left.HasValue) _entries[i] = e with { Left = e.Closes - t };
            }
            else if (e.Left is { } left)
            {
                _entries[i] = e with { Left = null, Closes = t + Math.Max(left, AfterHoverMs) };
            }
            return;
        }
    }

    public void Dismiss(string id) =>
        Keep(_entries.Where(e => !string.Equals(e.Id, id, StringComparison.Ordinal)).ToList());

    public void DismissByKey(string key) =>
        Keep(_entries.Where(e => !string.Equals(e.Key, key, StringComparison.Ordinal)).ToList());

    /// <summary>Expires status receipt, active toasts, and leaving animations; returns true if anything changed.</summary>
    public bool Tick()
    {
        var t = _now();
        var prevShown = _entries.Count;
        Keep(_entries.Where(e => e.Left.HasValue || e.Closes > t).ToList());
        var prevLeaving = _leaving.Count;
        _leaving = _leaving.Where(l => l.Until > t).ToList();
        var expiredReceipt = _receipt.HasValue && _receipt.Value.Until <= t;
        if (expiredReceipt) _receipt = null;
        return expiredReceipt || _entries.Count != prevShown || _leaving.Count != prevLeaving;
    }

    /// <summary>When <see cref="Tick"/> next has something to expire, or <see cref="double.PositiveInfinity"/>.</summary>
    public double NextExpiry()
    {
        var next = _receipt?.Until ?? double.PositiveInfinity;
        foreach (var e in _entries)
        {
            if (!e.Left.HasValue) next = Math.Min(next, e.Closes);
        }
        foreach (var l in _leaving) next = Math.Min(next, l.Until);
        return next;
    }

    public static string ToastId(string id) => $"shell/toasts/{id}";

    /// <summary>Builds the bottom-right <see cref="UiLayer.Toast"/> portal, or null when no toasts are active or fading.</summary>
    public UiNode? BuildToastStack(
        BuildContext ctx,
        Func<string, Func<MessageCatalog, string>?> commandTitle,
        Action<string> runCommand,
        Action rebuild,
        Action<string>? fade = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (_entries.Count == 0 && _leaving.Count == 0) return null;

        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var pad = t.Space[3];
        var gap = t.Space[2];

        void Close(string id)
        {
            Dismiss(id);
            rebuild();
        }

        UiNode BuildCard(ShownToast shown)
        {
            var toast = shown.Toast;
            var text = toast.Text(msg);
            var detail = toast.LocalizedDetail?.Invoke(msg) ?? toast.Detail;
            var actions = new List<UiNode>();
            if (toast.Actions is not null)
            {
                foreach (var actId in toast.Actions.Take(2))
                {
                    var titleFn = commandTitle(actId);
                    if (titleFn is null) continue;
                    var title = titleFn(msg);
                    var captured = actId;
                    actions.Add(new UiNode
                    {
                        Key = captured,
                        Role = UiRole.Button,
                        Name = title,
                        Focusable = false,
                        Style = new UiStyle
                        {
                            Radius = t.Radius.Sm,
                            FlexShrink = 0,
                            AlignItems = AlignItems.Center,
                            JustifyContent = JustifyContent.Center,
                            Padding = Edges.Symmetric(t.Space[1], t.Space[2]),
                        },
                        Variants = new UiVariants { Hover = new UiPaintStyle { Background = t.Color.State.Hover } },
                        OnClick = _ =>
                        {
                            Close(shown.Id);
                            runCommand(captured);
                        },
                        Children =
                        [
                            new UiNode
                            {
                                Text = new UiText(title, EditorControls.TextStyleOf(t.Type.BodyStrong)),
                                Style = new UiStyle { Color = t.Color.Text.Primary },
                            },
                        ],
                    });
                }
            }

            var bodyKids = new List<UiNode>
            {
                LineNode(t, "text", text, t.Color.Text.Primary),
            };
            if (detail is not null)
                bodyKids.Add(LineNode(t, "detail", detail, t.Color.Text.Secondary, verbatim: true, maxLines: 3));
            if (actions.Count > 0)
            {
                bodyKids.Add(new UiNode
                {
                    Key = "actions",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, Margin = new Edges(0, 0, 0, -gap) },
                    Children = actions,
                });
            }

            var kindIcon = toast.Kind switch
            {
                ToastKind.Error => IconName.Error,
                ToastKind.Warning => IconName.Warning,
                _ => IconName.Info,
            };
            var kindColor = toast.Kind switch
            {
                ToastKind.Error => t.Color.Status.Danger,
                ToastKind.Warning => t.Color.Status.Warning,
                _ => t.Color.Status.Info,
            };
            var closeBtn = EditorControls.IconButton(t, new IconButtonSpec(
                Key: "close",
                Icon: IconName.Close,
                Tooltip: new UiTooltip(msg.Get(I18nKeys.ShellDismiss)),
                Size: CloseSize,
                Glyph: t.Size.IconXs,
                Focusable: false,
                OnClick: _ => Close(shown.Id)));
            closeBtn = closeBtn with
            {
                Style = closeBtn.Style! with
                {
                    Position = PositionMode.Absolute,
                    Top = pad + (t.Type.Body.LineHeight - CloseSize) / 2.0,
                    Right = pad,
                },
            };

            var cardKids = new List<UiNode>
            {
                new()
                {
                    Key = "body",
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Column,
                        Gap = t.Space[1],
                        Padding = new Edges(0, CloseSize + gap + (shown.Count > 1 ? CountWidth + gap : 0), 0, KindSize + gap),
                    },
                    Children = bodyKids,
                },
                EditorControls.IconNode("kind", kindIcon, (int)KindSize, new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Top = pad + (t.Type.Body.LineHeight - KindSize) / 2.0,
                    Left = pad,
                    Color = kindColor,
                }),
            };
            if (shown.Count > 1)
            {
                cardKids.Add(new UiNode
                {
                    Key = "count",
                    Text = new UiText(
                        string.Create(CultureInfo.InvariantCulture, $"×{shown.Count}"),
                        EditorControls.TextStyleOf(t.Type.Body),
                        Wrap: TextWrap.None),
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Top = pad,
                        Right = pad + CloseSize + gap,
                        Color = t.Color.Text.Secondary,
                    },
                });
            }
            cardKids.Add(closeBtn);

            return new UiNode
            {
                Key = shown.Id,
                Role = UiRole.Group,
                Name = text,
                Presence = UiPresenceMode.FadeSlide,
                LayoutTransition = true,
                OnPointerEnter = () => Hover(shown.Id, true),
                OnPointerLeave = () => Hover(shown.Id, false),
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Column,
                    Padding = pad,
                    Background = t.Color.Surface.Overlay,
                    Radius = t.Radius.Md,
                    Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
                    Shadows = t.ElevationShadows(ElevationLevel.Mid),
                },
                Children = cardKids,
            };
        }

        var cards = new List<(int Order, UiNode Node)>(_entries.Count + _leaving.Count);
        foreach (var e in _entries)
        {
            var shown = new ShownToast(e.Id, e.Toast, e.Count);
            cards.Add((ParseOrder(e.Id), BuildCard(shown)));
        }
        foreach (var (shown, _) in _leaving)
        {
            fade?.Invoke(ToastId(shown.Id));
            cards.Add((ParseOrder(shown.Id), StripInteraction(BuildCard(shown)) with { PointerEvents = UiPointerEvents.None }));
        }
        cards.Sort(static (a, b) => a.Order.CompareTo(b.Order));

        return new UiNode
        {
            Key = "toasts",
            Portal = new UiPortal(UiLayer.Toast),
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Right = t.Size.Island.Gap + t.Space[3],
                Bottom = t.Size.StatusBar + t.Space[3],
                Width = ToastWidth,
                FlexDirection = FlexDirection.Column,
                Gap = t.Space[2],
            },
            Children = cards.Select(static c => c.Node).ToArray(),
        };
    }

    private void Keep(List<ToastEntry> kept)
    {
        var until = _now() + _exitMs;
        foreach (var e in _entries)
        {
            if (!kept.Any(k => string.Equals(k.Id, e.Id, StringComparison.Ordinal)))
                _leaving.Add((new ShownToast(e.Id, e.Toast, e.Count), until));
        }
        _entries = kept;
    }

    private double DurationOf(EditorToast toast) =>
        toast.Kind == ToastKind.Error || (toast.Actions?.Count ?? 0) > 0
            ? double.PositiveInfinity
            : toast.Kind == ToastKind.Warning
                ? _toastWarningMs
                : _toastInfoMs;

    private static string KeyOf(EditorToast toast)
    {
        if (toast.Key is not null) return toast.Key;
        var detail = toast.LocalizedDetail?.Invoke(MessageCatalog.EnUs) ?? toast.Detail ?? string.Empty;
        return $"{toast.Kind}\n{toast.Text(MessageCatalog.EnUs)}\n{detail}";
    }

    private static UiNode LineNode(DesignTokens t, string key, string content, UiColor color, bool verbatim = false, int? maxLines = null) =>
        new()
        {
            Key = key,
            Text = new UiText(content, EditorControls.TextStyleOf(t.Type.Body), Verbatim: verbatim, Wrap: TextWrap.Word, MaxLines: maxLines),
            Style = new UiStyle { Color = color, FlexShrink = 1, MinWidth = 0 },
        };

    private static int ParseOrder(string id) =>
        id.StartsWith("toast-", StringComparison.Ordinal) &&
        int.TryParse(id.AsSpan("toast-".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n
            : 0;

    private static UiNode StripInteraction(UiNode node) =>
        node with
        {
            Role = null,
            Name = null,
            Tooltip = null,
            Children = node.Children?.Select(StripInteraction).ToArray(),
        };
}
