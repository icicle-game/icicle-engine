using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Viewport;

/// <summary>
/// The stats over one App's view. While shown it polls at most four times a second
/// (<c>render.frame_stats</c>, <c>app.info</c>, <c>perf.profiles</c>, and per shown group <c>render.gpu_profiles</c>,
/// <c>perf.counters</c>, <c>perf.memory</c>) and builds the <c>unit</c> readout for the view's corner and the
/// shown tables for its middle.
/// </summary>
public sealed class FrameStatsOverlay
{
    public const double CompassSize = 64.0;
    public const double ChromeInset = 8.0;

    /// <summary>Most rows one table lists, slowest first.</summary>
    public const int MaxRows = 25;

    /// <summary>Time a row's bar fills: one frame at 60 fps.</summary>
    public const double BarMs = 1000.0 / 60.0;

    private const double IdleFps = 10.0;
    private const double NameWidth = 260.0;
    private const double NumberWidth = 64.0;

    private sealed record Snapshot(
        double Fps,
        double? GpuMs,
        bool Paused,
        PerfTimings Timings,
        bool GpuUnsupported,
        JsonObject? Counters,
        JsonObject? Memory,
        JsonObject? GpuMemory);

    private readonly AppSession _app;
    private readonly string _owner;
    private readonly StatGroups _groups;
    private readonly Action _changed;
    private readonly PerfStatsWindow _window = new();

    private double _lastPoll = double.NegativeInfinity;
    private bool _reading;
    private bool _shown;
    private int _turn;
    private long? _cpuSince;
    private long? _gpuSince;
    private Snapshot? _last;

    public FrameStatsOverlay(AppSession app, string owner, StatGroups groups, Action changed)
    {
        _app = app ?? throw new ArgumentNullException(nameof(app));
        ArgumentException.ThrowIfNullOrEmpty(owner);
        _owner = owner;
        _groups = groups ?? throw new ArgumentNullException(nameof(groups));
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        _app.OnReplaced(() =>
        {
            Forget();
            if (_shown) Changed();
        });
        _groups.Changed += () =>
        {
            if (!_shown) return;
            // Steps read before a group turned on lack its data (spans, pass times): start the window afresh.
            _turn++;
            _window.Clear();
            _lastPoll = double.NegativeInfinity;
            Changed();
        };
    }

    /// <summary>Bumped whenever what <see cref="BuildCorner"/> or <see cref="BuildTables"/> return may change.</summary>
    public int Version { get; private set; }

