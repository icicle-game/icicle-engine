using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render;
using Icicle.Render.Extract;
using Icicle.UI;

/// <summary>Which of <see cref="Game.Loads"/> its Scene is for, from 1, and how much of it there is.</summary>
[IcicleComponent("stress.Config")]
public partial struct StressConfigComponent
{
    [IcicleField(Default = 1u, Min = 1, Max = 6)] public uint Load;
    /// <summary>0 is a smoke test, 1 looks good, 2 is heavy and 3 extreme.</summary>
    [IcicleField(Default = 1u, Min = 0, Max = 3)] public uint Tier;
}

/// <summary>A key of a <see cref="Load"/> and the message it sends.</summary>
public sealed record LoadKey(string Code, string Does, MessageDefinition Sends);

/// <summary>One kind of work for the engine: a Scene in <c>Assets/Scenes</c> and the code in <c>Src/Loads</c> that fills it.</summary>
public sealed class Load
{
    public required string Title { get; init; }
    public required string Scene { get; init; }
    public Lighting? Light { get; init; }
    public LoadKey[] Keys { get; init; } = [];
    /// <summary>Says how much there is at a tier.</summary>
    public required Func<World, int, string> Asks { get; init; }
    /// <summary>Forgets what it has built. Every load does so when another Scene takes over.</summary>
    public required Action<World> Reset { get; init; }
    /// <summary>What it needs beside its Scene once that is there.</summary>
    public Action<World>? Enter { get; init; }
    public required IDefinedEntry[] Entries { get; init; }
}

/// <summary>
/// Six loads in four tiers. Up and Down change the tier, Left, Right or a digit the load. Each also runs on its own, with
/// <c>--scene Assets/Scenes/Physics.scene</c>, and <c>icicle bench</c> measures them.
/// </summary>
public static class Game
{
    public static readonly string[] TierNames = ["smoke", "default", "heavy", "extreme"];

    public static readonly Load[] Loads =
        [GeometryLoad.Load, ParticlesLoad.Load, PhysicsLoad.Load, SpritesLoad.Load, LightingLoad.Load, UiAnimationLoad.Load];

    public static ComponentDefinition<StressConfigComponent> Config => StressConfigComponent.Definition;

    /// <summary>Sets up what the Scene that has just come needs, and clears away what the one before it left.</summary>
    private static SystemDefinition EnterSystem()
    {
        var entered = 0u;
        return SystemDefinition.Define(
            "stress.enter",
            on: CoreSchedules.First,
            edit: EditPolicy.Run,
            paramsMap: new() { ["configs"] = SystemParam.Query([QueryTerm.Read(Config)]), ["world"] = SystemParam.World() },
            run: ctx =>
            {
                var (world, to) = (ctx.World, 0u);
                ctx.Query("configs").ForEach((_, row) => to = row.Get(Config).Load);
                if (to == entered) return;
                entered = to;
                foreach (var load in Loads) load.Reset(world);
                var views = world.GetObjectResource<RenderViews>(RenderViews.Resource);
                views?.SetMode("main", ViewMode.Lit);
                views?.SetUpscaling("main", null);
                if (to == 0) return;
                var now = Loads[to - 1];
                if (now.Light is { } light) world.InsertObjectResource(SceneLightingResources.SceneLighting, light);
                now.Enter?.Invoke(world);
            });
    }

    /// <summary>Turns keys into tiers, into messages of the load, and into another load once its assets are there.</summary>
    private static SystemDefinition KeysSystem(Times times)
    {
        var (next, heading) = (0u, 0);
        var parameters = new Dictionary<string, SystemParam>
        {
            ["world"] = SystemParam.World(),
            ["input"] = SystemParam.Res(InputPlugin.InputState),
            ["configs"] = SystemParam.Query([QueryTerm.Write(Config)]),
        };
        foreach (var key in Loads.SelectMany(l => l.Keys)) parameters[key.Sends.Id] = SystemParam.WriteMessages(key.Sends);
        return SystemDefinition.Define(
            "stress.keys",
            on: CoreSchedules.First,
            after: [InputPlugin.StepSystemId],
            before: ["stress.enter"],
            edit: EditPolicy.Skip,
            paramsMap: parameters,
            run: ctx =>
            {
                times.Begin();
                var (world, input) = (ctx.World, ctx.Resource<InputStateStore>("input"));
                StressConfigComponent now = default;
                ctx.Query("configs").ForEach((_, row) =>
                {
                    now = row.Get(Config);
                    var tier = (int)now.Tier + (input.IsKeyJustPressed("ArrowUp") ? 1 : 0) - (input.IsKeyJustPressed("ArrowDown") ? 1 : 0);
                    if (tier == now.Tier) return;
                    now.Tier = (uint)Math.Clamp(tier, 0, TierNames.Length - 1);
                    row.Set(Config, now);
                });
                if (now.Load == 0) return;
                foreach (var key in Loads[now.Load - 1].Keys)
                {
                    if (input.IsKeyJustPressed(key.Code)) ctx.MessagesWriter(key.Sends.Id).Write();
                }

                var (at, count) = ((int)now.Load - 1, Loads.Length);
                var to = at;
                if (input.IsKeyJustPressed("ArrowRight")) to = (at + 1) % count;
                if (input.IsKeyJustPressed("ArrowLeft")) to = (at + count - 1) % count;
                for (var i = 0; i < count; i++)
                {
                    if (input.IsKeyJustPressed($"Digit{i + 1}")) to = i;
                }
                var assets = world.GetObjectResource<AssetStore>(CoreResources.Assets)!;
                if (to != at) (next, heading) = (assets.Load(Loads[to].Scene), to);
                if (next == 0) return;
                if (assets.GetInfo(next)?.State == AssetState.Failed) throw new InvalidOperationException(assets.GetInfo(next)!.Error);
                if (!Ready(assets, next)) return;
                var scene = (JsonObject)assets.GetData<JsonObject>(next)!.DeepClone();
                next = 0;
                SceneCodec.LoadScene(world, scene, SceneLoadMode.Replace);
                if (world.FindBySceneId("stress") is { } config)
                    world.Set(config, Config, new StressConfigComponent { Load = (uint)heading + 1, Tier = now.Tier });
            });
    }

