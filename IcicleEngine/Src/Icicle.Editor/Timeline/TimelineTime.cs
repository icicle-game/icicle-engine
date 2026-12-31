using System.Collections.Immutable;

namespace Icicle.Editor.Timeline;

/// <summary>Visible segment of the Timeline axis: the second at x = 0 and pixels per second.</summary>
public readonly record struct TimeView(double Start, double Scale);

/// <summary>One tick along the Timeline frame ruler.</summary>
public readonly record struct RulerTick(int Frame, bool Major);

/// <summary>Frame/second math, snapping, zoom, fit-all, and ruler tick generation for the Timeline.</summary>
public static class TimelineTime
{
    // shortcut: one rate for every clip, as clips record none; read it from the clip once they do.
    public const int Fps = 30;
    public const double MinScale = 0.01;
    public const double MaxScale = 20_000.0;

    private static readonly ImmutableArray<int> Steps =
        [1, 2, 5, 10, 15, 30, 60, 150, 300, 600, 1500, 3000, 6000, 18_000, 54_000, 108_000, 324_000, 1_080_000];

    private const double MinorPx = 8.0;
    private const double MajorPx = 48.0;

    public static double TimeToX(TimeView view, double time) =>
        (time - view.Start) * view.Scale;

    public static double XToTime(TimeView view, double x) =>
        view.Start + x / view.Scale;

    /// <summary>Snaps <paramref name="time"/> to the nearest whole frame, never before 0.</summary>
    public static double Snap(double time, int fps = Fps) =>
        Math.Max(0.0, Math.Floor(time * fps + 0.5)) / fps;

    /// <summary>Returns <paramref name="view"/> scaled by <paramref name="factor"/> keeping <paramref name="x"/> at the same time.</summary>
    public static TimeView ZoomAt(TimeView view, double x, double factor)
    {
        var scale = Math.Clamp(view.Scale * factor, MinScale, MaxScale);
        return new TimeView(XToTime(view, x) - x / scale, scale);
    }

    /// <summary>Fits <c>[0, duration]</c> seconds inside <paramref name="width"/> pixels with 16 px horizontal margin.</summary>
    public static TimeView FrameAll(double duration, double width)
    {
        const double margin = 16.0;
        var span = Math.Max(duration, 1.0 / Fps);
        var scale = Math.Clamp((width - 2.0 * margin) / span, MinScale, MaxScale);
        return new TimeView(-margin / scale, scale);
    }

    /// <summary>Ruler ticks visible across <paramref name="width"/> pixels, marking major labelled frames.</summary>
    public static ImmutableArray<RulerTick> RulerTicks(TimeView view, double width, int fps = Fps)
    {
        var framePx = view.Scale / fps;
        var minor = Steps[^1];
        foreach (var s in Steps)
        {
            if (s * framePx >= MinorPx)
            {
                minor = s;
                break;
            }
        }
        var major = Steps[^1];
        foreach (var s in Steps)
        {
            if (s % minor == 0 && s * framePx >= MajorPx)
            {
                major = s;
                break;
            }
        }

        var first = Math.Max(0, (int)Math.Ceiling((view.Start * fps) / minor) * minor);
        var builder = ImmutableArray.CreateBuilder<RulerTick>();
        for (var frame = first; TimeToX(view, (double)frame / fps) <= width; frame += minor)
            builder.Add(new RulerTick(frame, frame % major == 0));
        return builder.ToImmutable();
    }
}
