using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

/// <summary>Colliders between the ears and a source.</summary>
public sealed class SoundOcclusionTests : IAsyncDisposable
{
    private App _app = null!;
    private AssetHandle _clip;

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    /// <summary>A World with ears at the origin and a clip of ten seconds.</summary>
    private async Task StartAsync(PluginDefinition? occlusion = null)
    {
        using var wav = new MemoryStream();
        using (var write = new BinaryWriter(wav))
        {
            const int Bytes = 8000 * 2 * 10;
            write.Write("RIFF"u8); write.Write(36 + Bytes); write.Write("WAVEfmt "u8); write.Write(16);
            write.Write((short)1); write.Write((short)1); write.Write(8000); write.Write(16000); write.Write((short)2); write.Write((short)16);
            write.Write("data"u8); write.Write(Bytes); write.Write(new byte[Bytes]);
        }
        var files = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = wav.ToArray() });
        _app = App.Create(new AppOptions(
            Plugins:
            [
                new PluginDefinition("test.files", register: [files]), AudioPlugin.Instance,
                (JoltPhysicsPlugin.Instance, new JsonObject { ["workerThreads"] = 0 }), occlusion ?? SoundOcclusionPlugin.Plugin,
            ]));
        await _app.StartAsync();
        _clip = _app.Assets.Load("icicle.audio:a.wav");
        await _app.Assets.SettledAsync();
        _app.World.Spawn(new Transform(), new AudioListener());
    }

    private Entity Source(Vector3 at) => _app.World.Spawn(
        new Transform(at), new AudioSource { Clip = _clip, MaxDistance = 1000f, Flags = AudioSourceFlags.Spatial | AudioSourceFlags.Autoplay | AudioSourceFlags.Loop });

    private Entity Wall(Vector3 at, Vector3 halfExtents, uint layers = 1u) => _app.World.Spawn(
        new Transform(at), new RigidBody { Kind = RigidBodyKind.Static }, new Collider { Shape = ColliderShapeKind.Box, HalfExtents = halfExtents, Layers = layers });

    private void Step(int steps = 1)
    {
        for (var i = 0; i < steps; i++) _app.Step(1.0 / 60);
    }

    /// <summary>How much is between, from 0 to 1, by what the cutoff of the only voice has become: 20 kHz where nothing is, 1 kHz behind a wall.</summary>
    private float Blocked() =>
        MathF.Log(20_000f / Assert.Single(((NullAudioBackend)_app.World.Resource<AudioRuntime>().Backend).ActiveVoices).Value.Mix.Cutoff) / MathF.Log(20f);

    [Fact]
    public async Task AWallMufflesWhatIsBehindItFromTheFirstMoment()
    {
        await StartAsync();
        Wall(new Vector3(0f, 0f, -2f), new Vector3(5f, 5f, 0.1f));
        Step();
        Source(new Vector3(0f, 0f, -4f));
        Step();
        Assert.Equal(1f, Blocked(), 3);
    }

    [Fact]
    public async Task ASourceThatWalksBehindAWallFallsDullStepByStep()
    {
        await StartAsync();
        Wall(new Vector3(0f, 0f, -2f), new Vector3(5f, 5f, 0.1f));
        var source = Source(new Vector3(0f, 0f, -1f));
        Step(2);
        Assert.Equal(0f, Blocked(), 3);

        _app.World.Set(source, new Transform(new Vector3(0f, 0f, -4f)));
        Step(5);
        Assert.InRange(Blocked(), 0.1f, 0.8f);
        Step(60);
        Assert.Equal(1f, Blocked(), 2);
        var still = Blocked();
        Step(3);
        Assert.Equal(still, Blocked(), 3);
    }

    // The edge of the wall is at the source: what comes past it is still heard.
    [Fact]
    public async Task ASourceAtTheEdgeOfAWallIsHalfHeard()
    {
        await StartAsync();
        Wall(new Vector3(-5f, 0f, -2f), new Vector3(4.95f, 5f, 0.1f));
        Source(new Vector3(0f, 0f, -4f));
        Step(4);
        Assert.InRange(Blocked(), 0.2f, 0.8f);
    }

    // The wall behind a loudspeaker and the floor under it keep nothing from the ears.
    [Fact]
    public async Task WhatASourceStandsAgainstDoesNotMuffleIt()
    {
        await StartAsync();
        Wall(new Vector3(0.3f, 0f, -4f), new Vector3(0.1f, 5f, 5f));
        Wall(new Vector3(0f, -0.3f, -4f), new Vector3(5f, 0.1f, 5f));
        Source(new Vector3(0f, 0f, -4f));
        Step(5);
        Assert.Equal(0f, Blocked(), 3);
    }

    // The ears are 1.7 m above a floor of 0.2 m.
    [Theory]
    [InlineData(0f, 0f, -4f, 0f)]
    [InlineData(0f, -0.02f, -4f, 0f)] // two bodies that meet are a little inside each other
    [InlineData(3f, -0.02f, -20f, 0f)]
    [InlineData(0f, -0.25f, -4f, 1f)] // under the floor
    public async Task ASoundFromWhereSomethingTouchesAColliderIsNotMuffledByIt(float x, float y, float z, float blocked)
    {
        await StartAsync();
        var down = new Vector3(0f, -1.7f, 0f);
        Wall(down + new Vector3(0f, -0.1f, 0f), new Vector3(50f, 0.1f, 50f));
        Step();
        _app.World.Send(new PlaySound(_clip, down + new Vector3(x, y, z)) { MaxDistance = 1000f });
        Step();
        Assert.Equal(blocked, Assert.Single(_app.World.Resource<AudioRuntime>().Status(_app.World, _app.Assets, new AudioMixer()).ActiveVoices).Heard!.Blocked, 3);
    }

    [Fact]
    public async Task ItsOwnColliderThoseOfItsParentsAndSensorsDoNotMuffleASource()
    {
        await StartAsync();
        var car = Wall(new Vector3(0f, 0f, -4f), new Vector3(1f));
        var radio = Source(Vector3.Zero);
        _app.World.Insert(radio, new ChildOf(car));
        var sensor = Wall(new Vector3(0f, 0f, -2f), new Vector3(1f));
        _app.World.Set(sensor, new Collider { Shape = ColliderShapeKind.Box, HalfExtents = new Vector3(1f), Flags = ColliderFlags.Sensor });
        Step(5);
        Assert.Equal(0f, Blocked(), 3);
    }

    [Fact]
    public async Task OnlyTheChosenLayersMuffle()
    {
        await StartAsync();
        Wall(new Vector3(0f, 0f, -2f), new Vector3(5f, 5f, 0.1f), layers: 1u << 2);
        _app.World.InsertResource(SoundOcclusion.Definition, ("layerMask", ~(1u << 2)));
        Step();
        Source(new Vector3(0f, 0f, -4f));
        Step();
        Assert.Equal(0f, Blocked(), 3);
    }

    [Fact]
    public async Task ASoundWithoutAnEntityIsMuffledToo()
    {
        await StartAsync();
        Wall(new Vector3(0f, 0f, -2f), new Vector3(5f, 5f, 0.1f));
        Step();
        _app.World.Send(new PlaySound(_clip, new Vector3(0f, 0f, -4f)));
        Step();
        Assert.Equal(1f, Blocked(), 3);
    }

    [Fact]
    public async Task TheWorldDoesNotNotice()
    {
        var with = await RunAsync(SoundOcclusionPlugin.Plugin);
        // The same Resources, and no rays.
        var without = await RunAsync(new PluginDefinition("icicle.testNoRays", register: [SoundOcclusion.Definition]));
        Assert.Equal(without, with);

        async Task<List<string>> RunAsync(PluginDefinition occlusion)
        {
            await StartAsync(occlusion);
            Wall(new Vector3(0f, 0f, -2f), new Vector3(5f, 5f, 0.1f));
            var falls = Source(new Vector3(0f, 3f, -4f));
            _app.World.Insert(falls, new RigidBody());
            _app.World.Insert(falls, new Collider { Shape = ColliderShapeKind.Sphere, Radius = 0.2f });
            var hashes = new List<string>();
            for (var i = 0; i < 30; i++)
            {
                Step();
                hashes.Add(WorldHasher.Compute(_app.World).Hash.ToString());
            }
            await _app.DisposeAsync();
            return hashes;
        }
    }
}
