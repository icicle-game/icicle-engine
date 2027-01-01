using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Render;

namespace Icicle.Cutscenes;

/// <summary>A Cutscene that is on in this Step, or in its last one.</summary>
/// <param name="Prefix">What comes before the Scene Ids of the Scene Instance it is in; empty outside of one.</param>
/// <param name="Since">The second that it had been played to before this Step. What was over by then has been done.</param>
internal readonly record struct Shown(Entity Entity, CutscenePlan Plan, Cutscene Now, string Prefix, float Since)
{
    /// <summary>
    /// Who has the name at that place in <see cref="CutscenePlan.Names"/>, or none: the Entity that the Cast gives, one beside the
    /// Cutscene in its Scene Instance, or one of the World.
    /// </summary>
    public Entity Find(World world, int name)
    {
        if (name < 0) return Entity.None;
        if (Plan.CastOf[name] is >= 0 and var part && Now.Cast[part] is { IsNone: false } given) return world.Alive(given) ? given : Entity.None;
        var called = Plan.Names[name];
        return (Prefix.Length > 0 ? world.FindBySceneId(Prefix + called) : null) ?? world.FindBySceneId(called) ?? Entity.None;
    }
}

/// <summary>Why a Cutscene cannot be played.</summary>
/// <param name="Blocks">Where that is in the file, by the name of a list there and the place in it; nowhere when it is not for a block.</param>
internal sealed record CutsceneProblem(string Why, params IReadOnlyList<(string List, int Index)> Blocks);

/// <summary>
/// Plays every <see cref="Cutscene"/> of a World. What one shows follows from its Component, its file and the World alone, so a save and a
/// jump need no care. Which file was checked and which Cameras were filmed with goes back with the World.
/// </summary>
internal sealed class CutsceneRunner : IGoesBack
{
    private readonly List<Shown> _shown = [];
    private readonly List<Entity> _on = [];
    private readonly List<Entity> _waiting = [];

    /// <summary>Those whose last second was in this Step. What it changes has yet to be written.</summary>
    private readonly List<Entity> _ended = [];

    /// <summary>The second to which those that moved in this Step had been played before.</summary>
    private readonly Dictionary<Entity, float> _since = [];
    private readonly ShotCameras _cameras = new();
    private readonly ClipFigures _figures = new();
    private readonly CutsceneSounds _sounds = new();
    private readonly ShownValues _scene = new();
    private readonly ShownValues _picture = new();
    private readonly HashSet<Entity> _skipped = [];

    /// <summary>The file with which an Entity plays. There is none yet for one that has not started, and after a save was loaded.</summary>
    private readonly Dictionary<Entity, CutscenePlan> _checked = [];

    object IGoesBack.Capture() => (_checked.ToArray(), _cameras.Capture());

    void IGoesBack.GoBack(object image)
    {
        var (plans, cameras) = ((KeyValuePair<Entity, CutscenePlan>[], object))image;
        _checked.Clear();
        foreach (var (entity, plan) in plans) _checked.Add(entity, plan);
        _cameras.GoBack(cameras);
    }

    /// <summary>The Cutscene that is looked at in Edit Mode, and its second; none while nobody looks at one.</summary>
    public (Entity Entity, float Time) Preview { get; set; }

    public void Step(World world, float dt, MessageReader<PlayCutscene> plays, MessageReader<SkipCutscene> skips)
    {
        foreach (var play in plays)
        {
            if (!world.TryGet(play.Cutscene, out Cutscene cutscene))
            {
                // One that is gone cannot be told any more.
                if (!play.Cutscene.IsNone && !world.Alive(play.Cutscene)) continue;
                throw new InvalidOperationException($"PlayCutscene names {NameOf(world, play.Cutscene)}, which has no {Cutscene.Definition.Id}.");
            }
            _checked.Remove(play.Cutscene);
            world.Set(play.Cutscene, cutscene with { State = CutsceneState.Playing, Time = 0f, Told = -1f });
        }
        _skipped.Clear();
        foreach (var skip in skips) _skipped.Add(skip.Cutscene);

        _on.Clear();
        _waiting.Clear();
        foreach (var (entity, cutscene) in Query<Cutscene>.In(world)) (cutscene.State == CutsceneState.Stopped ? _waiting : _on).Add(entity);
        foreach (var entity in _waiting)
        {
            var cutscene = world.Get<Cutscene>(entity);
            if (LoadedPlan(world, cutscene) is { } plan) ShotCameras.Prepare(world, cutscene, plan.Data);
        }
        if (_on.Count == 0) _checked.Clear();
        var now = new CutsceneNow();
        foreach (var entity in _on)
        {
            Move(world, entity, dt);
            var cutscene = world.Get<Cutscene>(entity);
            if (cutscene.State == CutsceneState.Stopped || LoadedPlan(world, cutscene) is not { } plan) continue;
            now.Playing = true;
            foreach (var text in plan.Data.Texts)
            {
                if (cutscene.Time >= text.At && cutscene.Time < text.At + text.Length) (now.Text, now.Speaker) = (text.Text, text.Speaker ?? "");
            }
        }
        if (!now.Equals(world.Resource<CutsceneNow>())) world.SetResource(now);
    }

