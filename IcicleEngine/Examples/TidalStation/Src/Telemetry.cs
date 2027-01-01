using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Icicle.Core;
using Icicle.Render;
using Icicle.Render.Textures;

/// <summary>The load of each machine in the last minute, two samples a second and the newest last. It is there to be seen: nothing else goes by it.</summary>
[IcicleResource("tide.Charts", State = false)]
public partial struct Charts
{
    public const int Steps = 121;

    /// <summary>The number of the newest sample, -1 before there is one.</summary>
    public int Newest = -1;
    public ChartLoads Loads;
}

[InlineArray(6 * Charts.Steps)]
public struct ChartLoads
{
    private float _first;
}

/// <summary>Paints the texture from which the monitors and the lamps of the machines read, a row for each machine.</summary>
internal sealed class Telemetry : IResource<Telemetry>
{
    public static ResourceDefinition<Telemetry> Definition { get; } = ResourceDefinition.DefineObject<Telemetry>("tide.Telemetry", state: false);

    private const string Feed = "icicle.texture:tdfeed0001";
    private const int Columns = 128, Speed = 124, Running = 125;
    private BakedTexture? _shown;

    public void Paint(World world, Visit visit, Charts charts)
    {
        // Before the first Step the texture shows its own example.
        if (charts.Newest < 0 || world.GetObjectResource<AssetResidency>(AssetResidency.Resource) is not { } residency) return;
        var assets = world.Resource<AssetStore>();
        uint feed = assets.Load(Feed);
        if (assets.GetData<BakedTexture>(feed) is not { } example) return;
        var pixels = new byte[example.Levels[0].Length];
        void Tell(int unit, int column, float told)
        {
            int at = 4 * (unit * Columns + column), value = (int)MathF.Round(Math.Clamp(told, 0, 1) * 65535);
            (pixels[at], pixels[at + 1], pixels[at + 3]) = ((byte)(value >> 8), (byte)value, 255);
        }
        ReadOnlySpan<float> speeds = visit.Speeds, loads = charts.Loads;
        for (int unit = 0; unit < speeds.Length; unit++)
        {
            for (int step = 0; step < Charts.Steps; step++) Tell(unit, step, loads[unit * Charts.Steps + step]);
            Tell(unit, Speed, speeds[unit]);
            Tell(unit, Running, visit.Running >> unit & 1);
        }
        if (_shown is null || !pixels.AsSpan().SequenceEqual(_shown.Levels[0])) _shown = example with { Levels = [pixels, .. example.Levels.Skip(1)] };
        residency.Paint(feed, _shown);
    }
}
