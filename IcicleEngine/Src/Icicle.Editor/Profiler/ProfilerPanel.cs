using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Profiler;

/// <summary>One CPU schedule timing entry within a recorded step.</summary>
public sealed record ProfilerScheduleTiming(string Schedule, double WallMs);

/// <summary>One GPU render pass timing entry within a recorded frame.</summary>
public sealed record ProfilerGpuPassTiming(string Id, double Ms);

/// <summary>Merged CPU Step Profile and GPU Frame Profile for a single step.</summary>
public sealed record ProfilerFrame(
    int Step,
    double CpuMs,
    double GpuMs,
    ImmutableArray<ProfilerScheduleTiming> Schedules,
    ImmutableArray<ProfilerGpuPassTiming> GpuPasses);

public sealed record ProfilerOptions(
    Func<AppSession> World,
    Func<bool> IsOpen,
    Action Rebuild,
    IReadOnlyList<AppSession>? Sessions = null);

/// <summary>
/// The Profiler Panel: polls CPU Step Profiles (<c>perf.profiles</c>) and GPU Frame Profiles
/// (<c>render.gpu_profiles</c>), maintains a 120-frame sorted ring buffer, renders a threshold-colored
/// frame-time bar chart, and breaks down the selected step by CPU Schedule and GPU Render Pass.
/// </summary>
public sealed class ProfilerPanel : IEditorPanel
{
    public const int MaxFrames = 120;
    public const double PollIntervalMs = 150.0;