    private static CutscenePlan? LoadedPlan(World world, in Cutscene cutscene) => AssetStore.Of(world)!.GetData<CutsceneData>(cutscene.Asset)?.Plan;

    /// <summary>Lets the time of one that is on pass, unless it waits for its Assets.</summary>
    private void Move(World world, Entity entity, float dt)
    {
        var cutscene = world.Get<Cutscene>(entity);
        var skip = _skipped.Contains(entity) || _skipped.Contains(Entity.None);
        // While it waits for its Assets nobody knows its end yet. This is past any.
        if (skip) world.Set(entity, cutscene = cutscene with { State = CutsceneState.Playing, Time = float.MaxValue });
        if (PlanOf(world, cutscene, out var missing) is not { } plan)
        {
            if (missing is not null) throw GivenUp(world, entity, missing);
            return;
        }
        var shown = new Shown(entity, plan, cutscene, PrefixOf(world, entity), cutscene.Told);
        if (!_checked.TryGetValue(entity, out var before) || !ReferenceEquals(before, plan))
        {
            // Who died before the save was made is missed by nobody.
            if ((before is not null || cutscene.Told < 0f) && !CanPlay(world, shown, out var why))
            {
                if (why is not null) throw GivenUp(world, entity, why);
                return;
            }
            _checked[entity] = plan;
        }

        if (cutscene.State == CutsceneState.Paused) return;
        var end = plan.Data.Duration;
        skip = cutscene.Time >= end;
        var from = MathF.Min(cutscene.Time, end);
        cutscene.Time = MathF.Min(from + dt, end);
        foreach (var e in plan.EventsInOrder)
        {
            if (e.At <= cutscene.Told || e.At > cutscene.Time) continue;
            world.Send(new CutsceneEvent { Cutscene = entity, Name = e.Name, Payload = e.Payload, Value = e.Value, Skipped = skip || e.At < from });
        }
        if (!skip) _figures.SendEvents(world, shown with { Now = cutscene }, from);
        _since[entity] = cutscene.Told;
        cutscene.Told = MathF.Max(cutscene.Told, cutscene.Time);
        if (cutscene.Time >= end)
        {
            cutscene.State = CutsceneState.Stopped;
            world.Send(new CutsceneFinished { Cutscene = entity, Skipped = from >= end });
            _checked.Remove(entity);
            _ended.Add(entity);
        }
        world.Set(entity, cutscene);
    }

    /// <summary>What <paramref name="cutscene"/> plays, or null: <paramref name="why"/> tells the reason, and is null too while something of it is loading.</summary>
    private static CutscenePlan? PlanOf(World world, Cutscene cutscene, out CutsceneProblem? why)
    {
        why = null;
        var assets = AssetStore.Of(world)!;
        if (cutscene.Asset.IsNone)
        {
            why = new("it has no Asset");
            return null;
        }
        var plan = LoadedPlan(world, cutscene);
        foreach (var asset in plan is null ? [cutscene.Asset] : plan.Assets)
        {
            switch (assets.GetState(asset))
            {
                case AssetState.Loading: return null;
                case not AssetState.Ready:
                    why = new($"\"{assets.GetRef(asset)}\" could not be loaded", plan is null ? [] :
                        [.. Places("clips", plan.Clips, clip => clip.Handle == asset), .. Places("sounds", plan.Sounds, sound => sound.Handle == asset)]);
                    return null;
            }
        }
        return plan;
    }

