using System;
using System.IO;
using System.Numerics;
using Icicle.Audio;
using Icicle.Core;
using static System.MathF;

internal sealed class Soundscape(World world) : IDisposable
{
    private const int Rate = 24000;
    private const int Wind = 0, Water = 1, Dynamo = 2, Fans = 3, Switch = 4, Chirp = 5;
    private readonly AssetStore _assets = world.GetObjectResource<AssetStore>(CoreResources.Assets)!;
    private readonly AudioRuntime _audio = world.GetObjectResource<AudioRuntime>(AudioResources.AudioRuntime)!;
    private readonly uint[] _clips = new uint[6];
    private readonly uint[] _steps = new uint[16];
    private readonly int[] _last = [-1, -1];
    private bool _airborne;
    public int Footfalls { get; private set; }
    public string Surface { get; private set; } = "";
    private readonly Entity[] _loops = [Entity.None,Entity.None,Entity.None,Entity.None];
    private readonly float[] _levels = new float[4];
    private readonly Random _random = new(307);
    private float _walk, _timer;
    private Vector3 _previous;
    private uint _running = 63;

    public int Layers
    {
        get
        {
            int count = 0;
            foreach (var e in _loops)
                if (world.Alive(e) && world.Get(e,AudioComponents.AudioSource)?["state"] is "playing") count++;
            return count;
        }
    }

    private static byte[] Synthesize(int track)
    {
        int seconds = track < Switch ? 6 : track == Chirp ? 3 : 1;
        int length = Rate * seconds;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + length*4);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(Rate);
        writer.Write(Rate*4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(length*4);
        int overlap = track < Switch ? Rate/2 : 0;
        var samples = new float[length + overlap];
        for (int channel=0; channel<2; channel++)
        {
            var random = new Random(7919*track+37*channel+54);
            float low = 0, mid = 0, high = 0, air = 0;
            for (int i=0; i<samples.Length; i++)
            {
                float t=i/(float)Rate, w=Tau*t;
                float noise = 2*random.NextSingle()-1;
                low += .014f*(noise-low);
                mid += .094f*(noise-mid);
                high += .52f*(noise-high);
                air += .0017f*(noise-air);
                float gust = .74f+.12f*Sin(.36f*w+channel*.47f)+.13f*Sin(.74f*w);
                float mod = Sin(w*2.3f + channel*.31f);
                samples[i] = track switch
                {
                    Wind => gust * (1.85f*low + 1.72f*air + .25f*mid + .018f*noise),
                    Water => (1.22f*low + .52f*mid + .15f*high + .037f*noise) * (1.08f+.1f*mod),
                    Dynamo => .187f*Sin(49*w+.26f*mod) + .083f*Sin(98*w+channel*.38f)
                        + .031f*Sin(147*w+.32f*mod) + .023f*Sin(296*w+channel*.73f)
                        + (.52f+.11f*mod)*low + .15f*mid + .028f*high,
                    Fans => .075f*Sin(75*w+.22f*mod) + .034f*Sin(150*w) + mid*.25f + (high-low)*.066f,
                    Switch => .39f*Sin(880*w)*Exp(-16*t) + (mid+high)*Exp(-68*t)*.58f
                        + (t>.09f?.23f*Sin(1320*w)*Exp(-12*(t-.09f)):0),
                    _ => .12f*Sin(w*(633+77*t)+.7f*Sin(w*2.9f))*Sin(PI*t/seconds)*Exp(-2*t),
                };
            }
            for (int i=0; i<length; i++)
            {
                float value = samples[i];
                if (i < overlap)
                {
                    float f = (float)i / overlap;
                    value = float.Lerp(samples[length+i],value,f*f*(3-2*f));
                }
                stream.Position = 44 + 4*i + 2*channel;
                writer.Write((short)(Tanh(value)*32767));
            }
        }
        return stream.ToArray();
    }

