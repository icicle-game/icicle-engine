using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Render;
using Icicle.Text;
using Icicle.UI;

/// <summary>Per-character orbital kinematics and clip blending parameters.</summary>
[IcicleComponent("stress.uiAnimation.Rig")]
public partial struct RigAgent
{
    public uint Index;
    public uint Mode;
    public float Radius;
    public float BaseAngle;
    public float AngularSpeed;
    public float Phase;
    public float Scale;
}

/// <summary>The figure, its clips, and the materials to dress it with in place of those it comes <see cref="From"/>.</summary>
[IcicleComponent("stress.uiAnimation.Assets")]
public partial struct UiAnimationAssets
{
    [IcicleField(AssetKind = "icicle.scene")] public AssetHandle Character;
    [IcicleField(AssetKind = "icicle.animationClip")] public AssetHandle Walk;
    [IcicleField(AssetKind = "icicle.animationClip")] public AssetHandle Run;
    [IcicleField(AssetKind = "icicle.animationClip")] public AssetHandle Dance;
    [IcicleField(AssetKind = "icicle.material")] public InlineArray4<AssetHandle> From;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle Skin;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle Bottom;
    [IcicleField(AssetKind = "icicle.material")] public AssetHandle Hair;
    [IcicleField(AssetKind = "icicle.material")] public InlineArray3<AssetHandle> Tops;
}

[IcicleMessage("stress.uiAnimation.ToggleMemo")]
public partial struct ToggleMemo;

/// <summary>Deterministic counters exposed for inspection and verification.</summary>
[IcicleResource("stress.uiAnimation.State")]
public partial struct UiAnimationCounters
{
    public uint Tier;
    public uint Rigs;
    public uint Joints;
    public uint UiNodes;
    public uint MemoEnabled = 1u;
}

/// <summary>Hundreds of dressed figures that walk, run and dance, behind a wall of up to 12,000 UI nodes in three scripts.</summary>
public static class UiAnimationLoad
{
    private const uint JointsPerRig = 60u;
    private const float GoldenAngle = 2.3999632f;
    private const float WalkDuration = 1.05f;
    private const float RunDuration = 0.70f;
    private const float DanceDuration = 4.0f;
    private const int HeaderOverheadNodes = 6; // root, header, title, metrics, cjk-tag, grid
    private const int NodesPerCard = 4;        // card container + Latin + mono + CJK label
    private const int MaxChunks = 10;

    private readonly record struct TierSpec(
        string Name,
        uint Rigs,
        uint UiNodes,
        int Chunks,
        float CameraDist,
        float CameraHeight);

    // Every tier satisfies: HeaderOverheadNodes + Chunks + Cards * NodesPerCard == UiNodes exactly.
    private static readonly TierSpec[] Tiers =
    [
        new("smoke", 16u, 64u, 2, 11f, 5.2f),
        new("default", 128u, 1000u, 10, 22f, 10.5f),
        new("heavy", 320u, 4000u, 10, 32f, 15.5f),
        new("extreme", 640u, 12000u, 10, 44f, 21.0f),
    ];

    // TextEngine maps "ui" -> Inter + Noto Sans SC fallback, "mono" -> JetBrains Mono + Noto Sans SC fallback.
    private static readonly TextStyle TitleStyle = new("ui", 12.0, 15.0);
    private static readonly TextStyle MetricsStyle = new("mono", 10.0, 13.0);

    private static readonly string[] CjkStates = ["行走", "奔跑", "舞蹈", "巡逻"];

    private static readonly UiColor HeaderBg = new(0.05, 0.08, 0.14, 0.88);
    private static readonly UiColor HeaderBorder = new(0.24, 0.42, 0.68, 0.85);
    private static readonly UiColor CardBgEven = new(0.08, 0.11, 0.18, 0.72);
    private static readonly UiColor CardBgOdd = new(0.11, 0.15, 0.23, 0.72);
    private static readonly UiColor CardBorder = new(0.22, 0.31, 0.46, 0.65);
    private static readonly UiColor TextLight = new(0.94, 0.97, 1.0, 1.0);
    private static readonly UiColor TextMono = new(0.58, 0.88, 0.96, 1.0);
    private static readonly UiColor TextCjk = new(0.98, 0.84, 0.56, 1.0);