    /// <summary>Builds <c>render.set_screen_layout</c> parameters inset clear of viewport toolbars and compass.</summary>
    public static JsonObject ScreenLayout(DesignTokens tokens, double scale, string window, double bottom = 0.0)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var top = ChromeInset + tokens.Size.Toolbar + ChromeInset;
        var inset = new JsonObject { ["top"] = top };
        if (bottom > 0.0) inset["bottom"] = bottom + 2.0 * ChromeInset;
        return new JsonObject
        {
            ["window"] = window,
            ["scale"] = scale,
            ["inset"] = inset,
        };
    }

    /// <summary>Builds <c>render.set_screen_layout</c> parameters with explicit logical edge insets.</summary>
    public static JsonObject ScreenLayout(double scale, string window, double top, double right, double bottom, double left) =>
        new()
        {
            ["window"] = window,
            ["scale"] = scale,
            ["inset"] = new JsonObject
            {
                ["top"] = top,
                ["right"] = right,
                ["bottom"] = bottom,
                ["left"] = left,
            },
        };

    /// <summary>Once per frame: polls while <paramref name="shown"/>, and holds GPU pass timing while the <c>gpu</c> table is shown.</summary>
    public void Frame(double now, bool shown)
    {
        if (!shown)
        {
            Hide();
            return;
        }
        if (!_shown)
        {
            _shown = true;
            _lastPoll = double.NegativeInfinity;
            Changed();
        }
        if (_reading || now - _lastPoll < AppSession.StatsMs) return;
        _lastPoll = now;
        EditorAsync.Track(_app.HoldPassTimingAsync(_owner, _groups.Has(StatGroups.Gpu)), "frame_stats.pass_timing");
        _reading = true;
        EditorAsync.Track(PollAsync(_turn), "frame_stats.poll");
    }

    public void Hide()
    {
        if (!_shown) return;
        _shown = false;
        Forget();
        EditorAsync.Track(_app.HoldPassTimingAsync(_owner, false), "frame_stats.pass_timing");
        Changed();
    }

    private void Forget()
    {
        _turn++;
        _lastPoll = double.NegativeInfinity;
        _cpuSince = null;
        _gpuSince = null;
        _window.Clear();
        _last = null;
    }

    private void Changed()
    {
        Version++;
        _changed();
    }

    private async Task PollAsync(int mine)
    {
        try
        {
            var systems = _groups.Has(StatGroups.Systems);
            // The App keeps the last 300 Steps; reading them all lets the first poll and fast Steps catch up at once.
            var cpuParams = new JsonObject { ["limit"] = 300, ["spans"] = systems };
            if (_cpuSince.HasValue) cpuParams["since"] = _cpuSince.Value;
            var statsTask = TryCallAsync("render.frame_stats", null);
            var infoTask = TryCallAsync("app.info", null);
            var cpuTask = TryCallAsync("perf.profiles", cpuParams);
            Task<JsonNode?>? gpuTask = null;
            if (_groups.Has(StatGroups.Gpu))
            {
                var gpuParams = new JsonObject { ["limit"] = 120 };
                if (_gpuSince.HasValue) gpuParams["since"] = _gpuSince.Value;
                gpuTask = TryCallAsync("render.gpu_profiles", gpuParams);
            }
            var countersTask = _groups.Has(StatGroups.Counters) ? TryCallAsync("perf.counters", null) : null;
            var memoryTask = _groups.Has(StatGroups.Memory) ? TryCallAsync("perf.memory", null) : null;
            await Task.WhenAll(new[] { statsTask, infoTask, cpuTask, gpuTask, countersTask, memoryTask }.OfType<Task<JsonNode?>>());
            if (mine != _turn) return;

            if (cpuTask.Result is JsonObject cpu)
            {
                if (cpu["profiles"] is JsonArray profiles) _window.AddCpu(profiles);
                if (JsonNodeHelpers.TryGetInt64(cpu["cursor"], out var c)) _cpuSince = c;
            }
            var gpuUnsupported = false;
            if (gpuTask?.Result is JsonObject gpu)
            {
                if (gpu["profiles"] is JsonArray profiles) _window.AddGpu(profiles);
                if (JsonNodeHelpers.TryGetInt64(gpu["cursor"], out var c)) _gpuSince = c;
                gpuUnsupported = JsonNodeHelpers.TryGetString(gpu["gpuUnavailable"], out var why) && why == "unsupported";
            }
            var stats = statsTask.Result as JsonObject;
            _last = new Snapshot(
                JsonNodeHelpers.TryGetDouble(stats?["completedFps"], out var fps) ? fps : 0.0,
                JsonNodeHelpers.TryGetDouble(stats?["gpuFrameMs"], out var gpuMs) ? gpuMs : null,
                infoTask.Result is JsonObject info && JsonNodeHelpers.TryGetBool(info["paused"], out var p) && p,
                _window.Read(),
                gpuUnsupported,
                countersTask?.Result?["counters"] as JsonObject,
                memoryTask?.Result as JsonObject,
                stats?["gpuMemory"] as JsonObject);
            Changed();
        }
        finally
        {
            _reading = false;
        }
    }

    private async Task<JsonNode?> TryCallAsync(string method, JsonObject? parameters)
    {
        try { return await _app.CallAsync(method, parameters); }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected($"frame_stats:{method}", ex);
            return null;
        }
    }

    /// <summary>
    /// The readout at the view's top right below its toolbar and the tables centered between
    /// <paramref name="top"/> and <paramref name="bottom"/>, positioned for a view whose children are absolute.
    /// </summary>
    public List<UiNode> BuildPlaced(DesignTokens t, MessageCatalog m, bool compact, double top, double bottom, double viewWidth, double viewHeight)
    {
        var placed = new List<UiNode>(2);
        var corner = BuildCorner(t, m, compact);
        // The tables start below the corner readout so a wide table never hides under it.
        var tablesTop = corner is null ? top : top + CornerHeight(corner) + ChromeInset;
        if (BuildTables(t, m, viewHeight - tablesTop - bottom, viewWidth - 2.0 * ChromeInset) is { } tables)
        {
            placed.Add(new UiNode
            {
                Key = "stats-middle",
                PointerEvents = UiPointerEvents.None,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = ChromeInset,
                    Right = ChromeInset,
                    Top = tablesTop,
                    Bottom = bottom,
                    JustifyContent = JustifyContent.Center,
                    AlignItems = AlignItems.Center,
                    Overflow = OverflowMode.Clip,
                },
                Children = [tables],
            });
        }
        if (corner is not null)
        {
            placed.Add(new UiNode
            {
                Key = "stats-corner",
                PointerEvents = UiPointerEvents.None,
                Style = new UiStyle { Position = PositionMode.Absolute, Right = ChromeInset, Top = top },
                Children = [corner],
            });
        }
        return placed;
    }

    private static double CornerHeight(UiNode corner) => (corner.Children?.Count ?? 0) * 16.0 + 8.0;

    /// <summary>The <c>unit</c> readout (frame, CPU and GPU times); just the frame line when <paramref name="compact"/>.</summary>
    public UiNode? BuildCorner(DesignTokens t, MessageCatalog m, bool compact)
    {
        if (!_shown || !_groups.Has(StatGroups.Unit) || _last is not { } s) return null;
        var lines = new List<UiNode>(3);
        if (s.Fps <= 0.0 || (s.Paused && s.Fps <= IdleFps))
        {
            lines.Add(Line(t, "idle", m.Get(I18nKeys.ViewportStatsIdle), t.Color.Text.Secondary));
        }
        else
        {
            var frameMs = 1000.0 / s.Fps;
            lines.Add(Line(t, "frame", m.Format(I18nKeys.ViewportStatsFrame, "fps", s.Fps, "ms", frameMs), TimeColor(t, frameMs)));
            if (!compact && s.Timings.Steps > 0)
                lines.Add(Line(t, "cpu", m.Format(I18nKeys.ViewportStatsCpu, s.Timings.CpuAvgMs), TimeColor(t, s.Timings.CpuAvgMs)));
            if (!compact && s.GpuMs is double gpu)
                lines.Add(Line(t, "gpu", m.Format(I18nKeys.ViewportStatsGpu, gpu), TimeColor(t, gpu)));
        }
        return new UiNode
        {
            Key = "stats-unit",
            PointerEvents = UiPointerEvents.None,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                AlignItems = AlignItems.End,
                Padding = Edges.Symmetric(4.0, 8.0),
                Radius = t.Radius.Sm,
                Background = t.Color.Viewport.Chrome,
            },
            Children = lines,
        };
    }

    /// <summary>
    /// The shown tables for the middle of the view, in two columns when <paramref name="maxWidth"/> holds two and in one
    /// otherwise; null when no table is shown. The tables of a column share the rows that fit in <paramref name="maxHeight"/>,
    /// the shorter ones first, so none is cut off.
    /// </summary>
    public UiNode? BuildTables(DesignTokens t, MessageCatalog m, double maxHeight, double maxWidth)
    {
        if (!_shown || !_groups.AnyTable) return null;
        if (_last is not { } s)
            return Card(t, "stats-tables", [Line(t, "collecting", m.Get(I18nKeys.ViewportStatsCollecting), t.Color.Text.Secondary)]);

        var tables = new List<(string Group, int Want)>();
        if (_groups.Has(StatGroups.Systems)) tables.Add((StatGroups.Systems, s.Timings.Schedules.Length + Math.Min(MaxRows, s.Timings.Systems.Length)));
        if (_groups.Has(StatGroups.Gpu)) tables.Add((StatGroups.Gpu, s.GpuUnsupported ? 0 : Math.Min(MaxRows, s.Timings.GpuPasses.Length)));
        if (_groups.Has(StatGroups.Counters)) tables.Add((StatGroups.Counters, s.Counters?.Count ?? 0));
        if (_groups.Has(StatGroups.Memory)) tables.Add((StatGroups.Memory, 7));

        var columnCount = tables.Count > 1 && maxWidth >= 2.0 * CardWidth + ColumnGap ? 2 : 1;
        var columns = new List<UiNode>(columnCount);
        for (var c = 0; c < columnCount; c++)
        {
            var mine = tables.Where((_, i) => i % columnCount == c).ToList();
            var rows = Share(mine.Select(static x => x.Want).ToArray(), RowsFitting(maxHeight, mine.Count));
            var sections = new List<UiNode>(mine.Count);
            for (var i = 0; i < mine.Count; i++)
            {
                sections.Add(mine[i].Group switch
                {
                    StatGroups.Systems => SystemsTable(t, m, s.Timings, rows[i]),
                    StatGroups.Gpu => GpuTable(t, m, s, rows[i]),
                    StatGroups.Counters => CountersTable(t, m, s.Counters, rows[i]),
                    _ => MemoryTable(t, m, s, rows[i]),
                });
            }
            columns.Add(Card(t, $"stats-column-{c}", sections));
        }
        return new UiNode
        {
            Key = "stats-tables",
            PointerEvents = UiPointerEvents.None,
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Start, Gap = ColumnGap },
            Children = columns,
        };
    }

    private const double ColumnGap = 10.0;
    private const double CardWidth = NameWidth + 3.0 * NumberWidth + 8.0 + 20.0;

    private static UiNode Card(DesignTokens t, string key, List<UiNode> children) => new()
    {
        Key = key,
        PointerEvents = UiPointerEvents.None,
        Style = new UiStyle
        {
            FlexDirection = FlexDirection.Column,
            Gap = 10.0,
            Padding = Edges.Symmetric(8.0, 10.0),
            Radius = t.Radius.Sm,
            Background = t.Color.Viewport.Chrome,
            Overflow = OverflowMode.Clip,
        },
        Children = children,
    };

    private const double RowHeight = 18.0;
    private const double TableChrome = 24.0 + RowHeight + 10.0;

    /// <summary>Rows that fit under <paramref name="tables"/> headers, column rows and gaps in <paramref name="height"/>.</summary>
    public static int RowsFitting(double height, int tables) =>
        Math.Max(0, (int)Math.Floor((height - 20.0 - tables * TableChrome) / RowHeight));

    /// <summary>Splits <paramref name="rows"/> among tables wanting <paramref name="wants"/> rows: smaller wants are met first, the rest share evenly.</summary>
    public static int[] Share(int[] wants, int rows)
    {
        var given = new int[wants.Length];
        var left = rows;
        var order = Enumerable.Range(0, wants.Length).OrderBy(i => wants[i]).ToArray();
        for (var k = 0; k < order.Length; k++)
        {
            var i = order[k];
            given[i] = Math.Min(wants[i], left / (order.Length - k));
            left -= given[i];
        }
        return given;
    }

    private static UiNode SystemsTable(DesignTokens t, MessageCatalog m, PerfTimings timings, int budget)
    {
        var rows = new List<UiNode> { Header(t, "systems", m.Format(I18nKeys.ViewportStatsSystemsHead, ("steps", timings.Steps))) };
        rows.Add(Columns(t, "systems", m.Get(I18nKeys.ViewportStatsName), m.Get(I18nKeys.ViewportStatsCalls), m.Get(I18nKeys.ViewportStatsAvg), m.Get(I18nKeys.ViewportStatsMax)));
        var i = 0;
        foreach (var sc in timings.Schedules.Take(budget))
            rows.Add(TimeRow(t, $"schedule-{sc.Name}", sc.Name, sc, i++, strong: true));
        foreach (var sy in timings.Systems.Take(Math.Min(MaxRows, budget - i)))
            rows.Add(TimeRow(t, $"system-{sy.Group}-{sy.Name}", "  " + sy.Name, sy, i++, strong: false));
        return Table("stats-systems", rows);
    }

    private static UiNode GpuTable(DesignTokens t, MessageCatalog m, Snapshot s, int budget)
    {
        var rows = new List<UiNode> { Header(t, "gpu", m.Format(I18nKeys.ViewportStatsGpuHead, ("frames", s.Timings.GpuFrames))) };
        if (s.GpuUnsupported)
        {
            rows.Add(Line(t, "gpu-unsupported", m.Get(I18nKeys.ViewportStatsGpuUnsupported), t.Color.Text.Secondary));
            return Table("stats-gpu", rows);
        }
        rows.Add(Columns(t, "gpu", m.Get(I18nKeys.ViewportStatsName), m.Get(I18nKeys.ViewportStatsCalls), m.Get(I18nKeys.ViewportStatsAvg), m.Get(I18nKeys.ViewportStatsMax)));
        var i = 0;
        foreach (var pass in s.Timings.GpuPasses.Take(budget))
            rows.Add(TimeRow(t, $"pass-{pass.Group}-{pass.Name}", pass.Name, pass, i++, strong: false));
        return Table("stats-gpu", rows);
    }

    private static UiNode CountersTable(DesignTokens t, MessageCatalog m, JsonObject? counters, int budget)
    {
        var rows = new List<UiNode> { Header(t, "counters", m.Get(I18nKeys.ViewportStatsCountersHead)) };
        rows.Add(Row("columns-counters", 1,
        [
            Cell(t, m.Get(I18nKeys.ViewportStatsName), NameWidth, false, t.Color.Text.Tertiary),
            Cell(t, m.Get(I18nKeys.ViewportStatsValue), NumberWidth * 3.0, true, t.Color.Text.Tertiary),
        ]));
        var i = 0;
        // Renderer counters (draws, dispatches, passes) first, so a short table still shows them.
        var ordered = (counters ?? [])
            .OrderBy(static kv => kv.Key.StartsWith("icicle.render.", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(static kv => kv.Key, StringComparer.Ordinal);
        foreach (var (id, value) in ordered.Take(budget))
        {
            if (JsonNodeHelpers.TryGetDouble(value, out var v))
                rows.Add(ValueRow(t, $"counter-{id}", id, Number(v), i++));
        }
        return Table("stats-counters", rows);
    }

    private static UiNode MemoryTable(DesignTokens t, MessageCatalog m, Snapshot s, int budget)
    {
        var rows = new List<UiNode> { Header(t, "memory", m.Get(I18nKeys.ViewportStatsMemoryHead)) };
        var i = 0;
        void Add(string key, string label, string value)
        {
            if (i < budget) rows.Add(ValueRow(t, $"memory-{key}", label, value, i++));
        }
        if (s.Memory is { } mem)
        {
            if (JsonNodeHelpers.TryGetDouble(mem["gcHeapBytes"], out var heap)) Add("heap", m.Get(I18nKeys.ViewportStatsGcHeap), Bytes(heap));
            if (JsonNodeHelpers.TryGetDouble(mem["workingSetBytes"], out var ws)) Add("process", m.Get(I18nKeys.ViewportStatsWorkingSet), Bytes(ws));
            if (JsonNodeHelpers.TryGetDouble(mem["allocatedBytes"], out var alloc)) Add("allocated", m.Get(I18nKeys.ViewportStatsAllocated), Bytes(alloc));
            if (mem["gcCounts"] is JsonArray counts)
                Add("gc", m.Get(I18nKeys.ViewportStatsGcCount), string.Join(" / ", counts.Select(static c => c?.ToJsonString() ?? "0")));
            if (JsonNodeHelpers.TryGetDouble(mem["gcPauseMs"], out var pause)) Add("pause", m.Get(I18nKeys.ViewportStatsGcPause), Ms(pause));
        }
        if (s.GpuMemory is { } gpu)
        {
            if (JsonNodeHelpers.TryGetDouble(gpu["bufferBytes"], out var bb) && JsonNodeHelpers.TryGetInt64(gpu["buffers"], out var bn))
                Add("gpu-buffers", m.Format(I18nKeys.ViewportStatsGpuBuffers, ("count", bn)), Bytes(bb));
            if (JsonNodeHelpers.TryGetDouble(gpu["textureBytes"], out var tb) && JsonNodeHelpers.TryGetInt64(gpu["textures"], out var tn))
                Add("gpu-textures", m.Format(I18nKeys.ViewportStatsGpuTextures, ("count", tn)), Bytes(tb));
        }
        return Table("stats-memory", rows);
    }

    private static UiNode Table(string key, List<UiNode> rows) => new()
    {
        Key = key,
        Style = new UiStyle { FlexDirection = FlexDirection.Column },
        Children = rows,
    };

    private static TextStyle Mono(DesignTokens t) => EditorControls.TextStyleOf(t.Type.Mono);

    private static UiNode Line(DesignTokens t, string key, string text, UiColor color) => new()
    {
        Key = key,
        Style = new UiStyle { Color = color },
        Text = new UiText(text, Mono(t)),
    };

    private static UiNode Header(DesignTokens t, string key, string text) => new()
    {
        Key = $"head-{key}",
        Style = new UiStyle { Color = t.Color.Text.Primary, Padding = Edges.Symmetric(2.0, 4.0) },
        Text = new UiText(text, EditorControls.TextStyleOf(t.Type.BodyStrong)),
    };

    private static UiNode Cell(DesignTokens t, string text, double width, bool number, UiColor color) => new()
    {
        Style = new UiStyle { Width = width, FlexShrink = number ? 0.0 : 1.0, Color = color },
        Text = new UiText(text, Mono(t), MaxLines: 1, Align: number ? TextAlign.End : TextAlign.Start),
    };

    private static UiNode Row(string key, int index, List<UiNode> cells) => new()
    {
        Key = key,
        Style = new UiStyle
        {
            Position = PositionMode.Relative,
            FlexDirection = FlexDirection.Row,
            Padding = Edges.Symmetric(1.0, 4.0),
            Background = index % 2 == 0 ? new UiColor(1.0, 1.0, 1.0, 0.04) : null,
        },
        Children = cells,
    };

    private static UiNode Columns(DesignTokens t, string key, string name, string calls, string avg, string max)
    {
        var cells = new List<UiNode> { Cell(t, name, NameWidth, false, t.Color.Text.Tertiary) };
        foreach (var n in new[] { calls, avg, max }) cells.Add(Cell(t, n, NumberWidth, true, t.Color.Text.Tertiary));
        return Row($"columns-{key}", 1, cells);
    }

    private static UiNode TimeRow(DesignTokens t, string key, string name, PerfTiming timing, int index, bool strong)
    {
        var ink = strong ? t.Color.Text.Primary : t.Color.Text.Secondary;
        var row = Row(key, index,
        [
            Cell(t, name, NameWidth, false, ink),
            Cell(t, timing.Calls.ToString("0.#", CultureInfo.InvariantCulture), NumberWidth, true, ink),
            Cell(t, Ms(timing.AvgMs), NumberWidth, true, TimeColor(t, timing.AvgMs, ink)),
            Cell(t, Ms(timing.MaxMs), NumberWidth, true, TimeColor(t, timing.MaxMs, ink)),
        ]);
        var bar = new UiNode
        {
            Key = "bar",
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = 0.0,
                Top = 0.0,
                Bottom = 0.0,
                Width = DimensionValue.Percent(Math.Clamp(timing.AvgMs / BarMs, 0.0, 1.0) * 100.0),
                Background = t.Color.Status.DangerMuted,
            },
        };
        return row with { Children = [bar, .. row.Children!] };
    }

    private static UiNode ValueRow(DesignTokens t, string key, string name, string value, int index) => Row(key, index,
    [
        Cell(t, name, NameWidth, false, t.Color.Text.Secondary),
        Cell(t, value, NumberWidth * 3.0, true, t.Color.Text.Primary),
    ]);

    private static UiColor TimeColor(DesignTokens t, double ms) => TimeColor(t, ms, t.Color.Status.Success);

    private static UiColor TimeColor(DesignTokens t, double ms, UiColor fine) =>
        ms > 33.3 ? t.Color.Status.Danger :
        ms > 16.6 ? t.Color.Status.Warning :
        fine;

    private static string Ms(double ms) => ms.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Number(double v) => v == Math.Floor(v)
        ? v.ToString("#,0", CultureInfo.InvariantCulture)
        : v.ToString("#,0.##", CultureInfo.InvariantCulture);

    /// <summary>Binary units with one decimal: 512 B, 1.5 KiB, 20.0 MiB, 1.2 GiB.</summary>
    public static string Bytes(double bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var u = 0;
        while (bytes >= 1024.0 && u < units.Length - 1)
        {
            bytes /= 1024.0;
            u++;
        }
        return u == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes:0} {units[u]}")
            : string.Create(CultureInfo.InvariantCulture, $"{bytes:0.0} {units[u]}");
    }
}