    private static bool Ready(AssetStore assets, uint scene) =>
        assets.GetInfo(scene)?.State == AssetState.Ready &&
        assets.DependsOn(scene).All(asset => assets.GetInfo(asset)?.State is AssetState.Ready or AssetState.Failed);

    /// <summary>Says what runs and how long it takes: a frame from one to the next, a step from its start to its end.</summary>
    private static SystemDefinition StatusSystem(Times times) => SystemDefinition.Define(
        "stress.status",
        on: CoreSchedules.PostUpdate,
        edit: EditPolicy.Skip,
        paramsMap: new() { ["world"] = SystemParam.World(), ["configs"] = SystemParam.Query([QueryTerm.Read(Config)]), ["screen"] = SystemParam.Screen() },
        run: ctx => ctx.Query("configs").ForEach((_, row) =>
        {
            var (at, tier) = ((int)row.Get(Config).Load, (int)row.Get(Config).Tier);
            var load = Loads[at - 1];
            var took = times.Frame > 0 ? string.Create(CultureInfo.InvariantCulture, $" | frame {times.Frame:F1} ms | step {times.Step:F1} ms") : "";
            var keys = string.Concat(load.Keys.Select(k => $" | {k.Code.Replace("Key", "", StringComparison.Ordinal)}: {k.Does}"));
            void Say(string key, FormattableString line, ScreenColor? color = null) => ctx.Screen.Print(line.ToString(CultureInfo.InvariantCulture),
                new ScreenPrintOptions { Key = key, Duration = Optional<double?>.Some(0.0), Color = color });
            Say("stress.load", $"{at}/{Loads.Length}  {load.Title} | tier {tier} ({TierNames[tier]}){took}", new ScreenColor(1f, 0.86f, 0.62f));
            Say("stress.tier", $"{load.Asks(ctx.World, tier)}");
            Say("stress.keys", $"Up/Down: tier | Left/Right or 1 to {Loads.Length}: load{keys}");
        }));

    /// <summary>How long a frame takes from one to the next, and a step from its start to its end, both smoothed.</summary>
    private sealed class Times
    {
        private double? _last;
        public IHost? Host { get; set; }
        public double Frame { get; private set; }
        public double Step { get; private set; }

        public void Begin()
        {
            var now = Host?.Now();
            if (now - _last is { } ms) Frame = Smooth(Frame, ms);
            _last = now;
        }

        public void End()
        {
            if (Host?.Now() - _last is { } ms) Step = Smooth(Step, ms);
        }

        private static double Smooth(double shown, double ms) => shown == 0.0 ? ms : shown + (ms - shown) * 0.05;
    }

    public static IPlugin CreatePlugin()
    {
        var times = new Times();
        return new PluginDefinition(
            "stress",
            requires:
            [
                RenderPlugins.Default, ToonPlugin.Plugin, UiPlugin.Plugin, InputPlugin.Instance, PhysicsPlugin.Instance,
                PluginRef.From(JoltPhysicsPlugin.Instance, new JsonObject
                {
                    ["maxBodies"] = 20000,
                    ["maxBodyPairs"] = 262144,
                    ["maxContactConstraints"] = 65536,
                    ["workerThreads"] = "auto",
                }),
            ],
            register: [Config, EnterSystem(), KeysSystem(times), StatusSystem(times), .. Loads.SelectMany(l => l.Entries)],
            startSync: (ctx, _) =>
            {
                foreach (var load in Loads) load.Reset(ctx.World);
                times.Host = ctx.Host;
                ctx.OnStep(times.End);
            });
    }
}