    private sealed class Runtime : IResource<Runtime>
    {
        public static ResourceDefinition<Runtime> Definition { get; } = ResourceDefinition.DefineObject<Runtime>("stress.uiAnimation.Runtime", state: false);

        /// <summary>What the HUD shows, -1 before there is anything.</summary>
        public int Tier = -1;
        public bool MemoEnabled;
        public uint FrameTick;
        public readonly int[] ChunkPulses = new int[MaxChunks];
        public UiTree? HudTree;
    }

    private readonly record struct Grid(int Across, double ChunkWidth, double ChunkHeight, int Rows);

    private static UiNode BuildChunk(int chunkIdx, int startCard, int cardCount, int pulse, Grid grid)
    {
        var pitchY = grid.ChunkHeight / grid.Rows;
        var unit = Math.Clamp(Math.Floor(pitchY / 38 * 32), 1, 32) / 32;
        var gap = 2 * unit;
        var latin = new TextStyle("ui", 8.5 * unit, 10 * unit);
        var mono = new TextStyle("mono", 8 * unit, 10 * unit);
        var cjkStyle = new TextStyle("ui", 8 * unit, 10 * unit);
        var cards = new UiNode[cardCount];
        for (var i = 0; i < cardCount; i++)
        {
            var id = startCard + i;
            // Distribute the remainder over the rows so even a partial chunk fills its area.
            var row = i * grid.Rows / cardCount;
            var first = (row * cardCount + grid.Rows - 1) / grid.Rows;
            var end = ((row + 1) * cardCount + grid.Rows - 1) / grid.Rows;
            var pitchX = grid.ChunkWidth / (end - first);
            var pct = 65 + ((id * 17 + pulse * 7) % 35);
            var cjk = CjkStates[(id + pulse) % CjkStates.Length];
            cards[i] = new UiNode
            {
                Key = $"card-{id}",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = (i - first) * pitchX,
                    Top = row * pitchY,
                    Width = pitchX - gap,
                    Height = pitchY - gap,
                    Radius = Radii.All(3 * unit),
                    Padding = Edges.All(2 * unit),
                    Background = ((id + pulse) & 1) == 0 ? CardBgEven : CardBgOdd,
                    Border = new UiBorder(unit, CardBorder),
                    FlexDirection = FlexDirection.Column,
                    Gap = Gap.All(unit),
                },
                Children =
                [
                    new UiNode
                    {
                        Key = $"card-l-{id}",
                        Text = new UiText(string.Create(CultureInfo.InvariantCulture, $"UNIT-{id:D4}"), latin),
                        Style = new UiStyle { Color = TextLight },
                    },
                    new UiNode
                    {
                        Key = $"card-m-{id}",
                        Text = new UiText(string.Create(CultureInfo.InvariantCulture, $"60J {pct:D2}%"), mono),
                        Style = new UiStyle { Color = TextMono },
                    },
                    new UiNode
                    {
                        Key = $"card-c-{id}",
                        Text = new UiText(cjk, cjkStyle),
                        Style = new UiStyle { Color = TextCjk },
                    },
                ],
            };
        }