    /// <summary>
    /// Whether all that the file names is there for it. If not, <paramref name="why"/> tells what is wrong; it is null while a Scene
    /// that somebody is in has yet to spawn.
    /// </summary>
    private bool CanPlay(World world, in Shown shown, out CutsceneProblem? why)
    {
        var plan = shown.Plan;
        if (shown.Now.Camera is { IsNone: false } camera && !world.Has<Camera>(camera))
        {
            why = new($"{NameOf(world, camera)}, which is to be its Camera, has no {Camera.Definition.Id}");
            return false;
        }
        for (var i = 0; i < plan.Names.Count; i++)
        {
            if (!shown.Find(world, i).IsNone) continue;
            why = new($"nobody is called \"{plan.Names[i]}\"{(plan.CastOf[i] >= 0 ? ", and its Cast gives no Entity for it" : "")}", BlocksOf(plan, i));
            return false;
        }
        for (var i = 0; i < plan.Views.Length; i++)
        {
            if (plan.Views[i] < 0 || world.Has<Shot>(shown.Find(world, plan.Views[i]))) continue;
            why = new($"shot {i + 1} is seen from \"{plan.Names[plan.Views[i]]}\", which has no {Shot.Definition.Id}", ("shots", i));
            return false;
        }
        for (var i = 0; i < plan.Keys.Length; i++)
        {
            var (who, component, channel) = plan.Keys[i];
            if (world.Has(shown.Find(world, who), component)) continue;
            why = new($"keys {i + 1} drive {channel.Path}, and \"{plan.Names[who]}\" has no {component.Id}", ("keys", i));
            return false;
        }
        var lengths = new (CutsceneClip Clip, float Length)[plan.Clips.Length];
        for (var i = 0; i < plan.Clips.Length; i++)
        {
            var ((who, mark, handle), block) = (plan.Clips[i], plan.Data.Clips[i]);
            var (figure, clip) = (shown.Find(world, who), AssetStore.Of(world)!.GetData<AnimationClip>(handle)!);
            why = null;
            if (_figures.PlayerOf(world, figure, out var wrong).IsNone && wrong is null) return false;
            if (mark >= 0) wrong ??= ClipFigures.WhyNotAt(world, figure, shown.Find(world, mark));
            if (wrong is not null) why = new($"clip {i + 1} is for \"{plan.Names[who]}\", and {wrong}", ("clips", i));
            else if (block.From > clip.Duration) why = new($"clip {i + 1} begins after the end of its Animation Clip", ("clips", i));
            if (why is not null) return false;
            lengths[i] = (block, plan.Data.LengthOf(block, clip.Duration));
        }
        why = CutsceneData.WhyTooManyClips(lengths) is var (tooMany, says) ? new(says, ("clips", tooMany)) : null;
        return why is null;
    }

    /// <summary>The blocks in which somebody has the name at that place in <see cref="CutscenePlan.Names"/>.</summary>
    private static (string, int)[] BlocksOf(CutscenePlan plan, int name) =>
    [
        .. Places("shots", plan.Views, view => view == name), .. Places("clips", plan.Clips, clip => clip.Who == name || clip.Mark == name),
        .. Places("sounds", plan.Sounds, sound => sound.Who == name), .. Places("keys", plan.Keys, keys => keys.Who == name),
    ];

    private static IEnumerable<(string, int)> Places<T>(string list, T[] blocks, Func<T, bool> which) =>
        blocks.Index().Where(block => which(block.Item)).Select(block => (list, block.Index));

    /// <summary>Stops a Cutscene that cannot be played, so that the game that catches the error can go on.</summary>
    private static InvalidOperationException GivenUp(World world, Entity entity, CutsceneProblem problem)
    {
        world.Set(entity, world.Get<Cutscene>(entity) with { State = CutsceneState.Stopped });
        return new InvalidOperationException($"The Cutscene of {NameOf(world, entity)} cannot be played: {problem.Why}.");
    }

    private static string NameOf(World world, Entity entity) =>
        world.Has(entity, CoreComponents.SceneId) ? $"\"{world.GetObject<string>(entity, CoreComponents.SceneId)}\"" : $"{entity}";

    private static string PrefixOf(World world, Entity entity)
    {
        var id = world.Has(entity, CoreComponents.SceneId) ? world.GetObject<string>(entity, CoreComponents.SceneId)! : "";
        return id[..(id.LastIndexOf('/') + 1)];
    }

    /// <summary>What is on, taken from the World: it may have been loaded, or changed while the game was paused.</summary>
    private void Gather(World world, bool editing)
    {
        _shown.Clear();
        (_scene.Lends, _picture.Lends) = (editing, editing);
        if (editing)
        {
            // A Scene that is being made is not played, whatever a State in it says.
            if (Previewed(world) is { } looked) _shown.Add(looked);
            return;
        }
        foreach (var (entity, cutscene) in Query<Cutscene>.In(world))
        {
            if (LoadedPlan(world, cutscene) is not { } plan) continue;
            if (cutscene.State != CutsceneState.Stopped || _ended.Contains(entity))
                _shown.Add(new Shown(entity, plan, cutscene, "", _since.GetValueOrDefault(entity, cutscene.Time)));
        }
        for (var i = 0; i < _shown.Count; i++) _shown[i] = _shown[i] with { Prefix = PrefixOf(world, _shown[i].Entity) };
        _ended.Clear();
        _since.Clear();
    }

    /// <summary>What is looked at in Edit Mode, as if it had come to its second just now.</summary>
    private Shown? Previewed(World world)
    {
        var (entity, time) = Preview;
        if (!world.TryGet(entity, out Cutscene cutscene) || LoadedPlan(world, cutscene) is not { } plan) return null;
        return new Shown(entity, plan, cutscene with { State = CutsceneState.Playing, Time = MathF.Min(time, plan.Data.Duration) }, PrefixOf(world, entity), Since: -1f);
    }

