using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Audio;
using Icicle.Core;
using static Icicle.Core.SimMath;

/// <summary>The feet of the visitor and what else is heard of the station now and then: which sound comes next, and when.</summary>
[IcicleResource("tide.Hearing")]
public partial struct Hearing
{
    /// <summary>How many footsteps have been heard, and whether the last one was on steel.</summary>
    public int Footfalls;
    public bool OnSteel;

    /// <summary>How much of a stride is done, from 0 to 1.</summary>
    public float Walk;

    /// <summary>Where the eyes were a Step ago, and whether the feet were off the ground.</summary>
    [IcicleField(Unit = "m")] public Vector3 Before;
    public bool Airborne;

    /// <summary>The recording that was heard last of the left and of the right foot.</summary>
    public InlineArray2<int> Takes;

    /// <summary>One bit for each machine that was heard to be switched on.</summary>
    public uint Running = 63;

    /// <summary>Since a bird was heard.</summary>
    [IcicleField(Unit = "s")] public float Quiet;
    public uint Seed = 307;
}

/// <summary>Everything that sounds in the station has a place. The rooms of the Scene, under Rooms, give it their echo and keep it in.</summary>
internal sealed class Soundscape(World world) : IDisposable
{
    private const int Rate = 24000;
    private const int Wind = 0, Water = 1, Dynamo = 2, Fans = 3, Switch = 4, Chirp = 5;

    /// <summary>What sounds all the time: its clip, its place, up to how far it is at full loudness, and that loudness.</summary>
    private static readonly (int Clip, Vector3 At, float Near, float Gain)[] Places =
    [
        // The generators come first, in the order of their units.
        .. Enumerable.Range(0, 6).Select(static unit => (Dynamo, UnitAt(unit), 4f, .7f)),
        (Wind, new(-35, 10, 10), 45, .36f),
        (Wind, new(35, 10, 10), 45, .36f),
        (Water, new(-32, 0, -46), 12, 1),
        (Water, new(0, -4, 22), 14, .2f),
        (Fans, new(0, 13, -27), 25, .3f),
        (Fans, new(0, 4.5f, -61), 5, .42f),
        (Fans, new(0, 5.4f, -76), 8, .42f),
    ];

    private readonly AssetStore _assets = world.Resource<AssetStore>();
    private readonly AudioRuntime _audio = world.Resource<AudioRuntime>();
    private readonly uint[] _clips = new uint[6];
    private Footsteps _steps;
    private readonly Entity[] _loops = [.. Places.Select(static _ => Entity.None)];

    public int Layers
    {
        get
        {
            int count = 0;
            foreach (var e in _loops)
                if (world.TryGet<AudioSource>(e, out var source) && source.State == AudioPlayState.Playing) count++;
            return count;
        }
    }

    private static Vector3 UnitAt(int unit) => new(unit % 2 == 0 ? -6.4f : 6.4f, 2, Layout.Units[unit / 2]);