        return new UiNode
        {
            Key = $"chunk-{chunkIdx}",
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = chunkIdx % grid.Across * grid.ChunkWidth,
                Top = chunkIdx / grid.Across * grid.ChunkHeight,
                Width = grid.ChunkWidth,
                Height = grid.ChunkHeight,
            },
            Children = cards,
        };
    }

    private static UiTree CreateHudTree(Runtime rt, int initialWidth, int initialHeight)
    {
        UiNode Build(IUiBuildContext ctx)
        {
            var width = rt.HudTree!.Width;
            var height = rt.HudTree.Height;
            if (rt.Tier < 0)
            {
                // Deferred until the first Update step spawns the active tier.
                return new UiNode
                {
                    Key = "hud-root",
                    Style = new UiStyle
                    {
                        Width = DimensionValue.Percent(100),
                        Height = DimensionValue.Percent(100),
                    },
                };
            }

            var tier = rt.Tier;
            var spec = Tiers[tier];
            var chunkCount = spec.Chunks;
            var totalCards = ((int)spec.UiNodes - HeaderOverheadNodes - chunkCount) / NodesPerCard;
            var baseCards = totalCards / chunkCount;
            var extraCards = totalCards % chunkCount;
            var margin = Math.Min(8, Math.Min(width, height) * 0.02);
            var gridWidth = width - 2 * margin;
            var top = Math.Min(56, height * 0.30);
            var headerHeight = Math.Clamp(height * 0.12, 20, 26);
            var gridHeight = Math.Min(height * 0.43, height - top - headerHeight - 2 * margin);
            var across = chunkCount == 2 ? 2 : width >= height ? 5 : 2;
            var chunkW = gridWidth / across;
            var chunkH = gridHeight / (chunkCount / across);
            var capacity = (totalCards + chunkCount - 1) / chunkCount;
            // The three lines and their padding fit in a 62 by 38 logical cell at full size.
            var columns = Math.Max(1, (int)Math.Sqrt(capacity * chunkW / chunkH * 38 / 62));
            var rows = (capacity + columns - 1) / columns;
            var grid = new Grid(across, chunkW, chunkH, rows);
            var memoEnabled = rt.MemoEnabled;

            var chunks = new UiNode[chunkCount];
            var cursor = 0;
            for (var c = 0; c < chunkCount; c++)
            {
                var count = baseCards + (c < extraCards ? 1 : 0);
                var start = cursor;
                cursor += count;
                var chunkIdx = c;
                var pulse = rt.ChunkPulses[c];
                chunks[c] = memoEnabled
                    ? ctx.Memo(
                        $"chunk-{chunkIdx}",
                        new object?[] { tier, chunkIdx, start, count, pulse, grid },
                        () => BuildChunk(chunkIdx, start, count, pulse, grid))
                    : BuildChunk(chunkIdx, start, count, pulse, grid);
            }

            var compact = gridWidth < 680;
            var modeTag = memoEnabled ? "MEMO ON" : "MEMO OFF";
            var metrics = compact
                ? string.Create(CultureInfo.InvariantCulture, $"{spec.Rigs} R | {spec.UiNodes:N0} UI | {modeTag} | F{rt.FrameTick}")
                : string.Create(CultureInfo.InvariantCulture, $"T{tier} {spec.Name.ToUpperInvariant()} | {spec.Rigs} RIGS / {spec.Rigs * JointsPerRig:N0}J | {spec.UiNodes:N0} UI | {modeTag} | F{rt.FrameTick}");

            return new UiNode
            {
                Key = "hud-root",
                Style = new UiStyle
                {
                    Width = DimensionValue.Percent(100),
                    Height = DimensionValue.Percent(100),
                },
                Children =
                [
                    new UiNode
                    {
                        Key = "hud-header",
                        Style = new UiStyle
                        {
                            Position = PositionMode.Absolute,
                            Left = margin,
                            Top = top + gridHeight + margin,
                            Width = DimensionValue.Px(gridWidth),
                            Height = headerHeight,
                            Radius = Radii.All(6),
                            Padding = Edges.All(2),
                            Background = HeaderBg,
                            Border = new UiBorder(1.0, HeaderBorder),
                            FlexDirection = FlexDirection.Row,
                            JustifyContent = JustifyContent.SpaceBetween,
                            AlignItems = AlignItems.Center,
                        },
                        Children =
                        [
                            new UiNode
                            {
                                Key = "hud-title",
                                Text = new UiText(compact ? $"T{tier}" : "ICICLE Telemetry Deck", TitleStyle),
                                Style = new UiStyle { Color = TextLight },
                            },
                            new UiNode
                            {
                                Key = "hud-metrics",
                                Text = new UiText(metrics, MetricsStyle),
                                Style = new UiStyle { Color = TextMono },
                            },
                            new UiNode
                            {
                                Key = "hud-cjk-tag",
                                Text = new UiText(compact ? "压测" : "骨骼与界面压测", TitleStyle),
                                Style = new UiStyle { Color = TextCjk },
                            },
                        ],
                    },
                    new UiNode
                    {
                        Key = "hud-grid",
                        Style = new UiStyle
                        {
                            Position = PositionMode.Absolute,
                            Left = margin,
                            Top = top,
                            Width = DimensionValue.Px(gridWidth),
                            Height = gridHeight,
                        },
                        Children = chunks,
                    },
                ],
            };
        }

        return new UiTree(Build, initialWidth, initialHeight);
    }

    private static readonly SystemDefinition BuildSystem = SystemDefinition.Define(
        "stress.uiAnimation.build",
        on: CoreSchedules.Update,
        run: static (ResMut<Runtime> runtime, ResMut<Built> built, ResMut<UiAnimationCounters> counters, MessageReader<ToggleMemo> toggles, Query<StressConfig, UiAnimationAssets> configs,
            Query<With<RigAgent>> rigs, Query<Camera, Mut<Transform>> cameras, Commands commands) =>
        {
            var rt = runtime.Value;
            var memo = counters.Value.MemoEnabled;
            foreach (var _ in toggles) memo ^= 1u;

            foreach (var (config, assets) in configs)
            {
                var tier = config.Tier;
                var spec = Tiers[tier];
                if (built.Value.Tier != tier)
                {
                    built.Value = built.Value with { Tier = (int)tier };
                    Array.Clear(rt.ChunkPulses);

                    foreach (var (entity, _) in rigs) commands.Despawn(entity);

                    var pitch = SimMath.AxisAngle(Vector3.UnitX, -SimMath.Atan2(spec.CameraHeight * 0.65f, spec.CameraDist));
                    foreach (var (camera, transform) in cameras)
                    {
                        if (camera.Order == 0) transform.Value = new Transform(new Vector3(0f, spec.CameraHeight, spec.CameraDist), pitch);
                    }

                    for (uint i = 0; i < spec.Rigs; i++)
                    {
                        var mode = i % 3u;
                        var radius = 1.35f * MathF.Sqrt(i + 0.8f);
                        var baseAngle = i * GoldenAngle;
                        var linearSpeed = mode == 0u ? 1.3f : mode == 1u ? 3.2f : 0f;
                        var angularSpeed = radius > 0.25f ? (linearSpeed / radius) * ((i & 1u) == 0u ? 1f : -1f) : 0f;
                        var scale = 0.92f + 0.16f * ((i * 0.7549f) % 1f);
                        commands.Spawn(
                            new RigAgent
                            {
                                Index = i,
                                Mode = mode,
                                Radius = radius,
                                BaseAngle = baseAngle,
                                AngularSpeed = angularSpeed,
                                Phase = (i * 0.618034f) % 1f,
                                Scale = scale,
                            },
                            new Transform(new Vector3(SimMath.Sin(baseAngle) * radius, 0f, SimMath.Cos(baseAngle) * radius)) { Scale = new Vector3(scale) },
                            new SceneInstance { Scene = assets.Character },
                            new AnimationPlayer());
                    }
                }

                (rt.Tier, rt.MemoEnabled) = ((int)tier, memo != 0u);
                rt.FrameTick++;
                if ((rt.FrameTick & 3u) == 0u)
                {
                    rt.ChunkPulses[(int)((rt.FrameTick >> 2) % (uint)spec.Chunks)]++;
                }
                rt.HudTree?.Invalidate();

                counters.Value = new UiAnimationCounters
                {
                    Tier = tier,
                    Rigs = spec.Rigs,
                    Joints = spec.Rigs * JointsPerRig,
                    UiNodes = spec.UiNodes,
                    MemoEnabled = memo,
                };
            }
        });

    private static readonly SystemDefinition AnimateRigsSystem = SystemDefinition.Define(
        "stress.uiAnimation.animate",
        on: CoreSchedules.Update,
        after: ["stress.uiAnimation.build"],
        parallel: true,
        run: static (Query<RigAgent, Mut<Transform>, Mut<AnimationPlayer>> rigs, Query<UiAnimationAssets> configs, TimeData time) =>
        {
            var elapsed = time.Elapsed;
            foreach (UiAnimationAssets assets in configs)
            {
                foreach (var (a, transform, animation) in rigs)
                {
                    var angle = a.BaseAngle + elapsed * a.AngularSpeed;
                    var x = SimMath.Sin(angle) * a.Radius;
                    var z = SimMath.Cos(angle) * a.Radius;
                    var heading = a.Mode == 2u
                        ? angle + MathF.PI
                        : angle + (a.AngularSpeed >= 0f ? MathF.PI * 0.5f : -MathF.PI * 0.5f);
                    transform.Value = new Transform(new Vector3(x, 0f, z), SimMath.AxisAngle(Vector3.UnitY, heading), new Vector3(a.Scale));

                    // The clip of its Mode plays alone; the others keep time beside it.
                    var player = animation.Value;
                    player.Clip = default;
                    player.Clip[0] = assets.Walk;
                    player.Clip[1] = assets.Run;
                    player.Clip[2] = assets.Dance;
                    player.Time = default;
                    player.Time[0] = (elapsed + a.Phase * WalkDuration) % WalkDuration;
                    player.Time[1] = (elapsed + a.Phase * RunDuration) % RunDuration;
                    player.Time[2] = (elapsed + a.Phase * DanceDuration) % DanceDuration;
                    player.Speed = default;
                    player.Weight = default;
                    player.Weight[(int)a.Mode] = 1f;
                    animation.Value = player;
                }
            }
        });

    /// <summary>The figure that <paramref name="part"/> is a part of.</summary>
    private static bool TryFigureOf(Entity part, Query<ChildOf> parents, Query<RigAgent> rigs, out RigAgent rig)
    {
        while (!rigs.TryGet(part, out rig))
        {
            if (!parents.TryGet(part, out var above)) return false;
            part = above.Parent;
        }
        return true;
    }

    private static readonly SystemDefinition DressRigsSystem = SystemDefinition.Define(
        "stress.uiAnimation.dress",
        on: CoreSchedules.Update,
        after: ["stress.uiAnimation.build"],
        run: static (Query<SkinnedMesh, Without<MaterialOverrides>> bare, Query<ChildOf> parents, Query<RigAgent> rigs, Query<UiAnimationAssets> configs, Commands commands) =>
        {
            if (!bare.Any()) return;
            foreach (UiAnimationAssets assets in configs)
            {
                foreach (var (entity, _, _) in bare)
                {
                    if (!TryFigureOf(entity, parents, rigs, out var rig)) continue;
                    var overrides = new MaterialOverrides();
                    for (var i = 0; i < 4; i++) overrides.From[i] = assets.From[i];
                    overrides.To[0] = assets.Skin;
                    overrides.To[1] = assets.Tops[(int)(rig.Index % 3u)];
                    overrides.To[2] = assets.Bottom;
                    overrides.To[3] = assets.Hair;
                    commands.Set(entity, overrides);
                }
            }
        });

    public static readonly Load Load = new()
    {
        Title = "UI and animation",
        Scene = "icicle.scene:qqjezz1hvy",
        Light = new Lighting([0.58f, 0.85f, 0.45f], [3.2f, 2.85f, 2.4f], [0.34f, 0.4f, 0.54f], [0.16f, 0.14f, 0.14f]),
        Keys =
        [
            new("KeyB", "Memo", static world => world.Send(new ToggleMemo())),
        ],
        Asks = static (world, tier) =>
        {
            var spec = Tiers[tier];
            var memo = world.Resource<UiAnimationCounters>().MemoEnabled != 0u ? "on" : "off";
            return $"{spec.Rigs} figures ({spec.Rigs * JointsPerRig:N0} joints) | {spec.UiNodes:N0} UI nodes | Memo {memo}";
        },
        Reset = static world =>
        {
            var ui = world.Resource<UiRuntime>();
            // There is no Runtime yet when the game starts.
            if (world.GetObjectResource(Runtime.Definition)?.HudTree is { } shown && ui.WindowSurface("main")?.Tree == shown) ui.RemoveWindowUi("main");
            world.SetResource(new Runtime());
            world.SetResource(new UiAnimationCounters());
        },
        Enter = static world =>
        {
            var (width, height) = (640, 360);
            var views = world.Resource<RenderViews>();
            if (views.Targets.Windows.TryGetValue("main", out var window)) (width, height) = ((int)window.Width, (int)window.Height);
            views.SetUpscaling("main", new UpscalingSettings("tsr", UpscaleQuality.Quality, Sharpness: 0.25f));
            var runtime = world.Resource<Runtime>();
            runtime.HudTree = CreateHudTree(runtime, width, height);
            world.Resource<UiRuntime>().SetWindowUi("main", runtime.HudTree);
        },
        Entries =
        [
            UiAnimationAssets.Definition, RigAgent.Definition, ToggleMemo.Definition, UiAnimationCounters.Definition, Runtime.Definition,
            BuildSystem, AnimateRigsSystem, DressRigsSystem,
        ],
    };
}
