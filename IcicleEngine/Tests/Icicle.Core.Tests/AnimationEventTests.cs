using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class AnimationEventTests
{
    private static App CreateApp(MemoryAssetSource? source = null, AppMode mode = AppMode.Play)
    {
        var plugins = new List<PluginRef>
        {
            TransformPlugin.Instance,
            AnimationPlugin.Instance,
            InspectionPlugin.Instance,
        };
        if (source is not null)
            plugins.Add(new PluginDefinition("test.assets", register: [source]));
        return App.Create(new AppOptions(Plugins: plugins, Mode: mode));
    }

    private static List<Dictionary<string, object?>> DrainEvents(World world, ref long cursor)
    {
        var (first, end) = world.Messages.Live(AnimationComponents.AnimationEvent);
        var from = Math.Max(first, cursor);
        var list = world.Messages.Read(AnimationComponents.AnimationEvent, from, end).ToList();
        cursor = end;
        return list;
    }

    [Fact]
    public void AnimClipEventsRoundtripTomlAndBinarySortedAndRejectInvalid()
    {
        var targetId = AnimationCodec.TargetId("Root");
        var rawEvents = new AnimationEventData[]
        {
            new(0.5f, "sfx.step", "right", 1.5f),
            new(0.0f, "vfx.start"),
            new(0.5f, "anim.mark", "a", 2.0f),
            new(0.5f, "anim.mark", "b", 3.0f),
            new(1.0f, "sfx.land", "heavy", -0.5f),
        };
        var clipData = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events: rawEvents);

        var toml = AnimationCodec.ToToml(clipData);
        Assert.Contains("[[events]]", toml, StringComparison.Ordinal);
        var parsed = AnimationCodec.FromToml(toml, "walk.anim");
        Assert.NotNull(parsed.Events);
        Assert.Equal(5, parsed.Events!.Count);

        // Canonical order: (Time asc, Name asc, original index asc)
        Assert.Equal(0.0f, parsed.Events[0].Time);
        Assert.Equal("vfx.start", parsed.Events[0].Name);
        Assert.Equal("", parsed.Events[0].Payload);
        Assert.Equal(0f, parsed.Events[0].Value);

        Assert.Equal(0.5f, parsed.Events[1].Time);
        Assert.Equal("anim.mark", parsed.Events[1].Name);
        Assert.Equal("a", parsed.Events[1].Payload);
        Assert.Equal(2.0f, parsed.Events[1].Value);

        Assert.Equal(0.5f, parsed.Events[2].Time);
        Assert.Equal("anim.mark", parsed.Events[2].Name);
        Assert.Equal("b", parsed.Events[2].Payload);
        Assert.Equal(3.0f, parsed.Events[2].Value);

        Assert.Equal(0.5f, parsed.Events[3].Time);
        Assert.Equal("sfx.step", parsed.Events[3].Name);
        Assert.Equal("right", parsed.Events[3].Payload);
        Assert.Equal(1.5f, parsed.Events[3].Value);

        Assert.Equal(1.0f, parsed.Events[4].Time);
        Assert.Equal("sfx.land", parsed.Events[4].Name);
        Assert.Equal("heavy", parsed.Events[4].Payload);
        Assert.Equal(-0.5f, parsed.Events[4].Value);

        // Binary round-trip
        var app = App.Assemble([TransformPlugin.Instance, AnimationPlugin.Instance]);
        var bin = AnimationCodec.EncodeBinary(parsed);
        var decoded = AnimationCodec.DecodeBinary(bin, app.Registry, "walk.anim");
        Assert.Equal(5, decoded.Events.Count);
        Assert.Equal("vfx.start", decoded.Events[0].Name);
        Assert.Equal("sfx.land", decoded.Events[4].Name);
        Assert.Equal(-0.5f, decoded.Events[4].Value);

        // Re-encoding decoded AnimationClip preserves events identically.
        var bin2 = AnimationCodec.EncodeBinary(decoded);
        var decoded2 = AnimationCodec.DecodeBinary(bin2, app.Registry, "walk2.anim");
        Assert.Equal(decoded.Events, decoded2.Events);

        // Clip without events omits [[events]] in TOML.
        var plainToml = AnimationCodec.ToToml(new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f));
        Assert.DoesNotContain("events", plainToml, StringComparison.Ordinal);

        // Fail-closed validation: negative time, NaN, empty name, >64 UTF-8 bytes name or payload.
        var tooLongAscii = new string('x', 65);
        var tooLongUtf8 = new string('中', 22); // 66 UTF-8 bytes
        Assert.Throws<FormatException>(() => AnimationCodec.EncodeBinary(new AnimationClipData(
            clipData.Channels, 1f, Events: [new AnimationEventData(-0.1f, "bad")])));
        Assert.Throws<FormatException>(() => AnimationCodec.EncodeBinary(new AnimationClipData(
            clipData.Channels, 1f, Events: [new AnimationEventData(float.NaN, "bad")])));
        Assert.Throws<FormatException>(() => AnimationCodec.EncodeBinary(new AnimationClipData(
            clipData.Channels, 1f, Events: [new AnimationEventData(0.1f, "")])));
        Assert.Throws<FormatException>(() => AnimationCodec.EncodeBinary(new AnimationClipData(
            clipData.Channels, 1f, Events: [new AnimationEventData(0.1f, tooLongAscii)])));
        Assert.Throws<FormatException>(() => AnimationCodec.EncodeBinary(new AnimationClipData(
            clipData.Channels, 1f, Events: [new AnimationEventData(0.1f, "ok", tooLongUtf8)])));
        Assert.Throws<FormatException>(() => AnimationCodec.EncodeBinary(new AnimationClipData(
            clipData.Channels, 1f, Events: [new AnimationEventData(0.1f, "ok", "", float.PositiveInfinity)])));
    }

    [Fact]
    public async Task OnceModeEmitsForwardAndReverseEventsWithoutSkipsOrDoubleFires()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var clip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events:
            [
                new AnimationEventData(0.0f, "start", "s0", 1f),
                new AnimationEventData(0.5f, "mid", "s5", 2f),
                new AnimationEventData(1.0f, "end", "s10", 3f),
            ]);

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/action.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clip)),
        });

        await using var app = CreateApp(mem);
        await app.StartAsync();
        var h = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/action.anim");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("actor"),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());

        long cursor = 0;

        // Forward once: 0 -> 0.5 -> 1.0 -> 1.5 (clamped).
        AnimationCodec.Play(app.World, root, h, slot: 0, mode: "once", speed: 1f, weight: 1f);
        app.Step(0.5);
        var e1 = DrainEvents(app.World, ref cursor);
        Assert.Equal(["start"], e1.Select(m => (string)m["name"]!));
        Assert.Equal(root, (Entity)e1[0]["player"]!);
        Assert.Equal(h, (uint)e1[0]["clip"]!);
        Assert.Equal(0u, (uint)e1[0]["slot"]!);
        Assert.Equal(0u, (uint)e1[0]["layer"]!);
        Assert.Equal("s0", (string)e1[0]["payload"]!);
        Assert.Equal(1f, (float)e1[0]["value"]!, 4);

        app.Step(0.5);
        var e2 = DrainEvents(app.World, ref cursor);
        Assert.Equal(["mid", "end"], e2.Select(m => (string)m["name"]!));

        // Additional steps past end must NEVER double-fire "end".
        app.Step(0.5);
        Assert.Empty(DrainEvents(app.World, ref cursor));

        // Reverse once from t=1.0: 1.0 -> 0.5 -> 0.0 -> -0.5 (clamped).
        app.World.Insert(root, AnimationComponents.AnimationPlayer.Init(
            new AnimationPlayerData(h, 0u, 0u, 0u, new(1f, 0f, 0f, 0f), new(-1f, 1f, 1f, 1f), new(1f, 0f, 0f, 0f), default, 1u, 0u, 0u, 0u)));
        app.Step(0.5);
        var r1 = DrainEvents(app.World, ref cursor);
        Assert.Equal(["end"], r1.Select(m => (string)m["name"]!));

        app.Step(0.5);
        var r2 = DrainEvents(app.World, ref cursor);
        Assert.Equal(["mid", "start"], r2.Select(m => (string)m["name"]!));

        // Additional steps at 0 must NEVER double-fire "start".
        app.Step(0.5);
        Assert.Empty(DrainEvents(app.World, ref cursor));

        // Zero-weight slot emits nothing.
        AnimationCodec.Play(app.World, root, h, slot: 0, mode: "once", speed: 1f, weight: 0f);
        app.Step(1.0);
        Assert.Empty(DrainEvents(app.World, ref cursor));
    }

    [Fact]
    public async Task LoopModeHandlesExactBoundaryAndMultiWrapForwardAndReverseWithoutDoubleFires()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var clip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events:
            [
                new AnimationEventData(0.0f, "zero"),
                new AnimationEventData(0.5f, "half"),
                new AnimationEventData(1.0f, "full"),
            ]);

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/loop.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clip)),
        });

        await using var app = CreateApp(mem);
        await app.StartAsync();
        var h = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/loop.anim");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("runner"),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());
        long cursor = 0;

        // Forward single steps crossing boundary 0.0 -> 0.5 -> 1.0(wrap to 0.0) -> 0.5.
        AnimationCodec.Play(app.World, root, h, slot: 0, mode: "loop", speed: 1f, weight: 1f);
        app.Step(0.5);
        Assert.Equal(["zero"], DrainEvents(app.World, ref cursor).Select(m => (string)m["name"]!));

        app.Step(0.5);
        Assert.Equal(["half", "full"], DrainEvents(app.World, ref cursor).Select(m => (string)m["name"]!));

        app.Step(0.5);
        Assert.Equal(["zero"], DrainEvents(app.World, ref cursor).Select(m => (string)m["name"]!));

        // Multi-wrap forward: curT = 0.5, dt = 2.2 -> rawNext = 2.7 (2 wraps, endT = 0.7).
        // Crosses: [0.5,1.0)+full -> [0,1.0)+full -> [0,0.7)
        // Expected sequence: half, full, zero, half, full, zero, half!
        app.Step(2.2);
        var mw = DrainEvents(app.World, ref cursor);
        Assert.Equal(["half", "full", "zero", "half", "full", "zero", "half"], mw.Select(m => (string)m["name"]!));

        // Next step from 0.7 -> 1.2 (wrap to 0.2): crosses full, zero (NOT half).
        app.Step(0.5);
        Assert.Equal(["full", "zero"], DrainEvents(app.World, ref cursor).Select(m => (string)m["name"]!));

        // Multi-wrap reverse from curT = 0.2, speed = -1, dt = 1.9 -> rawNext = -1.7 (2 wraps, endT = 0.3).
        // Seg 1: (0, 0.2] + zero -> zero
        // Full cycle: (0, 1.0] + zero -> full, half, zero
        // Tail: (0.3, 1.0] -> full, half
        app.World.Insert(root, AnimationComponents.AnimationPlayer.Init(
            new AnimationPlayerData(h, 0u, 0u, 0u, new(0.2f, 0f, 0f, 0f), new(-1f, 1f, 1f, 1f), new(1f, 0f, 0f, 0f), default, 0u, 0u, 0u, 0u)));
        app.Step(1.9);
        var mwr = DrainEvents(app.World, ref cursor);
        Assert.Equal(["zero", "full", "half", "zero", "full", "half"], mwr.Select(m => (string)m["name"]!));
    }

    [Fact]
    public async Task InspectionProtocolExposesClipEventsAndReadMessages()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var clip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events: [new AnimationEventData(0.25f, "footstep", "left", 0.8f)]);

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/walk.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clip)),
        });

        await using var app = CreateApp(mem);
        await app.StartAsync();
        var clipRef = $"{AnimationCodec.ClipKind.Id}:anims/walk.anim";
        var h = app.Assets.Load(clipRef);
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("walker"),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());
        AnimationCodec.Play(app.World, root, h, slot: 0, mode: "once", speed: 1f, weight: 1f);
        app.Step(0.5);

        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var channelsResp = (JsonObject)(await client.CallAsync("animation.clip_channels", new JsonObject { ["clip"] = clipRef }))!;
        var evArr = channelsResp["events"]!.AsArray();
        Assert.Single(evArr);
        Assert.Equal("footstep", evArr[0]!["name"]!.GetValue<string>());
        Assert.Equal("left", evArr[0]!["payload"]!.GetValue<string>());
        Assert.Equal(0.25, evArr[0]!["time"]!.GetValue<double>(), 3);
        Assert.Equal(0.8, evArr[0]!["value"]!.GetValue<double>(), 3);

        var msgResp = (JsonObject)(await client.CallAsync("world.read_messages", new JsonObject
        {
            ["message"] = AnimationComponents.AnimationEvent.Id,
        }))!;
        var msgs = msgResp["messages"]!.AsArray();
        Assert.Single(msgs);
        var m0 = msgs[0]!.AsObject();
        Assert.Equal("footstep", m0["name"]!.GetValue<string>());
        Assert.Equal("left", m0["payload"]!.GetValue<string>());
        Assert.Equal(0.25, m0["time"]!.GetValue<double>(), 3);
        Assert.Equal(0.8, m0["value"]!.GetValue<double>(), 3);
        Assert.Equal(0u, m0["slot"]!.GetValue<uint>());
        Assert.Equal(0u, m0["layer"]!.GetValue<uint>());
    }

    [Fact]
    public async Task OverlayLayerEmitsAnimationEventsWithLayerIndexAndHonorsLayerWeight()
    {
        var targetId = AnimationCodec.TargetId("Arm");
        var clip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events: [new AnimationEventData(0.25f, "slash.hit", "sword", 10f)]);

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/slash.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clip)),
        });

        await using var app = CreateApp(mem);
        await app.StartAsync();
        var h = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/slash.anim");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());

        long cursor = 0;

        // Zero layer weight suppresses events even while time advances.
        AnimationCodec.PlayLayer(app.World, root, layer: 0, h, slot: 1, mode: "once", speed: 1f, weight: 1f, layerWeight: 0f);
        app.Step(0.5);
        Assert.Empty(DrainEvents(app.World, ref cursor));

        // Positive layer weight emits event with layer == 1 (1-based overlay index) and slot == 1.
        AnimationCodec.PlayLayer(app.World, root, layer: 0, h, slot: 1, mode: "once", speed: 1f, weight: 1f, layerWeight: 0.75f);
        app.Step(0.5);
        var evs = DrainEvents(app.World, ref cursor);
        Assert.Single(evs);
        Assert.Equal("slash.hit", (string)evs[0]["name"]!);
        Assert.Equal("sword", (string)evs[0]["payload"]!);
        Assert.Equal(10f, (float)evs[0]["value"]!, 4);
        Assert.Equal(1u, (uint)evs[0]["layer"]!);
        Assert.Equal(1u, (uint)evs[0]["slot"]!);
    }

    [Fact]
    public async Task ReverseLoopTinyStepFromZeroNeverBurstsInteriorEventsOrDoubleFiresBoundary()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var clip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events:
            [
                new AnimationEventData(0.0f, "zero"),
                new AnimationEventData(0.25f, "q1"),
                new AnimationEventData(0.5f, "half"),
                new AnimationEventData(0.75f, "q3"),
                new AnimationEventData(1.0f, "full"),
            ]);

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/rev.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clip)),
        });

        await using var app = CreateApp(mem);
        await app.StartAsync();
        var h = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/rev.anim");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init(
                new AnimationPlayerData(h, 0u, 0u, 0u, default, new(-1f, 1f, 1f, 1f), new(1f, 0f, 0f, 0f), default, 0u, 0u, 0u, 0u)));

        long cursor = 0;

        // Tiny reverse step from t=0: rawNext = -1e-8f wraps to dur - 1e-8f.
        // Must NOT burst interior events (q3/half/q1), and next time must remain strictly inside [0, dur).
        app.Step(1e-8);
        var step1 = DrainEvents(app.World, ref cursor).Select(m => (string)m["name"]!).ToList();
        Assert.DoesNotContain("q1", step1);
        Assert.DoesNotContain("half", step1);
        Assert.DoesNotContain("q3", step1);

        var tAfterTiny = AnimationCodec.ToFloatArray(app.World.Get(root, AnimationComponents.AnimationPlayer)!["time"]!)[0];
        Assert.True(tAfterTiny >= 0f && tAfterTiny < 1f, $"Expected nextT in [0, 1), got {tAfterTiny}");

        // Second tiny reverse step must NOT double-fire any boundary event.
        app.Step(1e-8);
        var step2 = DrainEvents(app.World, ref cursor).Select(m => (string)m["name"]!).ToList();
        Assert.Empty(step2);

        // Follow-up reverse step across second half of clip fires q3 and half, never duplicating full or zero.
        app.Step(0.5);
        var step3 = DrainEvents(app.World, ref cursor).Select(m => (string)m["name"]!).ToList();
        Assert.Equal(["q3", "half"], step3);

        // Combined across the half-cycle: zero and full each fired exactly once!
        var combined = step1.Concat(step2).Concat(step3).ToList();
        Assert.Equal(1, combined.Count(n => n == "zero"));
        Assert.Equal(1, combined.Count(n => n == "full"));
    }

    [Fact]
    public async Task ZeroDurationOnceClipFiresZeroTimeEventAndFinishedExactlyOnce()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var clip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f], [1f, 2f, 3f])],
            Duration: 0f,
            Events: [new AnimationEventData(0f, "pose.snap", "instant", 1f)]);

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/snap.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clip)),
        });

        await using var app = CreateApp(mem);
        await app.StartAsync();
        var h = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/snap.anim");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());
        var part = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationTarget.Init(("id", targetId)));

        AnimationCodec.Play(app.World, root, h, slot: 0, mode: "once", speed: 1f, weight: 1f);

        long evCursor = 0;
        long finCursor = 0;

        // Step 1: fires both the t=0 event AND AnimationFinished exactly once.
        app.Step(1.0 / 60.0);
        var evs1 = DrainEvents(app.World, ref evCursor);
        var (fFirst1, fEnd1) = app.World.Messages.Live(AnimationComponents.AnimationFinished);
        var fin1 = app.World.Messages.Read(AnimationComponents.AnimationFinished, Math.Max(fFirst1, finCursor), fEnd1).ToList();
        finCursor = fEnd1;

        Assert.Single(evs1);
        Assert.Equal("pose.snap", (string)evs1[0]["name"]!);
        Assert.Single(fin1);
        Assert.Equal(root, (Entity)fin1[0]["player"]!);
        Assert.Equal(0u, (uint)fin1[0]["slot"]!);

        // Target pose still samples cleanly at t=0.
        var pos = AnimationCodec.ToFloatArray(app.World.Get(part, CoreComponents.Transform)!["translation"]!);
        Assert.Equal(1f, pos[0], 4);
        Assert.Equal(2f, pos[1], 4);
        Assert.Equal(3f, pos[2], 4);

        // Step 2: fires NEITHER event NOR AnimationFinished again.
        app.Step(1.0 / 60.0);
        var evs2 = DrainEvents(app.World, ref evCursor);
        var (fFirst2, fEnd2) = app.World.Messages.Live(AnimationComponents.AnimationFinished);
        var fin2 = app.World.Messages.Read(AnimationComponents.AnimationFinished, Math.Max(fFirst2, finCursor), fEnd2).ToList();
        finCursor = fEnd2;

        Assert.Empty(evs2);
        Assert.Empty(fin2);
    }

    [Fact]
    public async Task ZeroDurationOnceClipWithNonFiniteSpeedDoesNotFinishOrEmitEvents()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var zeroClip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f], [1f, 2f, 3f])],
            Duration: 0f,
            Events: [new AnimationEventData(0f, "pose.snap", "instant", 1f)]);
        var loopClip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events: [new AnimationEventData(0.5f, "mid")]);

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/snap.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(zeroClip)),
            ["anims/loop.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(loopClip)),
        });

        await using var app = CreateApp(mem);
        await app.StartAsync();
        var hZero = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/snap.anim");
        var hLoop = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/loop.anim");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());

        long evCursor = 0;
        long finCursor = 0;

        // Zero-duration once clip with NaN speed must NOT emit events or AnimationFinished.
        AnimationCodec.Play(app.World, root, hZero, slot: 0, mode: "once", speed: float.NaN, weight: 1f);
        app.Step(1.0 / 60.0);

        Assert.Empty(DrainEvents(app.World, ref evCursor));
        var (fFirst, fEnd) = app.World.Messages.Live(AnimationComponents.AnimationFinished);
        Assert.Empty(app.World.Messages.Read(AnimationComponents.AnimationFinished, Math.Max(fFirst, finCursor), fEnd));
        finCursor = fEnd;
        Assert.Equal(0f, AnimationCodec.ToFloatArray(app.World.Get(root, AnimationComponents.AnimationPlayer)!["time"]!)[0]);

        // PositiveInfinity speed on a looping clip must NOT emit events or corrupt time to NaN.
        AnimationCodec.Play(app.World, root, hLoop, slot: 0, mode: "loop", speed: float.PositiveInfinity, weight: 1f);
        app.Step(1.0 / 60.0);
        Assert.Empty(DrainEvents(app.World, ref evCursor));
        var loopTime = AnimationCodec.ToFloatArray(app.World.Get(root, AnimationComponents.AnimationPlayer)!["time"]!)[0];
        Assert.True(float.IsFinite(loopTime), $"Expected finite loop time, got {loopTime}");

        // Restoring finite speed on zero-duration once clip finishes cleanly once.
        AnimationCodec.Play(app.World, root, hZero, slot: 0, mode: "once", speed: 1f, weight: 1f);
        app.Step(1.0 / 60.0);
        Assert.Single(DrainEvents(app.World, ref evCursor));
        (fFirst, fEnd) = app.World.Messages.Live(AnimationComponents.AnimationFinished);
        Assert.Single(app.World.Messages.Read(AnimationComponents.AnimationFinished, Math.Max(fFirst, finCursor), fEnd));
    }

    [Fact]
    public async Task NonFiniteSlotAndLayerWeightsSuppressAnimationEvents()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var clip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events: [new AnimationEventData(0.25f, "hit")]);

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/action.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clip)),
        });

        await using var app = CreateApp(mem);
        await app.StartAsync();
        var h = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/action.anim");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());

        long cursor = 0;

        // Base player slot with +Infinity weight is skipped by sampling and must not emit events.
        AnimationCodec.Play(app.World, root, h, slot: 0, mode: "once", speed: 1f, weight: float.PositiveInfinity);
        app.Step(0.5);
        Assert.Empty(DrainEvents(app.World, ref cursor));

        // Overlay layer with +Infinity layerWeight written directly to ECS must not emit events.
        AnimationCodec.Play(app.World, root, h, slot: 0, mode: "once", speed: 1f, weight: 0f);
        AnimationCodec.PlayLayer(app.World, root, layer: 0, h, slot: 0, mode: "once", speed: 1f, weight: 1f, layerWeight: 1f);
        var layerRec = app.World.Get(root, AnimationComponents.AnimationLayers)!;
        var layerWeights = AnimationCodec.ToFloatArray(layerRec["layerWeight"]!);
        layerWeights[0] = float.PositiveInfinity;
        app.World.Insert(root, AnimationComponents.AnimationLayers.Init(
            ("stateIndex", layerRec["stateIndex"]),
            ("nextStateIndex", layerRec["nextStateIndex"]),
            ("stateTime", layerRec["stateTime"]),
            ("transitionTime", layerRec["transitionTime"]),
            ("transitionDuration", layerRec["transitionDuration"]),
            ("layerWeight", layerWeights.Select(static v => (object)v).ToArray()),
            ("blendMode", layerRec["blendMode"]),
            ("clip", layerRec["clip"]),
            ("time", layerRec["time"]),
            ("speed", layerRec["speed"]),
            ("weight", layerRec["weight"]),
            ("mode", layerRec["mode"])));
        app.Step(0.5);
        Assert.Empty(DrainEvents(app.World, ref cursor));

        // Overlay layer with +Infinity slot weight must not emit events.
        AnimationCodec.PlayLayer(app.World, root, layer: 0, h, slot: 0, mode: "once", speed: 1f, weight: float.PositiveInfinity, layerWeight: 1f);
        app.Step(0.5);
        Assert.Empty(DrainEvents(app.World, ref cursor));
    }

    [Fact]
    public async Task NonFiniteCurrentTimeResetsToZeroWithoutSpuriousEvents()
    {
        var targetId = AnimationCodec.TargetId("Part");
        var clip = new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events:
            [
                new AnimationEventData(0.25f, "hit"),
                new AnimationEventData(0.75f, "step"),
            ]);

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/loop.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clip)),
        });

        await using var app = CreateApp(mem);
        await app.StartAsync();
        var h = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/loop.anim");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());

        long cursor = 0;
        foreach (var mode in new[] { "loop", "once" })
        {
            foreach (var badTime in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            {
                AnimationCodec.Play(app.World, root, h, slot: 0, mode: mode, speed: 1f, weight: 1f);
                var rec = app.World.Get(root, AnimationComponents.AnimationPlayer)!;
                var times = AnimationCodec.ToFloatArray(rec["time"]!);
                times[0] = badTime;
                app.World.Insert(root, AnimationComponents.AnimationPlayer.Init(
                    ("clip", rec["clip"]),
                    ("time", times.Select(static v => (object)v).ToArray()),
                    ("speed", rec["speed"]),
                    ("weight", rec["weight"]),
                    ("mode", rec["mode"])));

                app.Step(1.0 / 60.0);
                Assert.Empty(DrainEvents(app.World, ref cursor));
                var nextTime = AnimationCodec.ToFloatArray(app.World.Get(root, AnimationComponents.AnimationPlayer)!["time"]!)[0];
                Assert.Equal(0f, nextTime);
            }
        }
    }
}