    private static byte[] Synthesize(int track)
    {
        int seconds = track < Switch ? 6 : track == Chirp ? 3 : 1;
        int length = Rate * seconds;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + length*2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(Rate);
        writer.Write(Rate*2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(length*2);
        int overlap = track < Switch ? Rate/2 : 0;
        var samples = new float[length + overlap];
        var random = new Random(7919*track+54);
        float low = 0, mid = 0, high = 0, air = 0;
        for (int i=0; i<samples.Length; i++)
        {
            float t=i/(float)Rate, w=MathF.Tau*t;
            float noise = 2*random.NextSingle()-1;
            low += .014f*(noise-low);
            mid += .094f*(noise-mid);
            high += .52f*(noise-high);
            air += .0017f*(noise-air);
            float gust = .74f+.12f*Sin(.36f*w)+.13f*Sin(.74f*w);
            float mod = Sin(w*2.3f);
            samples[i] = track switch
            {
                Wind => gust * (1.85f*low + 1.72f*air + .25f*mid + .018f*noise),
                Water => (1.22f*low + .52f*mid + .15f*high + .037f*noise) * (1.08f+.1f*mod),
                Dynamo => .187f*Sin(49*w+.26f*mod) + .083f*Sin(98*w)
                    + .031f*Sin(147*w+.32f*mod) + .023f*Sin(296*w)
                    + (.52f+.11f*mod)*low + .15f*mid + .028f*high,
                Fans => .075f*Sin(75*w+.22f*mod) + .034f*Sin(150*w) + mid*.25f + (high-low)*.066f,
                Switch => .39f*Sin(880*w)*Exp(-16*t) + (mid+high)*Exp(-68*t)*.58f
                    + (t>.09f?.23f*Sin(1320*w)*Exp(-12*(t-.09f)):0),
                _ => .12f*Sin(w*(633+77*t)+.7f*Sin(w*2.9f))*Sin(MathF.PI*t/seconds)*Exp(-2*t),
            };
        }
        for (int i=0; i<length; i++)
        {
            float value = samples[i];
            if (i < overlap)
            {
                float f = (float)i / overlap;
                value = Lerp(samples[length+i],value,f*f*(3-2*f));
            }
            float e = Exp(2*value);
            writer.Write((short)((e-1)/(e+1)*32767));
        }
        return stream.ToArray();
    }

    private static string Clip(int i) => "icicle.audio:#station/"+i;
    private void Initialize()
    {
        if (_clips[0] == 0)
        {
            Query<Footsteps>.In(world).TryFirst(out _steps);
            for (int i=0;i<_clips.Length;i++)
                _clips[i] = _assets.Create(Clip(i), AudioAssets.ParseClip(Synthesize(i)));
        }
        for (int i=0;i<_loops.Length;i++)
            if (!world.Alive(_loops[i]))
            {
                var (clip, at, near, gain) = Places[i];
                // Two that play the same clip start apart, or they would sound like one.
                _loops[i] = world.Spawn(new Generated(), new Transform(at), new AudioSource
                {
                    Clip = _clips[clip], State = AudioPlayState.Playing, Time = i * 1.7f % 6, Gain = gain, RefDistance = near, MaxDistance = 200,
                    Flags = AudioSourceFlags.Loop | AudioSourceFlags.Spatial,
                });
            }
    }

    private void Cue(uint clip, Vector3 at, float near, float gain, float pitch)
    {
        _audio.PlayTransient(new TransientPlayOptions(_assets,world.Resource<AudioMixer>(),clip,AudioBus.Sfx,gain,pitch,false,0,at,near,200));
    }

    public void Update(Vector3 p, float dt, uint running, ReadOnlySpan<float> speeds, bool airborne, bool reset)
    {
        Initialize();
        for (int i=0;i<speeds.Length;i++)
        {
            // A generator that coasts to a stop sinks in pitch as it falls silent.
            var source = world.Get<AudioSource>(_loops[i]);
            var gain = Places[i].Gain * speeds[i];
            if (source.Gain != gain) world.Set(_loops[i], source with { Gain = gain, Pitch = .5f + .5f * speeds[i] });
        }
        var now = world.Resource<Hearing>();
        float Chance() => (float)Mulberry32.NextDouble(ref now.Seed);
        if (running != now.Running)
        {
            Cue(_clips[Switch],p,2,.48f,running>now.Running ? 1 : .77f);
            now.Running=running;
        }
        float moved = new Vector2(p.X-now.Before.X,p.Z-now.Before.Z).Length();
        if (reset || dt == 0 || moved > 1.5f || airborne || (moved <= .001f && !now.Airborne)) now.Walk = .5f;
        else
        {
            float pace = moved / dt;
            float stride = Math.Clamp(.55f + .225f * pace, .68f, 2.04f);
            now.Walk += moved / stride;
            if (now.Airborne || now.Walk >= 1)
            {
                now.Walk = now.Airborne ? 0 : now.Walk - 1;
                bool steel = p.Z is < -54 and > -68 || p.X < -14;
                int foot = now.Footfalls % 2;
                // One of the three others.
                int take = (now.Takes[foot] + 1 + (int)(3 * Chance())) % 4;
                now.Takes[foot] = take;
                var clip = (steel ? _steps.Steel : _steps.Concrete)[take * 2 + foot];
                float gain = now.Airborne ? 1 : Math.Clamp(.15f * pace + .11f, .25f, .9f);
                if (!clip.IsNone && _assets.GetState(clip) == AssetState.Ready)
                {
                    Cue(clip, p with { Y = p.Y - 1.6f }, 2, gain, .965f + .07f * Chance());
                    now.Footfalls++;
                    now.OnSteel = steel;
                }
            }
        }
        now.Airborne = airborne;
        now.Before = p;
        now.Quiet += dt;
        if (now.Quiet > 9)
        {
            var tree = new Vector3(Chance() < .5f ? -20 : 20, 7, -50 + 85 * Chance());
            Cue(_clips[Chirp],tree,15,.25f,.82f+.32f*Chance());
            now.Quiet = 0;
        }
        world.SetResource(now);
    }

    public void Dispose()
    {
        for (int i=0;i<_clips.Length;i++)
            if (_clips[i]!=0) _assets.Release(Clip(i));
    }
}