    public void PoseFigures(World world, float dt, bool editing)
    {
        Gather(world, editing);
        _figures.Pose(world, _shown, _scene);
        if (!editing) _sounds.Play(world, _shown, dt);
    }

    public void WriteKeys(World world)
    {
        if (!_picture.Lends) _cameras.GiveBack(world);
        ClipFigures.Place(world, _shown, _scene);
        foreach (var shown in _shown)
        {
            foreach (var (who, component, channel) in shown.Plan.Keys)
            {
                if (shown.Find(world, who) is not { IsNone: false } entity || !world.Has(entity, component)) continue;
                var own = world.GetRawWords(entity, component);
                var words = own.ToArray();
                AnimationCodec.SampleInto(words, component, channel, shown.Now.Time);
                if (!own.SequenceEqual(words)) _scene.SetWords(world, entity, component, words);
            }
        }
        _scene.End(world);
    }

    public void ShowCameras(World world)
    {
        foreach (var shown in _shown)
        {
            if (shown.Now.State != CutsceneState.Stopped) _cameras.Show(world, shown.Entity, shown.Now, shown.Plan, name => shown.Find(world, name), _picture);
        }
        _cameras.End(world);
        _picture.End(world);
    }

    /// <summary>When the picture is drawn, or a System failed on the way to it.</summary>
    public void TakeBack(World world)
    {
        _picture.TakeBack(world);
        _scene.TakeBack(world);
    }

    /// <summary>Has <paramref name="entity"/> looked at from the next Step on as it is at <paramref name="time"/>.</summary>
    public CutsceneData Look(World world, Entity entity, float time)
    {
        var plan = PlanOf(world, world.Get<Cutscene>(entity), out var why);
        if (plan is null || !CanPlay(world, new Shown(entity, plan, world.Get<Cutscene>(entity), PrefixOf(world, entity), -1f), out why))
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                why is null ? $"The Cutscene of {NameOf(world, entity)} is still loading." : $"The Cutscene of {NameOf(world, entity)} cannot be played: {why.Why}.",
                hint: why is null ? "Step the App until it is ready, then call again." : null,
                path: "entity");
        }
        Preview = (entity, Math.Clamp(time, 0f, plan.Data.Duration));
        return plan.Data;
    }

    /// <summary>What of the Cutscene of <paramref name="entity"/> is on, for the Editor and for agents.</summary>
    public JsonObject? StateOf(World world, Entity entity)
    {
        if (!world.TryGet(entity, out Cutscene cutscene)) return null;
        var plan = PlanOf(world, cutscene, out var why);
        var shown = plan is null ? default : new Shown(entity, plan, cutscene, PrefixOf(world, entity), -1f);
        if (plan is not null) CanPlay(world, shown, out why);
        var isPreview = Preview.Entity == entity && Previewed(world) is not null;
        if (isPreview) shown = Previewed(world)!.Value;
        var isOn = plan is not null && (isPreview || cutscene.State != CutsceneState.Stopped);
        var (time, data) = (isOn ? shown.Now.Time : cutscene.Time, plan?.Data);
        var assets = AssetStore.Of(world)!;
        JsonArray On(int count, Func<int, (float At, float Length)> of) =>
            [.. Enumerable.Range(0, isOn ? count : 0).Where(i => of(i) is var (at, length) && time >= at && time < at + length).Select(static i => (JsonNode)i)];
        var shot = isOn ? data!.Shots.Count(s => s.At <= time) - 1 : -1;
        return new JsonObject
        {
            ["state"] = cutscene.State.ToString().ToLowerInvariant(),
            ["preview"] = isPreview,
            ["time"] = ValueCodec.ShortestF32(time),
            ["duration"] = data is null ? null : ValueCodec.ShortestF32(data.Duration),
            ["shot"] = shot < 0 ? null : shot,
            ["clips"] = On(data?.Clips.Count ?? 0, i => (data!.Clips[i].At, data.LengthOf(data.Clips[i], assets.GetData<AnimationClip>(plan!.Clips[i].Handle)!.Duration))),
            ["sounds"] = On(data?.Sounds.Count ?? 0, i => (data!.Sounds[i].At, data.LengthOf(data.Sounds[i], (float)assets.GetData<Audio.AudioClip>(plan!.Sounds[i].Handle)!.Duration))),
            ["texts"] = On(data?.Texts.Count ?? 0, i => (data!.Texts[i].At, data.Texts[i].Length)),
            ["problem"] = why?.Why,
            ["blocks"] = new JsonArray([.. (why?.Blocks ?? []).Select(static block => new JsonObject { ["list"] = block.List, ["index"] = block.Index })]),
        };
    }
}
