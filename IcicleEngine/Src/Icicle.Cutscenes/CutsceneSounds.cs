using Icicle.Animation;
using Icicle.Audio;
using Icicle.Core;

namespace Icicle.Cutscenes;

/// <summary>Marks an Entity with an AudioSource that a Cutscene plays. The engine spawns it when the sound begins and takes it away when it is over.</summary>
[IcicleComponent("icicle.CutsceneSound", Derived = true)]
public partial struct CutsceneSoundSource
{
    /// <summary>The Entity with the Cutscene.</summary>
    public Entity Cutscene;
    /// <summary>Index of the sound in its file.</summary>
    public int Index;
}

/// <summary>
/// Keeps an <see cref="AudioSource"/> in the World for each sound of a Cutscene that is on: below whom it is heard from, or below the
/// Cutscene when it is the same everywhere.
/// </summary>
internal sealed class CutsceneSounds
{
    /// <summary>Seconds that a sound may be off before it is moved, which is heard.</summary>
    private const float Slack = 0.05f;

    /// <summary>Seconds of the cutscene that a sound is on.</summary>
    public static float LengthOf(CutsceneData data, CutsceneSound block, AudioClip clip)
    {
        var rest = data.Duration - block.At;
        return MathF.Min(rest, MathF.Min(block.Length ?? rest, block.Loop ? rest : (float)clip.Duration));
    }

    /// <summary>What is there from the Step before and no sound has asked for yet.</summary>
    private readonly Dictionary<(Entity Cutscene, int Index), Entity> _sources = [];

    public void Play(World world, IReadOnlyList<Shown> shown, float dt)
    {
        _sources.Clear();
        foreach (var (entity, of) in Query<CutsceneSoundSource>.In(world)) _sources[(of.Cutscene, of.Index)] = entity;

        foreach (var one in shown)
        {
            var (data, assets) = (one.Plan.Data, AssetStore.Of(world)!);
            if (one.Now.State == CutsceneState.Stopped) continue;
            for (var i = 0; i < data.Sounds.Count; i++)
            {
                var (block, (who, handle)) = (data.Sounds[i], one.Plan.Sounds[i]);
                var offset = one.Now.Time - block.At;
                if (offset < 0f || assets.GetData<AudioClip>(handle) is not { } clip) continue;
                var (duration, length) = ((float)clip.Duration, LengthOf(data, block, clip));
                var from = who < 0 ? one.Entity : one.Find(world, who);
                if (offset >= length || from.IsNone) continue;

                var isNew = !_sources.Remove((one.Entity, i), out var source);
                if (isNew)
                {
                    source = world.Spawn(new ChildOf(from), new Generated(), new CutsceneSoundSource { Cutscene = one.Entity, Index = i });
                    if (who >= 0) world.Set(source, new Transform());
                }
                var before = isNew
                    ? new AudioSource { Clip = handle, Bus = AudioBuses.Parse(block.Bus), Flags = (block.Loop ? AudioSourceFlags.Loop : 0) | (who >= 0 ? AudioSourceFlags.Spatial : 0) }
                    : world.Get<AudioSource>(source);
                var now = before with
                {
                    Gain = block.Gain * MathF.Min(1f, MathF.Min(
                        block.FadeIn > 0f ? offset / block.FadeIn : 1f, block.FadeOut > 0f ? (length - offset) / block.FadeOut : 1f)),
                };

                // The audio moves it on in this Step, after this. One that is a little ahead has ended by itself.
                var time = block.Loop && duration > 0f ? offset % duration : offset;
                if (block.Loop || before.State != AudioPlayState.Stopped || time < duration - dt - Slack)
                {
                    now.State = one.Now.State == CutsceneState.Paused ? AudioPlayState.Paused : AudioPlayState.Playing;
                    var off = MathF.Abs(before.Time - time);
                    if ((block.Loop ? MathF.Min(off, duration - off) : off) > dt + Slack || isNew) now.Time = MathF.Max(0f, time - dt);
                }
                if (isNew || now.Gain != before.Gain || now.Time != before.Time || now.State != before.State) world.Set(source, now);
            }
        }
        foreach (var source in _sources.Values) world.Despawn(source);
    }
}