    private static readonly JsonObject ToggleRecordSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject> { ["recording"] = JsonSchemaValidator.BoolSchema() });

    private static readonly JsonObject TogglePassTimingSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject> { ["enabled"] = JsonSchemaValidator.BoolSchema() });

    private static readonly JsonObject SelectStepSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject> { ["step"] = JsonSchemaValidator.IntegerSchema(min: 0) });

    private readonly ProfilerOptions _options;
    private readonly List<ProfilerFrame> _frames = [];
    private readonly Dictionary<int, ProfilerFrame> _byStep = [];
    private readonly ConditionalWeakTable<AppSession, object> _subscribed = new();

    private bool _recording = true;
    private bool _passTiming;
    private bool _gpuUnavailable;
    private long? _cpuCursor;
    private long? _gpuCursor;
    private AppSession? _lastApp;
    private double _lastPollMs = -PollIntervalMs;
    private bool _inFlight;
    private int? _selectedStep;
    private int _era;
    private int _version;

    public ProfilerPanel(ProfilerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.Sessions is not null)
        {
            foreach (var session in options.Sessions)
                EnsureSubscribed(session);
        }
    }

    /// <inheritdoc />
    public int Version => _version;

    private void Bump()
    {
        _version++;
        _options.Rebuild();
    }

    private void Reset()
    {
        _era++;
        _frames.Clear();
        _byStep.Clear();
        _cpuCursor = null;
        _gpuCursor = null;
        _selectedStep = null;
    }

    private void EnsureSubscribed(AppSession session)
    {
        if (_subscribed.TryGetValue(session, out _)) return;
        _subscribed.Add(session, new object());
        session.OnReplaced(() =>
        {
            if (ReferenceEquals(session, _lastApp) || ReferenceEquals(session, _options.World()))
            {
                Reset();
                Bump();
            }
        });
    }

    private void InsertSorted(ProfilerFrame frame)
    {
        if (_frames.Count == 0 || frame.Step > _frames[^1].Step)
        {
            _frames.Add(frame);
            return;
        }
        var lo = 0;
        var hi = _frames.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (_frames[mid].Step < frame.Step) lo = mid + 1;
            else hi = mid;
        }
        _frames.Insert(lo, frame);
    }

    private bool MergeEntries(JsonArray? cpuEntries, JsonArray? gpuEntries)
    {
        var changed = false;
        if (cpuEntries is not null)
        {
            foreach (var item in cpuEntries)
            {
                if (item is not JsonObject c || !JsonNodeHelpers.TryGetInt64(c["step"], out var stepLong))
                    continue;
                var step = (int)stepLong;
                var wallMs = JsonNodeHelpers.TryGetDouble(c["wallMs"], out var w) ? w : 0.0;
                var schedules = ParseSchedules(c["schedules"] as JsonArray);
                if (_byStep.TryGetValue(step, out var existing))
                {
                    var updated = existing with { CpuMs = wallMs, Schedules = schedules };
                    _byStep[step] = updated;
                    var idx = _frames.FindIndex(f => f.Step == step);
                    if (idx >= 0) _frames[idx] = updated;
                }
                else
                {
                    var created = new ProfilerFrame(step, wallMs, 0.0, schedules, []);
                    _byStep[step] = created;
                    InsertSorted(created);
                }
                changed = true;
            }
        }

        if (gpuEntries is not null)
        {
            foreach (var item in gpuEntries)
            {
                if (item is not JsonObject g || !JsonNodeHelpers.TryGetInt64(g["step"], out var stepLong))
                    continue;
                var step = (int)stepLong;
                var ms = JsonNodeHelpers.TryGetDouble(g["ms"], out var gm) ? gm : 0.0;
                var passes = ParsePasses(g["passes"] as JsonArray);
                if (_byStep.TryGetValue(step, out var existing))
                {
                    var updated = existing with
                    {
                        GpuMs = ms,
                        GpuPasses = passes.Length > 0 ? passes : existing.GpuPasses,
                    };
                    _byStep[step] = updated;
                    var idx = _frames.FindIndex(f => f.Step == step);
                    if (idx >= 0) _frames[idx] = updated;
                }
                else
                {
                    var created = new ProfilerFrame(step, 0.0, ms, [], passes);
                    _byStep[step] = created;
                    InsertSorted(created);
                }
                changed = true;
            }
        }

        if (_frames.Count > MaxFrames)
        {
            var excess = _frames.Count - MaxFrames;
            for (var i = 0; i < excess; i++)
                _byStep.Remove(_frames[i].Step);
            _frames.RemoveRange(0, excess);
        }

        if (_selectedStep.HasValue && !_byStep.ContainsKey(_selectedStep.Value))
            _selectedStep = null;

        return changed;
    }

    private static ImmutableArray<ProfilerScheduleTiming> ParseSchedules(JsonArray? arr)
    {
        if (arr is null || arr.Count == 0) return [];
        var builder = ImmutableArray.CreateBuilder<ProfilerScheduleTiming>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;
            var name = JsonNodeHelpers.TryGetString(obj["schedule"], out var s) ? s : string.Empty;
            var wallMs = JsonNodeHelpers.TryGetDouble(obj["wallMs"], out var w) ? w : 0.0;
            builder.Add(new ProfilerScheduleTiming(name, wallMs));
        }
        return builder.ToImmutable();
    }

    private static ImmutableArray<ProfilerGpuPassTiming> ParsePasses(JsonArray? arr)
    {
        if (arr is null || arr.Count == 0) return [];
        var builder = ImmutableArray.CreateBuilder<ProfilerGpuPassTiming>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;
            var id = JsonNodeHelpers.TryGetString(obj["id"], out var s) ? s : string.Empty;
            var ms = JsonNodeHelpers.TryGetDouble(obj["ms"], out var m) ? m : 0.0;
            builder.Add(new ProfilerGpuPassTiming(id, ms));
        }
        return builder.ToImmutable();
    }

    private static async Task<JsonObject?> SafeCallAsync(AppSession app, string method, JsonObject parameters)
    {
        try
        {
            return await app.CallAsync(method, parameters) as JsonObject;
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("profiler.read", ex);
            return null;
        }
    }

    private async Task PollAsync()
    {
        if (_inFlight || !_recording) return;
        var app = _options.World();
        EnsureSubscribed(app);
        if (!ReferenceEquals(app, _lastApp))
        {
            _lastApp = app;
            Reset();
        }
        var at = _era;
        _inFlight = true;
        try
        {
            var cpuParams = new JsonObject { ["limit"] = MaxFrames };
            if (_cpuCursor.HasValue) cpuParams["since"] = _cpuCursor.Value;
            var gpuParams = new JsonObject { ["limit"] = MaxFrames };
            if (_gpuCursor.HasValue) gpuParams["since"] = _gpuCursor.Value;

            var cpuTask = SafeCallAsync(app, "perf.profiles", cpuParams);
            var gpuTask = SafeCallAsync(app, "render.gpu_profiles", gpuParams);
            await Task.WhenAll(cpuTask, gpuTask);
            if (at != _era) return;

            var cpuRes = cpuTask.Result;
            var gpuRes = gpuTask.Result;
            if (cpuRes is not null && JsonNodeHelpers.TryGetInt64(cpuRes["cursor"], out var cc))
                _cpuCursor = cc;
            var flagsChanged = false;
            if (gpuRes is not null)
            {
                if (JsonNodeHelpers.TryGetInt64(gpuRes["cursor"], out var gc))
                    _gpuCursor = gc;
                if (JsonNodeHelpers.TryGetBool(gpuRes["passTiming"], out var pt) && pt != _passTiming)
                {
                    _passTiming = pt;
                    flagsChanged = true;
                }
                var unavail = JsonNodeHelpers.TryGetString(gpuRes["gpuUnavailable"], out var gu) &&
                    string.Equals(gu, "unsupported", StringComparison.Ordinal);
                if (unavail != _gpuUnavailable)
                {
                    _gpuUnavailable = unavail;
                    flagsChanged = true;
                }
            }
            var merged = MergeEntries(cpuRes?["profiles"] as JsonArray, gpuRes?["profiles"] as JsonArray);
            if (merged || flagsChanged) Bump();
        }
        finally
        {
            _inFlight = false;
        }
    }

    private async Task SetPassTimingAsync(bool next)
    {
        var at = _era;
        var prev = _passTiming;
        _passTiming = next;
        Bump();
        try
        {
            await _options.World().CallAsync("render.set_pass_timing", new JsonObject { ["enabled"] = next });
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("profiler.pass_timing", ex);
            if (at != _era) return;
            _passTiming = prev;
            Bump();
        }
    }

    private static UiColor BarColor(double ms, DesignTokens tokens) =>
        ms > 33.3 ? tokens.Color.Status.Danger :
        ms > 16.6 ? tokens.Color.Status.Warning :
        tokens.Color.Accent.Base;

    /// <summary>Resets recorded history when a new project opens.</summary>
    public void Opened()
    {
        Reset();
        _lastApp = null;
        _lastPollMs = -PollIntervalMs;
        Bump();
    }

    /// <summary>Once per frame: triggers throttled profile polling when open and recording.</summary>
    public void Frame(double dt, double nowMs)
    {
        _ = dt;
        if (!_options.IsOpen() || !_recording) return;
        if (nowMs - _lastPollMs < PollIntervalMs) return;
        _lastPollMs = nowMs;
        EditorAsync.Track(PollAsync(), "profiler.poll");
    }

    /// <summary>Snapshot exposed via <c>editor.state</c>.</summary>
    public EditorProfilerState State() =>
        new(_recording, _passTiming, _frames.Count, _selectedStep);

    /// <inheritdoc />
    public IReadOnlyList<UiNode> Actions(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        return
        [
            EditorControls.IconButton(t, new IconButtonSpec(
                Key: "profiler-record",
                Icon: _recording ? IconName.Pause : IconName.Play,
                Tooltip: new UiTooltip(msg.Get(_recording ? I18nKeys.ProfilerPause : I18nKeys.ProfilerRecord)),
                On: _recording,
                OnClick: _ =>
                {
                    _recording = !_recording;
                    Bump();
                })),
            EditorControls.IconButton(t, new IconButtonSpec(
                Key: "profiler-pass-timing",
                Icon: IconName.Profiler,
                Tooltip: new UiTooltip(msg.Get(I18nKeys.ProfilerPassTiming)),
                On: _passTiming,
                OnClick: e => EditorAsync.Track(SetPassTimingAsync(!_passTiming), "profiler.pass_timing"))),
            EditorControls.IconButton(t, new IconButtonSpec(
                Key: "profiler-clear",
                Icon: IconName.Delete,
                Tooltip: new UiTooltip(msg.Get(I18nKeys.ProfilerClear)),
                OnClick: _ =>
                {
                    Reset();
                    Bump();
                })),
        ];
    }

    /// <inheritdoc />
    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        if (_frames.Count == 0)
            return EditorControls.EmptyState(ctx, "profiler-empty", msg.Get(I18nKeys.ProfilerEmpty));

        var active = _selectedStep.HasValue && _byStep.TryGetValue(_selectedStep.Value, out var picked)
            ? picked
            : _frames[^1];
        var totalMs = Math.Max(Math.Max(active.CpuMs, active.GpuMs), 0.01);
        var fps = Math.Min(9999.0, 1000.0 / totalMs).ToString("F0", CultureInfo.InvariantCulture);
        var maxBarMs = 33.3;
        foreach (var f in _frames)
        {
            var ms = Math.Max(f.CpuMs, f.GpuMs);
            if (ms > maxBarMs) maxBarMs = ms;
        }

        var bars = new UiNode[_frames.Count];
        for (var i = 0; i < _frames.Count; i++)
        {
            var f = _frames[i];
            var ms = Math.Max(f.CpuMs, f.GpuMs);
            var h = Math.Clamp(Math.Round((ms / maxBarMs) * 64.0), 3.0, 64.0);
            var selected = f.Step == active.Step;
            var step = f.Step;
            bars[i] = new UiNode
            {
                Key = string.Create(CultureInfo.InvariantCulture, $"bar-{step}"),
                Role = UiRole.Button,
                Name = msg.Format(I18nKeys.ProfilerStepLabel, ("step", step)),
                Style = new UiStyle
                {
                    Width = 5.0,
                    Height = h,
                    FlexShrink = 0.0,
                    Background = selected ? t.Color.Text.Primary : BarColor(ms, t),
                    Radius = 1.0,
                },
                OnClick = _ =>
                {
                    _selectedStep = step;
                    Bump();
                },
            };
        }

        var mono = EditorControls.TextStyleOf(t.Type.Mono);
        var caption = EditorControls.TextStyleOf(t.Type.Caption);

        var cpuRows = new List<UiNode>(active.Schedules.Length + 1)
        {
            new()
            {
                Key = "cpu-head",
                Style = new UiStyle { Color = t.Color.Text.Secondary },
                Text = new UiText(msg.Get(I18nKeys.ProfilerCpuSchedules), caption),
            },
        };
        foreach (var s in active.Schedules)
        {
            cpuRows.Add(new UiNode
            {
                Key = $"cpu-{s.Schedule}",
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    JustifyContent = JustifyContent.SpaceBetween,
                    Padding = new Edges(2.0, 6.0, 2.0, 6.0),
                },
                Children =
                [
                    new UiNode
                    {
                        Key = "name",
                        Style = new UiStyle { Color = t.Color.Text.Primary },
                        Text = new UiText(s.Schedule, mono, Verbatim: true),
                    },
                    new UiNode
                    {
                        Key = "ms",
                        Style = new UiStyle { Color = t.Color.Text.Secondary },
                        Text = new UiText(string.Create(CultureInfo.InvariantCulture, $"{s.WallMs:F2} ms"), mono, Verbatim: true),
                    },
                ],
            });
        }

        var gpuRows = new List<UiNode>(Math.Max(2, active.GpuPasses.Length + 1))
        {
            new()
            {
                Key = "gpu-head",
                Style = new UiStyle { Color = t.Color.Text.Secondary },
                Text = new UiText(msg.Get(I18nKeys.ProfilerGpuPasses), caption),
            },
        };
        if (_gpuUnavailable)
        {
            gpuRows.Add(new UiNode
            {
                Key = "gpu-unavail",
                Style = new UiStyle { Padding = new Edges(4.0, 6.0, 4.0, 6.0), Color = t.Color.Text.Secondary },
                Text = new UiText(msg.Get(I18nKeys.ProfilerGpuUnavailable), caption),
            });
        }
        else if (active.GpuPasses.Length == 0)
        {
            gpuRows.Add(new UiNode
            {
                Key = "gpu-hint",
                Style = new UiStyle { Padding = new Edges(4.0, 6.0, 4.0, 6.0), Color = t.Color.Text.Secondary },
                Text = new UiText(msg.Get(I18nKeys.ProfilerPassTimingOff), caption),
            });
        }
        else
        {
            foreach (var p in active.GpuPasses)
            {
                gpuRows.Add(new UiNode
                {
                    Key = $"gpu-{p.Id}",
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Row,
                        JustifyContent = JustifyContent.SpaceBetween,
                        Padding = new Edges(2.0, 6.0, 2.0, 6.0),
                    },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "name",
                            Style = new UiStyle { Color = t.Color.Text.Primary },
                            Text = new UiText(p.Id, mono, Verbatim: true),
                        },
                        new UiNode
                        {
                            Key = "ms",
                            Style = new UiStyle { Color = t.Color.Text.Secondary },
                            Text = new UiText(string.Create(CultureInfo.InvariantCulture, $"{p.Ms:F2} ms"), mono, Verbatim: true),
                        },
                    ],
                });
            }
        }

        return new UiNode
        {
            Key = "profiler-root",
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                FlexDirection = FlexDirection.Column,
                Gap = t.Space[2],
                Padding = t.Space[2],
                Overflow = OverflowMode.Clip,
            },
            Children =
            [
                new UiNode
                {
                    Key = "profiler-summary",
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Row,
                        JustifyContent = JustifyContent.SpaceBetween,
                        AlignItems = AlignItems.Center,
                    },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "step",
                            Style = new UiStyle { Color = t.Color.Text.Primary },
                            Text = new UiText(msg.Format(I18nKeys.ProfilerStepLabel, ("step", active.Step)), EditorControls.TextStyleOf(t.Type.Body)),
                        },
                        new UiNode
                        {
                            Key = "metrics",
                            Style = new UiStyle { Color = t.Color.Text.Secondary },
                            Text = new UiText(
                                msg.Format(
                                    I18nKeys.ProfilerSummary,
                                    ("fps", fps),
                                    ("cpu", active.CpuMs.ToString("F2", CultureInfo.InvariantCulture)),
                                    ("gpu", active.GpuMs.ToString("F2", CultureInfo.InvariantCulture))),
                                mono),
                        },
                    ],
                },
                new UiNode
                {
                    Key = "profiler-bars",
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.End,
                        Height = 68.0,
                        Gap = 1.0,
                        Padding = new Edges(2.0, 4.0, 2.0, 4.0),
                        Background = t.Color.Surface.Input,
                        Radius = t.Radius.Sm,
                        Overflow = OverflowMode.Clip,
                    },
                    Children = bars,
                },
                new UiNode
                {
                    Key = "profiler-details",
                    Style = new UiStyle
                    {
                        FlexGrow = 1.0,
                        FlexDirection = FlexDirection.Row,
                        Gap = t.Space[3],
                        Overflow = OverflowMode.Scroll,
                    },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "cpu-col",
                            Style = new UiStyle { FlexGrow = 1.0, FlexDirection = FlexDirection.Column, Gap = 2.0 },
                            Children = cpuRows,
                        },
                        new UiNode
                        {
                            Key = "gpu-col",
                            Style = new UiStyle { FlexGrow = 1.0, FlexDirection = FlexDirection.Column, Gap = 2.0 },
                            Children = gpuRows,
                        },
                    ],
                },
            ],
        };
    }

    /// <summary>Registers all four <c>profiler.*</c> Editor commands.</summary>
    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);

        commands.Register(new EditorCommand(
            Id: "profiler.toggle-record",
            Title: static m => m.Get(I18nKeys.ProfilerToggleRecord),
            Run: (_, args) =>
            {
                _recording = args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["recording"], out var r)
                    ? r
                    : !_recording;
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Play,
            ParamsSchema = ToggleRecordSchema,
            Checked = _ => _recording,
        });

        commands.Register(new EditorCommand(
            Id: "profiler.toggle-pass-timing",
            Title: static m => m.Get(I18nKeys.ProfilerPassTiming),
            Run: async (_, args) =>
            {
                var next = args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["enabled"], out var en)
                    ? en
                    : !_passTiming;
                await SetPassTimingAsync(next);
                return null;
            })
        {
            Icon = IconName.Profiler,
            ParamsSchema = TogglePassTimingSchema,
            Checked = _ => _passTiming,
        });

        commands.Register(new EditorCommand(
            Id: "profiler.clear",
            Title: static m => m.Get(I18nKeys.ProfilerClear),
            Run: (_, _) =>
            {
                Reset();
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Delete,
        });

        commands.Register(new EditorCommand(
            Id: "profiler.select-step",
            Title: static m => m.Get(I18nKeys.ProfilerSelectStep),
            Run: (_, args) =>
            {
                if (args is JsonObject obj && JsonNodeHelpers.TryGetInt64(obj["step"], out var stepLong))
                {
                    var step = (int)stepLong;
                    if (!_byStep.ContainsKey(step))
                        throw new InvalidOperationException($"No recorded profiler frame for step {step}.");
                    _selectedStep = step;
                }
                else
                {
                    _selectedStep = null;
                }
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = SelectStepSchema,
        });
    }
}
