using System.Text.Json.Nodes;
using Icicle.Editor.Viewport;
using Xunit;

namespace Icicle.Editor.Tests;

public sealed class PerfStatsTests
{
    private static JsonObject Step(long step, double startMs, double wallMs, JsonArray schedules, JsonArray spans) => new()
    {
        ["step"] = step,
        ["startMs"] = startMs,
        ["wallMs"] = wallMs,
        ["schedules"] = schedules,
        ["spans"] = spans,
    };

    private static JsonObject Schedule(string name, double wallMs) => new() { ["schedule"] = name, ["wallMs"] = wallMs };

    private static JsonObject Span(string schedule, string system, double startMs, double endMs) => new()
    {
        ["schedule"] = schedule,
        ["system"] = system,
        ["startMs"] = startMs,
        ["endMs"] = endMs,
    };

    [Fact]
    public void CpuTimingsAverageAndMaxPerStepAndSortSlowestFirst()
    {
        var window = new PerfStatsWindow();
        window.AddCpu(new JsonArray(
            Step(1, 0, 4, new JsonArray(Schedule("update", 3), Schedule("render", 1)), new JsonArray(
                Span("update", "move", 0, 1),
                Span("update", "move", 1, 2),
                Span("update", "ai", 2, 2.5))),
            Step(2, 500, 8, new JsonArray(Schedule("update", 6), Schedule("render", 2)), new JsonArray(
                Span("update", "move", 0, 1),
                Span("update", "ai", 1, 5.5)))));

        var read = window.Read();

        Assert.Equal(2, read.Steps);
        Assert.Equal(6, read.CpuAvgMs, 6);
        Assert.Equal(8, read.CpuMaxMs, 6);
        Assert.Equal(["ai", "move"], read.Systems.Select(s => s.Name));
        var ai = read.Systems[0];
        Assert.Equal("update", ai.Group);
        Assert.Equal(2.5, ai.AvgMs, 6);
        Assert.Equal(4.5, ai.MaxMs, 6);
        Assert.Equal(1, ai.Calls, 6);
        var move = read.Systems[1];
        Assert.Equal(1.5, move.AvgMs, 6);
        Assert.Equal(2, move.MaxMs, 6);
        Assert.Equal(1.5, move.Calls, 6);
        Assert.Equal(["update", "render"], read.Schedules.Select(s => s.Name));
        Assert.Equal(4.5, read.Schedules[0].AvgMs, 6);
        Assert.Equal(6, read.Schedules[0].MaxMs, 6);
    }

    [Fact]
    public void CpuStepsOlderThanOneSecondBeforeTheNewestAreDropped()
    {
        var window = new PerfStatsWindow();
        window.AddCpu(new JsonArray(Step(1, 0, 10, new JsonArray(), new JsonArray())));
        window.AddCpu(new JsonArray(Step(2, 1500, 2, new JsonArray(), new JsonArray())));

        var read = window.Read();

        Assert.Equal(1, read.Steps);
        Assert.Equal(2, read.CpuAvgMs, 6);
    }

    [Fact]
    public void GpuPassesAverageOverTheLastSixtyFrames()
    {
        var window = new PerfStatsWindow();
        var frames = new JsonArray();
        for (var i = 0; i < 70; i++)
        {
            var slow = i >= 10;
            frames.Add((JsonNode?)new JsonObject
            {
                ["step"] = i,
                ["ms"] = slow ? 3.0 : 100.0,
                ["passes"] = new JsonArray(
                    new JsonObject { ["id"] = "shadow", ["ms"] = slow ? 1.0 : 50.0 },
                    new JsonObject { ["id"] = "opaque", ["ms"] = slow ? 2.0 : 50.0 }),
            });
        }
        window.AddGpu(frames);

        var read = window.Read();

        Assert.Equal(60, read.GpuFrames);
        Assert.Equal(3, read.GpuAvgMs, 6);
        Assert.Equal(["opaque", "shadow"], read.GpuPasses.Select(p => p.Name));
        Assert.Equal(2, read.GpuPasses[0].AvgMs, 6);
    }

    [Fact]
    public void GpuPassesAverageOverTheFramesTheyWereTimedIn()
    {
        var window = new PerfStatsWindow();
        window.AddGpu(new JsonArray(
            new JsonObject { ["ms"] = 4.0, ["passes"] = new JsonArray(new JsonObject { ["id"] = "opaque", ["ms"] = 3.0 }) },
            new JsonObject { ["ms"] = 6.0 },
            new JsonObject { ["ms"] = 2.0, ["passes"] = new JsonArray(new JsonObject { ["id"] = "opaque", ["ms"] = 1.0 }) }));

        var pass = Assert.Single(window.Read().GpuPasses);

        Assert.Equal(2.0, pass.AvgMs, 6);
        Assert.Equal(1.0, pass.Calls, 6);
    }

    [Fact]
    public void TablesShareRowsMeetingSmallWantsFirst()
    {
        Assert.Equal([3, 6, 6], FrameStatsOverlay.Share([3, 40, 40], 15));
        Assert.Equal([2, 7], FrameStatsOverlay.Share([2, 7], 30));
        Assert.Equal([0, 0], FrameStatsOverlay.Share([5, 5], 0));
        Assert.Equal(0, FrameStatsOverlay.RowsFitting(50, 2));
        Assert.True(FrameStatsOverlay.RowsFitting(600, 2) > FrameStatsOverlay.RowsFitting(600, 4));
    }

    [Fact]
    public void ClearForgetsEverything()
    {
        var window = new PerfStatsWindow();
        window.AddCpu(new JsonArray(Step(1, 0, 10, new JsonArray(), new JsonArray())));
        window.Clear();

        Assert.Equal(0, window.Read().Steps);
    }
}