    private static string Clip(int i) => "icicle.audio:#station/"+i;
    private void Initialize()
    {
        if (_clips[0] == 0)
        {
            world.Query(new QuerySpec([QueryTerm.Read(Game.Footsteps)])).ForEach((_, row) =>
            {
                var column = row.GetColumn(Game.Footsteps);
                column.Words.Slice(row.Row * column.StrideWords, _steps.Length).CopyTo(_steps);
            });
            for (int i=0;i<_clips.Length;i++)
                _clips[i] = _assets.Create(Clip(i), AudioAssets.ParseClip(Synthesize(i)));
        }
        for (int i=0;i<_loops.Length;i++)
            if (!world.Alive(_loops[i]))
                _loops[i] = world.Spawn(SceneComponents.Generated.Init(), AudioComponents.AudioSource.Init(
                    ("clip",_clips[i]),("state","playing"),("gain",.001f),("flags",(uint)AudioSourceFlags.Loop)));
    }

    private void Cue(uint clip, float gain, float pitch)
    {
        var mixer = AudioMixerData.FromRecord(world.GetResource(AudioResources.AudioMixer));
        _audio.PlayTransient(new TransientPlayOptions(_assets,mixer,clip,AudioBuses.Sfx,gain,pitch,false,0));
    }

    public void Update(Vector3 p, float dt, uint running, ReadOnlySpan<float> speeds, bool airborne, bool reset)
    {
        Initialize();
        float outside = Math.Clamp((p.Z+3)*.135f,0,1);
        float west = Math.Clamp((-p.X-11)*.195f,0,1);
        float distance = new Vector2(p.X+32,p.Z+45).Length();
        float hall = Math.Clamp((4-p.Z)*.125f,0,1) * Math.Clamp((60+p.Z)*.125f,0,1) * (1-west*.88f);
        float indoors = 1-Max(outside,west);
        float power = 0, weight = 0;
        for (int i = 0; i < speeds.Length; i++)
        {
            var delta = new Vector2(p.X - (i % 2 == 0 ? -6.4f : 6.4f), p.Z - Layout.Units[i / 2]);
            float w = 1 / (1 + delta.LengthSquared());
            power += speeds[i] * w;
            weight += w;
        }
        power /= weight;
        Span<float> levels = stackalloc float[]
        {
            .034f+.33f*outside+.24f*west,
            .046f+.14f*outside+west*(.19f+.53f*Exp(-distance*.048f)),
            (.036f+.5f*hall)*power,
            .062f+indoors*(.31f-.16f*hall),
        };
        for (int i=0;i<_loops.Length;i++)
        {
            _levels[i] += (levels[i]-_levels[i])*(1-Exp(-5*dt));
            var source = AudioSourceData.FromRecord(world.Get(_loops[i],AudioComponents.AudioSource)!);
            world.Insert(_loops[i], AudioComponents.AudioSource,(source with {Gain=_levels[i]}).ToRecord());
        }
        if (running != _running)
        {
            Cue(_clips[Switch],.34f,running>_running ? 1 : .77f);
            _running=running;
        }
        float moved = new Vector2(p.X-_previous.X,p.Z-_previous.Z).Length();
        if (reset || dt == 0 || moved > 1.5f || airborne || (moved <= .001f && !_airborne)) _walk = .5f;
        else
        {
            float pace = moved / dt;
            float stride = Math.Clamp(.55f + .225f * pace, .68f, 2.04f);
            _walk += moved / stride;
            if (_airborne || _walk >= 1)
            {
                _walk = _airborne ? 0 : _walk - 1;
                bool steel = p.Z is < -54 and > -68 || p.X < -14;
                int foot = Footfalls % 2;
                int take = (_last[foot] + 1 + _random.Next(3)) % 4;
                _last[foot] = take;
                uint clip = _steps[(steel ? 8 : 0) + take * 2 + foot];
                float gain = _airborne ? .72f : Math.Clamp(.105f * pace + .08f, .18f, .63f);
                if (clip != 0 && _assets.GetState(clip) == AssetState.Ready)
                {
                    Cue(clip, gain, .965f + .07f * _random.NextSingle());
                    Footfalls++;
                    Surface = steel ? "steel" : "concrete";
                }
            }
        }
        _airborne = airborne;
        _previous = p;
        _timer += dt;
        if (_timer > 9)
        {
            if (outside > .65f || west>.7f) Cue(_clips[Chirp],.14f,.82f+.32f*_random.NextSingle());
            _timer = 0;
        }
    }

    public void Dispose()
    {
        for (int i=0;i<_clips.Length;i++)
            if (_clips[i]!=0) _assets.Release(Clip(i));
    }
}
