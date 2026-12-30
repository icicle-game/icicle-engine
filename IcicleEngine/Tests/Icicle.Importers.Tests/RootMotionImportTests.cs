using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Icicle.Animation;
using Icicle.Core;

namespace Icicle.Importers.Tests;

public sealed class RootMotionImportTests
{
    private const string Hips = "Armature/Hips";

    private static readonly IRegistry Registry = App.Assemble([ImportersPlugin.Instance, AnimationPlugin.Instance]).Registry;

    /// <summary>One channel of a clip: a node, what it drives and its keys.</summary>
    private sealed record Channel(int Node, string Path, float[] Times, float[] Values, string Interpolation = "LINEAR");

    /// <summary>An Armature with <paramref name="armature"/> as its Transform, the Hips in it, and a Leg below them.</summary>
    private static byte[] Model(string armature, params (string Name, Channel[] Channels)[] clips)
    {
        var bin = new List<byte>();
        List<string> accessors = [], views = [], animations = [];
        int Add(float[] numbers, string type, int width)
        {
            views.Add($$"""{ "buffer": 0, "byteOffset": {{bin.Count}}, "byteLength": {{numbers.Length * 4}} }""");
            accessors.Add($$"""{ "bufferView": {{views.Count - 1}}, "componentType": 5126, "count": {{numbers.Length / width}}, "type": "{{type}}" }""");
            var bytes = new byte[numbers.Length * 4];
            for (var i = 0; i < numbers.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), numbers[i]);
            bin.AddRange(bytes);
            return accessors.Count - 1;
        }
        foreach (var (name, channels) in clips)
        {
            List<string> samplers = [], targets = [];
            foreach (var c in channels)
            {
                samplers.Add($$"""{ "input": {{Add(c.Times, "SCALAR", 1)}}, "output": {{(c.Path == "rotation" ? Add(c.Values, "VEC4", 4) : Add(c.Values, "VEC3", 3))}}, "interpolation": "{{c.Interpolation}}" }""");
                targets.Add($$"""{ "sampler": {{samplers.Count - 1}}, "target": { "node": {{c.Node}}, "path": "{{c.Path}}" } }""");
            }
            animations.Add($$"""{ "name": "{{name}}", "samplers": [{{string.Join(",", samplers)}}], "channels": [{{string.Join(",", targets)}}] }""");
        }
        return GltfDocumentTests.BuildGlb($$"""
            {
              "asset": { "version": "2.0" },
              "buffers": [{ "byteLength": {{bin.Count}} }],
              "bufferViews": [{{string.Join(",", views)}}],
              "accessors": [{{string.Join(",", accessors)}}],
              "nodes": [{ "name": "Armature", "children": [1]{{armature}} }, { "name": "Hips", "children": [2] }, { "name": "Leg" }],
              "scenes": [{ "nodes": [0] }], "scene": 0,
              "animations": [{{string.Join(",", animations)}}]
            }
            """, [.. bin]);
    }

    private static async Task<Dictionary<string, AnimationClip>> Import(byte[] glb, string settings)
    {
        var source = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["m.glb"] = glb, ["m.glb.import"] = Encoding.UTF8.GetBytes(settings) });
        var made = await ImportPipeline.ImportAssetAsync(GltfImporter.Definition, "m.glb", p => source.ReadAsync(p), MaterialMappers.All);
        return made.Assets.Where(static a => a.Key.StartsWith("animation/", StringComparison.Ordinal))
            .ToDictionary(static a => a.Key["animation/".Length..], static a => AnimationCodec.DecodeBinary(a.Value, Registry, a.Key), StringComparer.Ordinal);
    }

    private static Matrix4x4 PoseOf(AnimationClip clip, string node, float time)
    {
        var place = Vector3.Zero;
        var turn = Quaternion.Identity;
        foreach (var channel in clip.Channels.Where(c => c.Target == AnimationCodec.TargetId(node)))
        {
            var v = new float[channel.Stride];
            AnimationCodec.SampleChannel(channel, time, v);
            if (channel.Path == "translation") place = new Vector3(v);
            if (channel.Path == "rotation") turn = new Quaternion(v[0], v[1], v[2], v[3]);
        }
        return Matrix4x4.CreateFromQuaternion(turn) * Matrix4x4.CreateTranslation(place);
    }

    /// <summary>The track between its keys, on straight lines.</summary>
    private static (Vector3 Move, float Turn) At(AnimationRootTrack root, float time)
    {
        var next = Math.Clamp(Array.FindIndex(root.Times, key => key >= time), 1, root.Times.Length - 1);
        var part = (time - root.Times[next - 1]) / (root.Times[next] - root.Times[next - 1]);
        Vector3 Key(int i) => new(root.Move[i * 3], root.Move[i * 3 + 1], root.Move[i * 3 + 2]);
        return (Vector3.Lerp(Key(next - 1), Key(next), part), float.Lerp(root.Turn[next - 1], root.Turn[next], part));
    }

    private static float DegreesBetween(Matrix4x4 a, Matrix4x4 b)
    {
        Matrix4x4.Decompose(a, out _, out var qa, out _);
        Matrix4x4.Decompose(b, out _, out var qb, out _);
        // Twice the length of the vector part of the difference: a dot product near 1 is too coarse for a small angle.
        var d = qa * Quaternion.Inverse(qb);
        return 2f * MathF.Asin(MathF.Min(1f, new Vector3(d.X, d.Y, d.Z).Length())) * 180f / MathF.PI;
    }

    /// <summary>Hips that walk an arc of more than a full turn while they bob, lean and start beside the origin, in the space of the armature.</summary>
    private static Channel[] Arc(Matrix4x4 armature, float unit, int keys)
    {
        Matrix4x4.Invert(armature, out var into);
        var turnInto = Quaternion.Inverse(Quaternion.CreateFromRotationMatrix(armature * Matrix4x4.CreateScale(1f / unit)));
        List<float> times = [], places = [], turns = [];
        for (var i = 0; i < keys; i++)
        {
            var t = 2f * i / (keys - 1);
            var yaw = 0.4f + 3.6f * t;
            var place = new Vector3(0.1f + 1.5f * MathF.Sin(0.8f * t), 0.95f + 0.04f * MathF.Cos(9f * t), -0.05f + 1.1f * t);
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.15f + 0.1f * MathF.Sin(5f * t));
            times.Add(t);
            var local = Vector3.Transform(place, into);
            var spin = turnInto * turn;
            places.AddRange([local.X, local.Y, local.Z]);
            turns.AddRange([spin.X, spin.Y, spin.Z, spin.W]);
        }
        return [new(1, "translation", [.. times], [.. places]), new(1, "rotation", [.. times], [.. turns])];
    }

    [Theory]
    [InlineData("", 1f)]
    // Up is Z and the unit is a centimeter, as many tools write it.
    [InlineData(""", "rotation": [-0.70710678, 0, 0, 0.70710678], "scale": [0.01, 0.01, 0.01], "translation": [0.2, 0, 0.3]""", 0.01f)]
    public async Task TheTrackAndThePoseThatRemainsMakeTheOriginalAgain(string transform, float unit)
    {
        var armature = unit == 1f
            ? Matrix4x4.Identity
            : Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateFromQuaternion(Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f)) * Matrix4x4.CreateTranslation(0.2f, 0f, 0.3f);
        var glb = Model(transform, ("Arc", Arc(armature, unit, 61)));
        var original = (await Import(glb, ""))["Arc"];
        var split = (await Import(glb, $"[rootMotion]\nnode = \"{Hips}\"\n"))["Arc"];
        Assert.Null(original.Root);
        Assert.Equal(AnimationCodec.TargetId(Hips), split.Root!.Target);
        // 3.6 radians a second for two seconds, on past a full turn.
        Assert.Equal(7.2f, split.Root.Turn[^1], 0.01f);

        var first = PoseOf(split, Hips, 0f) * armature;
        for (var i = 0; i < 200; i++)
        {
            var t = 2f * i / 199f;
            var root = At(split.Root, t);
            var rest = PoseOf(split, Hips, t) * armature;
            var again = rest * Matrix4x4.CreateRotationY(root.Turn) * Matrix4x4.CreateTranslation(root.Move);
            var was = PoseOf(original, Hips, t) * armature;
            Assert.InRange(Vector3.Distance(again.Translation, was.Translation), 0f, 0.001f);
            Assert.InRange(DegreesBetween(again, was), 0f, 0.1f);
            // On the spot: only the bob is left of the way.
            Assert.InRange(MathF.Abs(rest.M41 - first.M41) + MathF.Abs(rest.M43 - first.M43), 0f, 0.002f);
        }
    }

    [Fact]
    public async Task HeightAndTurnAreTakenOnlyWhenAskedFor()
    {
        var glb = Model("", ("Arc", Arc(Matrix4x4.Identity, 1f, 61)));
        var clip = (await Import(glb, $"[rootMotion]\nnode = \"{Hips}\"\nturn = false\nheight = true\n"))["Arc"];
        var original = (await Import(glb, ""))["Arc"];
        Assert.True(clip.Root!.Height);
        Assert.All(clip.Root.Turn, static turn => Assert.Equal(0f, turn));
        for (var t = 0f; t <= 2f; t += 0.13f)
        {
            Assert.Equal(PoseOf(original, Hips, 0f).M42, PoseOf(clip, Hips, t).M42, 1e-4f);
            Assert.InRange(DegreesBetween(PoseOf(original, Hips, t), PoseOf(clip, Hips, t)), 0f, 0.05f);
        }
    }

    [Fact]
    public async Task ASplineIsFollowedBetweenItsKeys()
    {
        // From rest to rest over 3 m in one second, with both tangents 0: half way at half time, 0.15625 of it at a quarter.
        var glb = Model("", ("Step", [new Channel(1, "translation", [0f, 1f], [0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 1f, 3f, 0f, 0f, 0f], "CUBICSPLINE")]));
        var root = (await Import(glb, $"[rootMotion]\nnode = \"{Hips}\"\n"))["Step"].Root!;
        Assert.Equal(1.5f, At(root, 0.5f).Move.Z, 1e-3f);
        Assert.Equal(3f * 0.15625f, At(root, 0.25f).Move.Z, 1e-3f);
    }

    [Fact]
    public async Task OnlyTheClipsNamedLoseTheirTravel()
    {
        Channel[] walk = [new(1, "translation", [0f, 1f], [0f, 1f, 0f, 0f, 1f, 1.5f])];
        Channel[] kick = [new(2, "translation", [0f, 1f], [0f, 0f, 0f, 0f, 0f, 1f])];
        var glb = Model("", ("Walk", walk), ("Drift", walk), ("Kick", kick));
        var named = await Import(glb, $"[rootMotion]\nnode = \"{Hips}\"\nclips = [\"Walk\"]\n");
        Assert.Equal(1.5f, At(named["Walk"].Root!, 1f).Move.Z, 1e-5f);
        Assert.Null(named["Drift"].Root);
        Assert.Equal(1.5f, PoseOf(named["Drift"], Hips, 1f).M43, 1e-5f);

        // Without a list it is every clip that moves the node.
        var all = await Import(glb, $"[rootMotion]\nnode = \"{Hips}\"\n");
        Assert.NotNull(all["Drift"].Root);
        Assert.Null(all["Kick"].Root);
    }

    [Theory]
    [InlineData("node = \"Armature/Hip\"", "no node \"Armature/Hip\"")]
    [InlineData("node = \"Armature/Hips\"\nclips = [\"Wlak\"]", "no clip \"Wlak\"")]
    [InlineData("node = \"Armature/Hips\"\nclips = [\"Kick\"]", "\"Kick\" does not move \"Armature/Hips\"")]
    [InlineData("node = \"Armature/Hips/Leg\"\nclips = [\"Both\"]", "moves a node above")]
    [InlineData("clips = [\"Walk\"]", "node")]
    public async Task ASettingThatCannotBeMeantIsRefused(string settings, string says)
    {
        Channel[] walk = [new(1, "translation", [0f, 1f], [0f, 1f, 0f, 0f, 1f, 1.5f])];
        Channel[] kick = [new(2, "translation", [0f, 1f], [0f, 0f, 0f, 0f, 0f, 1f])];
        var glb = Model("", ("Walk", walk), ("Kick", kick), ("Both", [.. walk, .. kick]));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => Import(glb, $"[rootMotion]\n{settings}\n"));
        Assert.Contains(says, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANodeAboveMayHaveAChannelThatNeverMovesIt()
    {
        // Exporters write such channels for every node.
        var glb = Model("", ("Walk",
        [
            new Channel(0, "translation", [0f, 1f], [0f, 0f, 2f, 0f, 0f, 2f]),
            new Channel(0, "rotation", [0f, 1f], [0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f]),
            new Channel(1, "translation", [0f, 1f], [0f, 1f, 0f, 0f, 1f, 1.5f]),
        ]));
        var root = (await Import(glb, $"[rootMotion]\nnode = \"{Hips}\"\n"))["Walk"].Root!;
        // The armature looks back, so the hips go back too.
        Assert.Equal(-1.5f, At(root, 1f).Move.Z, 1e-4f);
    }

    [Fact]
    public async Task WithoutAListAClipThatHoldsTheNodeStillKeepsItsPose()
    {
        // Tools that bake every bone write keys for hips that never move.
        Channel[] idle = [new(1, "translation", [0f, 0.5f, 1f], [0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f]), new(1, "rotation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f])];
        Channel[] bob = [new(1, "translation", [0f, 0.5f, 1f], [0f, 1f, 0f, 0f, 1.05f, 0f, 0f, 1f, 0f])];
        Channel[] walk = [new(1, "translation", [0f, 1f], [0f, 1f, 0f, 0f, 1f, 1.5f])];
        var glb = Model("", ("Idle", idle), ("Bob", bob), ("Walk", walk));
        var clips = await Import(glb, $"[rootMotion]\nnode = \"{Hips}\"\n");
        Assert.NotNull(clips["Walk"].Root);
        Assert.Null(clips["Idle"].Root);
        Assert.Null(clips["Bob"].Root);
    }

    [Fact]
    public async Task ARollForwardWithALittleLeanDoesNotSpinTheFigure()
    {
        List<float> times = [], places = [], turns = [];
        for (var i = 0; i <= 60; i++)
        {
            var t = i / 60f;
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 2f * MathF.PI * t) * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.1f * MathF.Sin(MathF.PI * t));
            times.Add(t);
            places.AddRange([0f, 1f, 3f * t]);
            turns.AddRange([turn.X, turn.Y, turn.Z, turn.W]);
        }
        var glb = Model("", ("Roll", [new(1, "translation", [.. times], [.. places]), new(1, "rotation", [.. times], [.. turns])]));
        var root = (await Import(glb, $"[rootMotion]\nnode = \"{Hips}\"\n"))["Roll"].Root!;
        Assert.True(root.Turn.Max(MathF.Abs) < 0.3f, $"it turns by up to {root.Turn.Max(MathF.Abs)}: {string.Join(' ', root.Turn.Select(static t => t.ToString("F2")))}");
    }
}
