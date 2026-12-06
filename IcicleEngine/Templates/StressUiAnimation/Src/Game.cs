using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render;
using Icicle.Render.Extract;
using Icicle.Text;
using Icicle.UI;

/// <summary>Shared stress-template tier selector (0=smoke, 1=default, 2=heavy, 3=extreme).</summary>
[IcicleComponent("stress.Config")]
public partial struct StressConfigComponent
{
    [IcicleField(Default = 1u, Min = 0, Max = 3)]
    public uint Tier;
}

/// <summary>Per-character orbital kinematics and clip blending parameters.</summary>
[IcicleComponent("stress.Rig")]
public partial struct RigAgentComponent
{
    public uint Index;
    public uint Mode;
    public float Radius;
    public float BaseAngle;
    public float AngularSpeed;
    public float Phase;
    public float Scale;
}

/// <summary>Deterministic counters exposed for inspection and verification.</summary>
public struct UiAnimStressState
{
    public uint Tier;
    public uint Rigs;
    public uint Joints;
    public uint UiNodes;
    public uint MemoEnabled;
}

public static class Game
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
    private static readonly TextStyle CardLatinStyle = new("ui", 8.5, 10.0);
    private static readonly TextStyle CardMonoStyle = new("mono", 8.0, 10.0);
    private static readonly TextStyle CardCjkStyle = new("ui", 8.0, 10.0);

    private static readonly string[] CjkStates = ["行走", "奔跑", "舞蹈", "巡逻"];

    private static readonly UiColor HeaderBg = new(0.05, 0.08, 0.14, 0.88);
    private static readonly UiColor HeaderBorder = new(0.24, 0.42, 0.68, 0.85);
    private static readonly UiColor CardBgEven = new(0.08, 0.11, 0.18, 0.72);
    private static readonly UiColor CardBgOdd = new(0.11, 0.15, 0.23, 0.72);
    private static readonly UiColor CardBorder = new(0.22, 0.31, 0.46, 0.65);
    private static readonly UiColor TextLight = new(0.94, 0.97, 1.0, 1.0);
    private static readonly UiColor TextMono = new(0.58, 0.88, 0.96, 1.0);
    private static readonly UiColor TextCjk = new(0.98, 0.84, 0.56, 1.0);

    public static ComponentDefinition<StressConfigComponent> Config => StressConfigComponent.Definition;

    public static ComponentDefinition Assets { get; } = ComponentDefinition.Define(
        "stress.AnimAssets",
        ComponentSchema.Create(
            ("character", FieldSchema.AssetRef("icicle.scene")),
            ("walk", FieldSchema.AssetRef("icicle.animationClip")),
            ("run", FieldSchema.AssetRef("icicle.animationClip")),
            ("dance", FieldSchema.AssetRef("icicle.animationClip")),
            ("from", FieldSchema.Array(FieldSchema.AssetRef("icicle.material"), 4)),
            ("skin", FieldSchema.AssetRef("icicle.material")),
            ("bottom", FieldSchema.AssetRef("icicle.material")),
            ("hair", FieldSchema.AssetRef("icicle.material")),
            ("tops", FieldSchema.Array(FieldSchema.AssetRef("icicle.material"), 3))));

    public static ComponentDefinition<RigAgentComponent> Rig => RigAgentComponent.Definition;

    public static MessageDefinition ToggleMemo { get; } = MessageDefinition.Define("stress.ToggleMemo", ComponentSchema.Empty);

    public static ResourceDefinition<UiAnimStressState> State { get; } = ResourceDefinition.Define<UiAnimStressState>(
        "stress.UiAnimState",
        ComponentSchema.Create(
            ("tier", FieldSchema.U32),
            ("rigs", FieldSchema.U32),
            ("joints", FieldSchema.U32),
            ("uiNodes", FieldSchema.U32),
            ("memoEnabled", FieldSchema.U32)));

    private sealed class RuntimeState
    {
        public required Func<double?> Now { get; init; }
        public uint BuiltTier = uint.MaxValue;
        public bool MemoEnabled = true;
        public uint FrameTick;
        public int HudWidth = 640;
        public int HudHeight = 360;
        public readonly int[] ChunkPulses = new int[MaxChunks];
        public UiTree? HudTree;
        public double? LastMs;
        public double FrameMs;
    }

    private static readonly ObjectResourceDefinition<RuntimeState> RuntimeRes =
        ResourceDefinition.DefineObject<RuntimeState>("stress.UiAnimRuntime", state: false);

    private static uint ClampTier(uint tier) => Math.Min(tier, (uint)(Tiers.Length - 1));

    private static uint[] ToUIntArray(object raw)
    {
        if (raw is uint[] ua) return ua;
        var oa = (object[])raw;
        var res = new uint[oa.Length];
        for (var i = 0; i < oa.Length; i++) res[i] = Convert.ToUInt32(oa[i], CultureInfo.InvariantCulture);
        return res;
    }

    private static UiNode BuildChunk(int chunkIdx, int startCard, int cardCount, int pulse, int gridWidth)
    {
        const double cardW = 112.0;
        const double cardH = 38.0;
        const double gap = 4.0;
        var cols = Math.Max(1, (int)Math.Floor((gridWidth - 8.0) / (cardW + gap)));
        var cards = new UiNode[cardCount];
        for (var i = 0; i < cardCount; i++)
        {
            var id = startCard + i;
            var col = i % cols;
            var row = i / cols;
            var pct = 65 + ((id * 17 + pulse * 7) % 35);
            var cjk = CjkStates[(id + pulse) % CjkStates.Length];
            cards[i] = new UiNode
            {
                Key = $"card-{id}",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = DimensionValue.Px(col * (cardW + gap)),
                    Top = DimensionValue.Px(row * (cardH + gap)),
                    Width = DimensionValue.Px(cardW),
                    Height = DimensionValue.Px(cardH),
                    Radius = Radii.All(4),
                    Padding = Edges.All(3),
                    Background = ((id + pulse) & 1) == 0 ? CardBgEven : CardBgOdd,
                    Border = new UiBorder(1.0, CardBorder),
                    FlexDirection = FlexDirection.Column,
                    Gap = Gap.All(1),
                },
                Children =
                [
                    new UiNode
                    {
                        Key = $"card-l-{id}",
                        Text = new UiText(string.Create(CultureInfo.InvariantCulture, $"UNIT-{id:D4}"), CardLatinStyle),
                        Style = new UiStyle { Color = TextLight },
                    },
                    new UiNode
                    {
                        Key = $"card-m-{id}",
                        Text = new UiText(string.Create(CultureInfo.InvariantCulture, $"60J {pct:D2}%"), CardMonoStyle),
                        Style = new UiStyle { Color = TextMono },
                    },
                    new UiNode
                    {
                        Key = $"card-c-{id}",
                        Text = new UiText(cjk, CardCjkStyle),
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
                Left = DimensionValue.Px(0),
                Top = DimensionValue.Px((chunkIdx % 2) * (cardH + gap)),
                Width = DimensionValue.Px(gridWidth),
                Height = DimensionValue.Px(cardH * 2.0 + gap),
            },
            Children = cards,
        };
    }

    private static UiTree CreateHudTree(RuntimeState rt)
    {
        UiNode Build(IUiBuildContext ctx)
        {
            var width = Math.Max(260, rt.HudWidth);
            var height = Math.Max(160, rt.HudHeight);
            if (rt.BuiltTier == uint.MaxValue)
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

            var tier = rt.BuiltTier;
            var spec = Tiers[tier];
            var chunkCount = spec.Chunks;
            var totalCards = ((int)spec.UiNodes - HeaderOverheadNodes - chunkCount) / NodesPerCard;
            var baseCards = totalCards / chunkCount;
            var extraCards = totalCards % chunkCount;
            var gridWidth = width - 20;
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
                        new object?[] { tier, chunkIdx, start, count, pulse, gridWidth },
                        () => BuildChunk(chunkIdx, start, count, pulse, gridWidth))
                    : BuildChunk(chunkIdx, start, count, pulse, gridWidth);
            }

            var modeTag = memoEnabled ? "MEMO ON" : "FULL REBUILD";
            var metrics = string.Create(
                CultureInfo.InvariantCulture,
                $"T{tier} {spec.Name.ToUpperInvariant()} | {spec.Rigs} RIGS / {spec.Rigs * JointsPerRig:N0}J | {spec.UiNodes:N0} UI | {modeTag} | F{rt.FrameTick}");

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
                            Left = DimensionValue.Px(10),
                            Top = DimensionValue.Px(height - 134),
                            Width = DimensionValue.Px(gridWidth),
                            Height = DimensionValue.Px(28),
                            Radius = Radii.All(6),
                            Padding = Edges.All(6),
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
                                Text = new UiText("ICICLE Telemetry Deck", TitleStyle),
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
                                Text = new UiText("骨骼与界面压测", TitleStyle),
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
                            Left = DimensionValue.Px(10),
                            Top = DimensionValue.Px(height - 100),
                            Width = DimensionValue.Px(gridWidth),
                            Height = DimensionValue.Px(90),
                        },
                        Children = chunks,
                    },
                ],
            };
        }

        return new UiTree(Build, rt.HudWidth, rt.HudHeight);
    }

    private static readonly SystemDefinition InputSystem = SystemDefinition.Define(
        "stress.uianim.input",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(HostInputPlugin.InputFrame),
            ["runtime"] = SystemParam.ResMut(RuntimeRes),
            ["configs"] = SystemParam.Query([QueryTerm.Write(Config)]),
            ["toggleMemo"] = SystemParam.WriteMessages(ToggleMemo),
        },
        run: static ctx =>
        {
            var rt = ctx.Resource<RuntimeState>("runtime");
            var now = rt.Now();
            if (now.HasValue)
            {
                if (rt.LastMs.HasValue)
                {
                    var delta = now.Value - rt.LastMs.Value;
                    rt.FrameMs = rt.FrameMs == 0.0 ? delta : rt.FrameMs + (delta - rt.FrameMs) * 0.08;
                }
                rt.LastMs = now.Value;
            }

            var input = ctx.Resource<InputFrameStore>("input");
            var events = input.Events;
            var memoWriter = ctx.MessagesWriter("toggleMemo");
            var tierDelta = 0;
            for (var i = 0; i < events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
                if (events[i] is not KeyInputEvent { Phase: KeyPhase.Down, Repeat: false } ke) continue;
                switch (ke.Code)
                {
                    case "ArrowUp": tierDelta++; break;
                    case "ArrowDown": tierDelta--; break;
                    case "KeyB": memoWriter.Write(); break;
                }
            }
            if (tierDelta == 0) return;
            ctx.Query("configs").ForEach((_, row) =>
            {
                var cfg = row.Get(Config);
                cfg.Tier = (uint)Math.Clamp((int)cfg.Tier + tierDelta, 0, Tiers.Length - 1);
                row.Set(Config, in cfg);
            });
        });

    private static readonly SystemDefinition BuildSystem = SystemDefinition.Define(
        "stress.uianim.build",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["runtime"] = SystemParam.ResMut(RuntimeRes),
            ["state"] = SystemParam.ResMut(State),
            ["toggles"] = SystemParam.ReadMessages(ToggleMemo),
            ["configs"] = SystemParam.Query([QueryTerm.Read(Config), QueryTerm.Read(Assets)]),
            ["rigs"] = SystemParam.Query([], new QueryFilter(With: [Rig])),
            ["cameras"] = SystemParam.Query([QueryTerm.Read(CameraComponents.Camera), QueryTerm.Write(CoreComponents.Transform)]),
            ["world"] = SystemParam.World(),
            ["cmd"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var rt = ctx.Resource<RuntimeState>("runtime");
            foreach (var _ in ctx.MessagesReader("toggles").Read())
            {
                rt.MemoEnabled = !rt.MemoEnabled;
            }

            var views = ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource);
            if (views is not null)
            {
                for (var i = 0; i < views.Views.Count; i++)
                {
                    var v = views.Views[i];
                    if (v.Window == "main" && v.Path.Id == "icicle.forwardPlus")
                    {
                        var (_, _, dw, dh) = v.Viewport;
                        if (dw > 0 && dh > 0 && (dw != rt.HudWidth || dh != rt.HudHeight))
                        {
                            rt.HudWidth = dw;
                            rt.HudHeight = dh;
                            rt.HudTree?.SetViewport(dw, dh);
                        }
                        break;
                    }
                }
            }

            var rigs = ctx.Query("rigs");
            var cameras = ctx.Query("cameras");
            var cmd = ctx.Commands;

            ctx.Query("configs").ForEach((_, row) =>
            {
                var tier = ClampTier(row.Get(Config).Tier);
                var spec = Tiers[tier];
                if (rt.BuiltTier != tier)
                {
                    rt.BuiltTier = tier;
                    Array.Clear(rt.ChunkPulses);

                    rigs.ForEach((e, _) => cmd.Despawn(e));

                    var pitch = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.Atan2(spec.CameraHeight * 0.65f, spec.CameraDist));
                    cameras.ForEach((_, crow) =>
                    {
                        if (crow.GetField<int>(CameraComponents.Camera, "order") != 0) return;
                        crow.Set(CoreComponents.Transform, new TransformData(
                            new Vector3(0f, spec.CameraHeight, spec.CameraDist),
                            new Vector4(pitch.X, pitch.Y, pitch.Z, pitch.W),
                            Vector3.One));
                    });

                    var character = row.GetField<uint>(Assets, "character");
                    for (uint i = 0; i < spec.Rigs; i++)
                    {
                        var mode = i % 3u;
                        var radius = 1.35f * MathF.Sqrt(i + 0.8f);
                        var baseAngle = i * GoldenAngle;
                        var linearSpeed = mode == 0u ? 1.3f : mode == 1u ? 3.2f : 0f;
                        var angularSpeed = radius > 0.25f ? (linearSpeed / radius) * ((i & 1u) == 0u ? 1f : -1f) : 0f;
                        var scale = 0.92f + 0.16f * ((i * 0.7549f) % 1f);
                        var agent = new RigAgentComponent
                        {
                            Index = i,
                            Mode = mode,
                            Radius = radius,
                            BaseAngle = baseAngle,
                            AngularSpeed = angularSpeed,
                            Phase = (i * 0.618034f) % 1f,
                            Scale = scale,
                        };
                        var pos = new Vector3(MathF.Sin(baseAngle) * radius, 0f, MathF.Cos(baseAngle) * radius);
                        cmd.Spawn(
                            Rig.Init(in agent),
                            CoreComponents.Transform.Init(new TransformData(pos, new Vector4(0f, 0f, 0f, 1f), new Vector3(scale))),
                            SceneComponents.SceneInstance.Init(("scene", character)),
                            AnimationComponents.AnimationPlayer.Init(AnimationPlayerData.Default));
                    }
                }

                rt.FrameTick++;
                if ((rt.FrameTick & 3u) == 0u)
                {
                    rt.ChunkPulses[(int)((rt.FrameTick >> 2) % (uint)spec.Chunks)]++;
                }
                rt.HudTree?.Invalidate();

                var words = ctx.ResourceWords("state");
                words[0] = tier;
                words[1] = spec.Rigs;
                words[2] = spec.Rigs * JointsPerRig;
                words[3] = spec.UiNodes;
                words[4] = rt.MemoEnabled ? 1u : 0u;
            });
        });

    private static readonly SystemDefinition AnimateRigsSystem = SystemDefinition.Define(
        "stress.uianim.animate",
        on: CoreSchedules.Update,
        after: ["stress.uianim.build"],
        paramsMap: new()
        {
            ["rigs"] = SystemParam.ParallelQuery(
            [
                QueryTerm.Read(Rig),
                QueryTerm.Write(CoreComponents.Transform),
                QueryTerm.Write(AnimationComponents.AnimationPlayer),
            ]),
            ["configs"] = SystemParam.Query([QueryTerm.Read(Assets)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            var rigs = ctx.Query("rigs");
            ctx.Query("configs").ForEach((_, arow) =>
            {
                var walk = arow.GetField<uint>(Assets, "walk");
                var run = arow.GetField<uint>(Assets, "run");
                var dance = arow.GetField<uint>(Assets, "dance");

                rigs.ForEachChunk((chunk, from, to) =>
                {
                    if (!chunk.TryGetColumn(Rig, out var rCol) ||
                        !chunk.TryGetColumn(CoreComponents.Transform, out var tCol) ||
                        !chunk.TryGetColumn(AnimationComponents.AnimationPlayer, out var pCol))
                    {
                        return;
                    }
                    for (var i = from; i < to; i++)
                    {
                        var a = rCol.Get<RigAgentComponent>(i);
                        var angle = a.BaseAngle + elapsed * a.AngularSpeed;
                        var x = MathF.Sin(angle) * a.Radius;
                        var z = MathF.Cos(angle) * a.Radius;
                        var heading = a.Mode == 2u
                            ? angle + MathF.PI
                            : angle + (a.AngularSpeed >= 0f ? MathF.PI * 0.5f : -MathF.PI * 0.5f);
                        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, heading);
                        tCol.Set(i, new TransformData(
                            new Vector3(x, 0f, z),
                            new Vector4(q.X, q.Y, q.Z, q.W),
                            new Vector3(a.Scale)));

                        var wt = (elapsed + a.Phase * WalkDuration) % WalkDuration;
                        var rtTime = (elapsed + a.Phase * RunDuration) % RunDuration;
                        var dtTime = (elapsed + a.Phase * DanceDuration) % DanceDuration;
                        var weights = a.Mode switch
                        {
                            0u => new Vector4(1f, 0f, 0f, 0f),
                            1u => new Vector4(0f, 1f, 0f, 0f),
                            _ => new Vector4(0f, 0f, 1f, 0f),
                        };
                        var prev = pCol.Get<AnimationPlayerData>(i);
                        pCol.Set(i, prev with
                        {
                            Clip0 = walk,
                            Clip1 = run,
                            Clip2 = dance,
                            Clip3 = 0u,
                            Time = new Vector4(wt, rtTime, dtTime, 0f),
                            Speed = Vector4.Zero,
                            Weight = weights,
                        });
                    }
                });
            });
        });

    private static readonly SystemDefinition DressRigsSystem = SystemDefinition.Define(
        "stress.uianim.dress",
        on: CoreSchedules.Update,
        after: ["stress.uianim.build"],
        paramsMap: new()
        {
            ["bare"] = SystemParam.Query(
                [QueryTerm.Read(AnimationComponents.SkinnedMesh)],
                new QueryFilter(Without: [MeshRendererComponents.MaterialOverrides])),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["rigs"] = SystemParam.Query([QueryTerm.Read(Rig)]),
            ["configs"] = SystemParam.Query([QueryTerm.Read(Assets)]),
            ["cmd"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var bare = ctx.Query("bare");
            if (!bare.Any()) return;
            var parents = ctx.Query("parents");
            var rigs = ctx.Query("rigs");
            var cmd = ctx.Commands;

            ctx.Query("configs").ForEach((_, arow) =>
            {
                var from = ToUIntArray(arow.GetField(Assets, "from"));
                var skin = arow.GetField<uint>(Assets, "skin");
                var bottom = arow.GetField<uint>(Assets, "bottom");
                var hair = arow.GetField<uint>(Assets, "hair");
                var tops = ToUIntArray(arow.GetField(Assets, "tops"));

                var fromFull = new uint[]
                {
                    from.Length > 0 ? from[0] : 0u,
                    from.Length > 1 ? from[1] : 0u,
                    from.Length > 2 ? from[2] : 0u,
                    from.Length > 3 ? from[3] : 0u,
                    0u, 0u, 0u, 0u,
                };

                bare.ForEach((e, _) =>
                {
                    Entity? cur = e;
                    while (cur.HasValue && !rigs.Has(cur.Value))
                    {
                        var prow = parents.Get(cur.Value);
                        cur = prow is null ? null : prow.GetField<Entity>(CoreComponents.ChildOf, "parent");
                    }
                    if (!cur.HasValue) return;
                    var rrow = rigs.Get(cur.Value);
                    if (rrow is null) return;
                    var idx = rrow.Get(Rig).Index;
                    var top = tops.Length > 0 ? tops[idx % (uint)tops.Length] : 0u;
                    var toFull = new uint[] { skin, top, bottom, hair, 0u, 0u, 0u, 0u };
                    cmd.Insert(e, MeshRendererComponents.MaterialOverrides.Init(("from", fromFull), ("to", toFull)));
                });
            });
        });

    private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
        "stress.uianim.hud",
        on: CoreSchedules.PostUpdate,
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["runtime"] = SystemParam.Res(RuntimeRes),
            ["state"] = SystemParam.Res(State),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var rt = ctx.Resource<RuntimeState>("runtime");
            var words = ctx.ReadResourceWords("state");
            var tier = ClampTier(words[0]);
            var spec = Tiers[tier];
            var memo = words[4] != 0u ? "ON" : "OFF";
            var timing = rt.FrameMs > 0.0
                ? string.Create(CultureInfo.InvariantCulture, $" | {rt.FrameMs:F1} ms")
                : string.Empty;
            var label = string.Create(
                CultureInfo.InvariantCulture,
                $"Tier {tier} ({spec.Name}) | {spec.Rigs} rigs ({spec.Rigs * JointsPerRig:N0} joints) | {spec.UiNodes:N0} UI nodes | Memo {memo}{timing}");
            ctx.Screen.Print(label, new ScreenPrintOptions
            {
                Key = "stress.tier",
                Duration = Optional<double?>.Some(0.0),
            });
            ctx.Screen.Print("Up/Down: tier | B: toggle UI Memo", new ScreenPrintOptions
            {
                Key = "stress.keys",
                Duration = Optional<double?>.Some(0.0),
                Color = new ScreenColor(0.72f, 0.96f, 0.84f),
            });
        });

    /// <summary>Extreme GPU UI &amp; skeletal animation benchmark: up to 640 skinned 60-joint toon rigs, TSR upscaling, and 12,000 mixed-script GPU UI nodes with toggleable Memo boundaries.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "stress.uiAnimation",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 640, ["height"] = 360 }),
            RenderPlugins.Default,
            ToonPlugin.Plugin,
            UiPlugin.Plugin,
            HostInputPlugin.Instance,
        ],
        register:
        [
            Config, Assets, Rig, ToggleMemo, State, RuntimeRes,
            InputSystem, BuildSystem, AnimateRigsSystem, DressRigsSystem, HudSystem,
        ],
        startSync: static (ctx, _) =>
        {
            var w = ctx.World;
            w.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.58f, 0.85f, 0.45f],
                    [3.2f, 2.85f, 2.4f],
                    [0.34f, 0.4f, 0.54f],
                    [0.16f, 0.14f, 0.14f]));

            int hudW = 640, hudH = 360;
            var views = w.GetObjectResource<RenderViews>(RenderViews.Resource);
            if (views is not null && views.Targets.Windows.TryGetValue("main", out var mainTex))
            {
                hudW = (int)mainTex.Width;
                hudH = (int)mainTex.Height;
            }
            views?.SetUpscaling("main", new UpscalingSettings("tsr", UpscaleQuality.Quality, Sharpness: 0.25f));

            var rt = new RuntimeState
            {
                Now = () => ctx.Host.Now(),
                HudWidth = hudW,
                HudHeight = hudH,
            };
            w.InsertObjectResource(RuntimeRes, rt);

            var ui = w.GetObjectResource<UiRuntime>(UiRuntime.Resource);
            if (ui is not null)
            {
                rt.HudTree = CreateHudTree(rt);
                ui.SetWindowUi("main", rt.HudTree);
            }
        });
}
