using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Vrm;

namespace Icicle.Animation.Tests;

public sealed class AnimationPlaybackTests
{
    private static App CreateApp(AppMode mode = AppMode.Play, MemoryAssetSource? source = null, params PluginDefinition[] extraPlugins)
    {
        var plugins = new List<PluginRef>
        {
            TransformPlugin.Instance,
            VolumePlugin.Instance,
            AnimationPlugin.Instance,
            VrmPlugin.Instance,
            InspectionPlugin.Instance,
        };
        if (source is not null)
            plugins.Add(new PluginDefinition("test.assets", register: [source]));
        foreach (var p in extraPlugins) plugins.Add(p);
        return App.Create(new AppOptions(Plugins: plugins, Mode: mode));
    }

    private static float[] IdentityMatrix() =>
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1,
    ];

    private static float[] ReadFloatList(object? value) => value switch
    {
        float[] fa => fa,
        object[] oa => oa.Select(static o => Convert.ToSingle(o)).ToArray(),
        _ => throw new InvalidOperationException($"Unexpected array type {value?.GetType().Name}."),
    };

    private static List<Dictionary<string, object?>> DrainMessages(World world, MessageDefinition def, ref long cursor)
    {
        var (first, end) = world.Messages.Live(def);
        var from = Math.Max(cursor, first);
        var list = world.Messages.Read(def, from, end).ToList();
        cursor = end;
        return list;
    }

    [Fact]
    public async Task AnimationClipTomlBinaryRoundTripAndSamplingModesAreAccurate()
    {
        var customComp = ComponentDefinition.Define(
            "game.Glow",
            ComponentSchema.Create(
                ("intensity", FieldSchema.F32.Default(0f).Animatable()),
                ("stage", FieldSchema.I32.Default(0).Animatable()),
                ("label", FieldSchema.F32.Default(0f))));
        await using var app = CreateApp(extraPlugins: new PluginDefinition("game.glow", register: [customComp]));

        var armId = AnimationCodec.TargetId("Root/Arm");
        var clipData = new AnimationClipData(
            [
                new AnimationChannelData(armId, "translation", [0f, 2f], [0f, 0f, 0f, 4f, 2f, -2f], AnimationInterpolation.Linear),
                new AnimationChannelData(armId, "rotation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f, 0f, -1f], AnimationInterpolation.Linear),
                new AnimationChannelData(armId, "game.Glow.intensity", [0f, 1f], [0f, 0f, 0f, 0f, 1f, 0f], AnimationInterpolation.CubicSpline),
                new AnimationChannelData(armId, "game.Glow.stage", [0f, 1f], [1f, 3f], AnimationInterpolation.Step),
            ],
            Duration: 2f,
            TargetPaths: new Dictionary<uint, string> { [armId] = "Root/Arm" });

        var toml = AnimationCodec.ToToml(clipData);
        var fromToml = AnimationCodec.FromToml(toml);
        Assert.Equal(2f, fromToml.Duration!.Value, 4);
        Assert.Equal(4, fromToml.Channels.Count);

        var bin = AnimationCodec.EncodeBinary(fromToml);
        var decoded = AnimationCodec.DecodeBinary(bin, app.Registry);
        var byPath = decoded.Channels.ToDictionary(static c => c.Path, StringComparer.Ordinal);
        Assert.Equal(armId, byPath["translation"].Target);

        // Linear translation at midpoint.
        Span<float> vec3 = stackalloc float[3];
        AnimationCodec.SampleChannel(byPath["translation"], 1f, vec3);
        Assert.Equal(2f, vec3[0], 4);
        Assert.Equal(1f, vec3[1], 4);
        Assert.Equal(-1f, vec3[2], 4);

        // Quaternion slerp takes shortest hemisphere path between q and -q (stays identity).
        Span<float> q = stackalloc float[4];
        AnimationCodec.SampleChannel(byPath["rotation"], 0.5f, q);
        Assert.Equal(1f, MathF.Abs(q[3]), 4);
        Assert.Equal(0f, q[0], 4);

        // CubicSpline with zero tangents from 0 to 1 at t=0.5 evaluates to 0.5.
        Span<float> scalar = stackalloc float[1];
        AnimationCodec.SampleChannel(byPath["game.Glow.intensity"], 0.5f, scalar);
        Assert.Equal(0.5f, scalar[0], 4);

        // Step integer holds previous key until exact next key.
        AnimationCodec.SampleChannel(byPath["game.Glow.stage"], 0.99f, scalar);
        Assert.Equal(1f, scalar[0], 4);
        AnimationCodec.SampleChannel(byPath["game.Glow.stage"], 1.0f, scalar);
        Assert.Equal(3f, scalar[0], 4);

        // Non-animatable field & non-step integer field rejected.
        var badField = new AnimationClipData([new AnimationChannelData(armId, "game.Glow.label", [0f], [1f], AnimationInterpolation.Step)], Duration: 1f);
        Assert.Throws<FormatException>(() => AnimationCodec.DecodeBinary(AnimationCodec.EncodeBinary(badField), app.Registry));

        var badInterp = new AnimationClipData([new AnimationChannelData(armId, "game.Glow.stage", [0f, 1f], [0f, 2f], AnimationInterpolation.Linear)], Duration: 1f);
        Assert.Throws<FormatException>(() => AnimationCodec.DecodeBinary(AnimationCodec.EncodeBinary(badInterp), app.Registry));
    }

    [Fact]
    public async Task AnimationPluginBindsAppliesCustomAnimatableComponentCrossfadesAndFiresFinished()
    {
        var customComp = ComponentDefinition.Define(
            "game.Pulse",
            ComponentSchema.Create(("level", FieldSchema.F32.Default(0f).Animatable())));

        var childId = AnimationCodec.TargetId("Child");
        var clipA = new AnimationClipData([new AnimationChannelData(childId, "game.Pulse.level", [0f, 1f], [0f, 10f], AnimationInterpolation.Linear)], Duration: 1f, TargetPaths: new Dictionary<uint, string> { [childId] = "Child" });
        var clipB = new AnimationClipData([new AnimationChannelData(childId, "game.Pulse.level", [0f, 1f], [20f, 20f], AnimationInterpolation.Linear)], Duration: 1f, TargetPaths: new Dictionary<uint, string> { [childId] = "Child" });

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/a.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clipA)),
            ["anims/b.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clipB)),
        });

        await using var app = CreateApp(AppMode.Play, mem, new PluginDefinition("game.pulse", register: [customComp]));
        await app.StartAsync();
        // Dynamic apply system registered in Finish phase.
        Assert.NotNull(app.Registry.GetEntry(SystemDefinition.Kind, "icicle.animation.apply.game.Pulse"));

        var hA = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/a.anim");
        var hB = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/b.anim");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());
        var child = app.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", root)),
            RigComponents.AnimationTarget.Init(("id", childId)),
            customComp.Init(("level", 0f)));

        long finishedCur = 0;

        // Apply loaded assets & play once.
        AnimationCodec.Play(app.World, root, hA, slot: 0, mode: "once", speed: 1f, weight: 1f);
        app.Step(0.5);
        Assert.Equal(5f, (float)app.World.Get(child, customComp)!["level"]!, 2);
        Assert.Empty(DrainMessages(app.World, AnimationComponents.AnimationFinished, ref finishedCur));

        // Reaching duration finishes once clip and emits AnimationFinished.
        app.Step(0.6);
        Assert.Equal(10f, (float)app.World.Get(child, customComp)!["level"]!, 2);
        Assert.Single(DrainMessages(app.World, AnimationComponents.AnimationFinished, ref finishedCur));

        // Crossfade from clipA (at 10) to clipB (at 20) over 1.0s => halfway is ~15.
        AnimationCodec.Crossfade(app.World, root, hB, duration: 1f, mode: "loop");
        app.Step(0.5);
        Assert.Equal(15f, (float)app.World.Get(child, customComp)!["level"]!, 1);
    }

    [Fact]
    public async Task AnimationBindAndApplyPreservesBitExactHashAndClipRecordSemantics()
    {
        var j0 = AnimationCodec.TargetId("Root/J0");
        var j1 = AnimationCodec.TargetId("Root/J1");
        var j2 = AnimationCodec.TargetId("Root/J2");
        var s45 = MathF.Sin(MathF.PI / 8f);
        var c45 = MathF.Cos(MathF.PI / 8f);

        var clipA = new AnimationClipData(
            [
                new AnimationChannelData(j0, "translation", [0f, 1f], [0f, 0f, 0f, 2f, 4f, -2f]),
                new AnimationChannelData(j0, "rotation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, s45, 0f, c45]),
                new AnimationChannelData(j1, "translation", [0f, 1f], [1f, 0f, 0f, 1f, 3f, 0f]),
                new AnimationChannelData(j2, "scale", [0f, 1f], [1f, 1f, 1f, 2f, 2f, 2f]),
            ],
            Duration: 1f);
        var clipB = new AnimationClipData(
            [
                new AnimationChannelData(j0, "translation", [0f, 1f], [4f, 0f, 2f, 4f, 2f, 2f]),
                new AnimationChannelData(j0, "rotation", [0f, 1f], [0f, 0f, s45, c45, s45, 0f, 0f, c45]),
                new AnimationChannelData(j1, "translation", [0f, 1f], [-1f, 2f, 0f, 3f, 2f, 0f]),
            ],
            Duration: 1f);

        async Task<(string Hash, AnimationClip ClipA)> RunAsync(ExecutorMode mode, int workers)
        {
            var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
            {
                ["a.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clipA)),
                ["b.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clipB)),
            });
            var srcPlugin = new PluginDefinition("test.anim.src", register: [mem]);
            var host = new MultithreadedHost(coreBudget: Math.Max(4, workers));
            await using var app = App.Create(new AppOptions(
                Plugins: [AnimationPlugin.Instance, srcPlugin],
                Mode: AppMode.Play,
                Host: host,
                ExecutorMode: mode,
                Workers: workers));
            await app.StartAsync();

            var hA = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:a.anim");
            var hB = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:b.anim");
            await app.Assets.SettledAsync();

            // Multiple players: single-slot, multi-slot crossfade, idle player, plus unbound orphan target.
            uint[] jointIds = [j0, j1, j2];
            for (var p = 0; p < 12; p++)
            {
                var root = app.World.Spawn(
                    CoreComponents.Transform.Init(),
                    AnimationComponents.AnimationPlayer.Init());
                for (var j = 0; j < jointIds.Length; j++)
                {
                    app.World.Spawn(
                        CoreComponents.Transform.Init(),
                        CoreComponents.ChildOf.Init(("parent", root)),
                        RigComponents.AnimationTarget.Init(("id", jointIds[j])));
                }
                if (p % 3 == 0)
                {
                    AnimationCodec.Play(app.World, root, hA, slot: 0, mode: "loop", speed: 1f, weight: 1f);
                }
                else if (p % 3 == 1)
                {
                    AnimationCodec.Play(app.World, root, hA, slot: 0, mode: "loop", speed: 1f, weight: 0.6f);
                    AnimationCodec.Play(app.World, root, hB, slot: 1, mode: "loop", speed: 0.75f, weight: 0.4f);
                }
            }
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                RigComponents.AnimationTarget.Init(("id", j0)));

            for (var step = 0; step < 5; step++) app.Step(0.125);
            var hash = WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash;
            var loaded = app.Assets.GetData<AnimationClip>(hA)!;
            return (hash, loaded);
        }

        var (singleHash, loadedA) = await RunAsync(ExecutorMode.Single, 1);
        var (parallelHash, _) = await RunAsync(ExecutorMode.Parallel, 4);
        Assert.Equal("7b3883fe9538a804", singleHash);
        Assert.Equal(singleHash, parallelHash);

        // Clip record equality/hash code must not drift after populating internal channel cache,
        // and `with { Channels = ... }` must not reuse stale cached channels.
        var freshSame = new AnimationClip(loadedA.Duration, loadedA.Channels, loadedA.TargetPaths);
        Assert.Equal(freshSame, loadedA);
        Assert.Equal(freshSame.GetHashCode(), loadedA.GetHashCode());

        var modified = loadedA with { Channels = [] };
        var plugin = new PluginDefinition("test.anim.mod");
        await using var checkApp = App.Create(new AppOptions(Plugins: [AnimationPlugin.Instance, plugin], Mode: AppMode.Play));
        await checkApp.StartAsync();
        var hm = checkApp.Assets.Create($"{AnimationCodec.ClipKind.Id}:#mod", modified);
        var r = checkApp.World.Spawn(CoreComponents.Transform.Init(), AnimationComponents.AnimationPlayer.Init());
        var c = checkApp.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", r)),
            RigComponents.AnimationTarget.Init(("id", j0)));
        AnimationCodec.Play(checkApp.World, r, hm, slot: 0, mode: "loop", speed: 1f, weight: 1f);
        checkApp.Step(0.5);
        Assert.True(checkApp.World.TryGet(c, CoreComponents.Transform, out var tr));
        Assert.Equal(System.Numerics.Vector3.Zero, tr.Translation);
    }

    [Fact]
    public void PlaybackAndVrmSystemsRunBesideOthers()
    {
        Assert.False(SystemAccess.Of(AnimationPlugin.AdvanceSystem).Pinned);
        Assert.False(SystemAccess.Of(VrmPlugin.ExpressionsSystem).Pinned);
        Assert.False(SystemAccess.Of(VrmPlugin.LookAtSystem).Pinned);
    }
}
