using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render;
using Icicle.Render.Extract;
using Icicle.Render.Pools;
using Icicle.Text;
using Icicle.UI;

/// <summary>Orbits an Entity around the 3D UI panel so users see live depth occlusion + disocclusion.</summary>
[IcicleComponent("uiupscale.OrbitOccluder")]
public partial struct OrbitOccluderComponent
{
    public float Radius;
    public float Speed;
    public float Phase;
}

public static class Game
{
    private static BakedMesh MakeTexturedQuad(string materialRef, float halfW, float halfH)
    {
        var attributes = new uint[12];
        float[] uvs = [0f, 1f, 1f, 1f, 1f, 0f, 0f, 0f];
        for (var i = 0; i < 4; i++)
        {
            attributes[i * 3] = BitConverter.SingleToUInt32Bits(uvs[i * 2]);
            attributes[i * 3 + 1] = BitConverter.SingleToUInt32Bits(uvs[i * 2 + 1]);
            attributes[i * 3 + 2] = 0xffffffffu;
        }
        var normals = new float[4 * 7];
        for (var i = 0; i < 4; i++)
        {
            var b = i * 7;
            normals[b + 2] = 1f;
            normals[b + 3] = 1f;
            normals[b + 6] = 1f;
        }
        return new BakedMesh
        {
            Bounds = [-halfW, -halfH, -0.01f, halfW, halfH, 0.01f],
            Sections = [new MeshSection(0, 1)],
            BakedSections = [new BakedMeshSection(materialRef, 0, 1)],
            Clusters = [0u, 0u, 4u, 2u],
            ClusterBounds = [0f, 0f, 0f, (float)Math.Sqrt(halfW * halfW + halfH * halfH), 0f, 0f, 1f, 0.1f],
            ClusterVertices = [0u, 1u, 2u, 3u],
            ClusterTriangles = [0, 1, 2, 0, 2, 3],
            Positions =
            [
                -halfW, -halfH, 0f,
                halfW, -halfH, 0f,
                halfW, halfH, 0f,
                -halfW, halfH, 0f,
            ],
            Normals = normals,
            Attributes = attributes,
        };
    }

    private static BakedMesh MakeBoxMesh(string materialRef, float half = 0.35f)
    {
        var h = half;
        (float[] Normal, float[][] Verts)[] faces =
        [
            ([0f, 0f, 1f], [[-h, -h, h], [h, -h, h], [h, h, h], [-h, h, h]]),
            ([0f, 0f, -1f], [[h, -h, -h], [-h, -h, -h], [-h, h, -h], [h, h, -h]]),
            ([1f, 0f, 0f], [[h, -h, h], [h, -h, -h], [h, h, -h], [h, h, h]]),
            ([-1f, 0f, 0f], [[-h, -h, -h], [-h, -h, h], [-h, h, h], [-h, h, -h]]),
            ([0f, 1f, 0f], [[-h, h, h], [h, h, h], [h, h, -h], [-h, h, -h]]),
            ([0f, -1f, 0f], [[-h, -h, -h], [h, -h, -h], [h, -h, h], [-h, -h, h]]),
        ];
        var positions = new float[24 * 3];
        var normals = new float[24 * 7];
        var vertices = new uint[24];
        var triangles = new byte[36];
        var pOff = 0;
        var nOff = 0;
        var tOff = 0;
        for (var f = 0; f < faces.Length; f++)
        {
            var (n, verts) = faces[f];
            var baseV = f * 4;
            for (var i = 0; i < 4; i++)
            {
                var p = verts[i];
                positions[pOff++] = p[0];
                positions[pOff++] = p[1];
                positions[pOff++] = p[2];
                normals[nOff++] = n[0];
                normals[nOff++] = n[1];
                normals[nOff++] = n[2];
                normals[nOff++] = 1f;
                normals[nOff++] = 0f;
                normals[nOff++] = 0f;
                normals[nOff++] = 1f;
                vertices[baseV + i] = (uint)(baseV + i);
            }
            triangles[tOff++] = (byte)baseV;
            triangles[tOff++] = (byte)(baseV + 1);
            triangles[tOff++] = (byte)(baseV + 2);
            triangles[tOff++] = (byte)baseV;
            triangles[tOff++] = (byte)(baseV + 2);
            triangles[tOff++] = (byte)(baseV + 3);
        }
        return new BakedMesh
        {
            Bounds = [-h, -h, -h, h, h, h],
            Sections = [new MeshSection(0, 1)],
            BakedSections = [new BakedMeshSection(materialRef, 0, 1)],
            Clusters = [0u, 0u, 24u, 12u],
            ClusterBounds = [0f, 0f, 0f, h * 2f, 0f, 0f, 1f, -1f],
            ClusterVertices = vertices,
            ClusterTriangles = triangles,
            Positions = positions,
            Normals = normals,
            Attributes = new uint[24 * 3],
        };
    }

    private static byte[] TomlBytes(JsonObject doc) => Encoding.UTF8.GetBytes(TomlCodec.Emit(doc));

    /// <summary>Orbits an Entity around the 3D UI panel so users see live depth occlusion + disocclusion.</summary>
    public static ComponentDefinition<OrbitOccluderComponent> OrbitOccluder => OrbitOccluderComponent.Definition;

    private sealed class DemoState
    {
        public string Backend = "wgsl-fsr";
        public UpscaleQuality Quality = UpscaleQuality.Quality;
        public string? ErrorText;
        public string StatusText = "HUD: Native | Upscale: wgsl-fsr (quality)";
        public int WorldClicks;
        public int HudWidth;
        public int HudHeight;
        public UiTree? HudTree;
        public UiTree? WorldTree;
    }

    private static readonly ObjectResourceDefinition<DemoState> DemoStateResource =
        ResourceDefinition.DefineObject<DemoState>("uiupscale.demoState", state: false);

    private static readonly UiColor ActiveBg = new(0.16, 0.48, 0.88, 0.96);
    private static readonly UiColor IdleBg = new(0.14, 0.17, 0.24, 0.9);
    private static readonly UiColor ErrorBg = new(0.68, 0.14, 0.18, 0.96);
    private static readonly UiColor WorldIdleBg = new(0.22, 0.55, 0.92, 1.0);
    private static readonly UiColor WorldHoverBg = new(0.32, 0.68, 1.0, 1.0);
    private static readonly UiColor WorldActiveBg = new(0.12, 0.78, 0.52, 1.0);
    private static readonly UiColor BtnTextColor = new(0.96, 0.98, 1.0, 1.0);

    private static readonly (string Id, string Label)[] BackendChoices =
    [
        ("none", "OFF"),
        ("auto", "AUTO"),
        ("wgsl-fsr", "FSR2"),
        ("wgsl-fsr1", "FSR1"),
        ("fsr3", "FSR3"),
        ("xess", "XeSS"),
        ("dlss", "DLSS"),
    ];

    private static readonly (UpscaleQuality Id, string Wire, string Label)[] QualityChoices =
    [
        (UpscaleQuality.Quality, "quality", "Q 1.5x"),
        (UpscaleQuality.Balanced, "balanced", "B 1.7x"),
        (UpscaleQuality.Performance, "performance", "P 2.0x"),
    ];

    private static string QualityWireName(UpscaleQuality quality) => quality switch
    {
        UpscaleQuality.NativeAA => "nativeAA",
        UpscaleQuality.UltraQuality => "ultraQuality",
        UpscaleQuality.Quality => "quality",
        UpscaleQuality.Balanced => "balanced",
        UpscaleQuality.Performance => "performance",
        UpscaleQuality.UltraPerformance => "ultraPerformance",
        _ => "quality",
    };

    private static PluginDefinition CreateAssetsPlugin() => new(
        "uiupscale.assets",
        register:
        [
            new MemoryAssetSource(
                "uiupscale.files",
                new Dictionary<string, byte[]>(StringComparer.Ordinal)
                {
                    ["world-panel.mesh"] = BakedMeshCodec.Encode(
                        MakeTexturedQuad("icicle.material:world-panel.material", 1.35f, 0.85f)),
                    ["world-panel.material"] = TomlBytes(new JsonObject
                    {
                        ["shadingModel"] = "icicle.unlit@1",
                        ["params"] = new JsonObject
                        {
                            ["baseColorFactor"] = new JsonArray(1, 1, 1, 1),
                            ["baseColorTexture"] = "icicle.image:0",
                        },
                    }),
                    ["occluder.mesh"] = BakedMeshCodec.Encode(
                        MakeBoxMesh("icicle.material:occluder.material", 0.32f)),
                    ["occluder.material"] = TomlBytes(new JsonObject
                    {
                        ["shadingModel"] = "icicle.pbr@1",
                        ["params"] = new JsonObject
                        {
                            ["emissiveFactor"] = new JsonArray(0.92, 0.36, 0.16),
                        },
                    }),
                    ["floor.mesh"] = BakedMeshCodec.Encode(
                        MakeTexturedQuad("icicle.material:floor.material", 5.5f, 5.5f)),
                    ["floor.material"] = TomlBytes(new JsonObject
                    {
                        ["shadingModel"] = "icicle.pbr@1",
                        ["params"] = new JsonObject
                        {
                            ["emissiveFactor"] = new JsonArray(0.06, 0.08, 0.12),
                        },
                    }),
                }),
        ]);

    private static UiTree BuildHudTree(
        DemoState demo,
        Action<string> onSelectBackend,
        Action<UpscaleQuality> onSelectQuality)
    {
        UiNode Build(IUiBuildContext _)
        {
            var width = demo.HudWidth;
            var controls = new List<UiNode>(BackendChoices.Length + QualityChoices.Length);
            foreach (var item in BackendChoices)
            {
                var id = item.Id;
                controls.Add(new UiNode
                {
                    Key = $"btn-backend-{id}",
                    Role = UiRole.Button,
                    Text = new UiText(item.Label, new TextStyle("ui", 13.0, 18.0)),
                    Style = new UiStyle
                    {
                        Width = DimensionValue.Px(58),
                        Height = DimensionValue.Px(28),
                        Radius = Radii.All(6),
                        Background = id == demo.Backend ? ActiveBg : IdleBg,
                        Color = BtnTextColor,
                    },
                    OnClick = _ => onSelectBackend(id),
                });
            }
            foreach (var item in QualityChoices)
            {
                var q = item.Id;
                controls.Add(new UiNode
                {
                    Key = $"btn-quality-{item.Wire}",
                    Role = UiRole.Button,
                    Text = new UiText(item.Label, new TextStyle("ui", 13.0, 18.0)),
                    Style = new UiStyle
                    {
                        Width = DimensionValue.Px(64),
                        Height = DimensionValue.Px(28),
                        Radius = Radii.All(6),
                        Background = q == demo.Quality ? ActiveBg : IdleBg,
                        Color = BtnTextColor,
                    },
                    OnClick = _ => onSelectQuality(q),
                });
            }

            var errorNode = new UiNode
            {
                Key = "hud-error",
                Role = UiRole.Button,
                Visible = demo.ErrorText is not null,
                Text = new UiText(demo.ErrorText ?? string.Empty, new TextStyle("ui", 13.0, 18.0)),
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = DimensionValue.Px(12),
                    Top = DimensionValue.Px(86),
                    Width = DimensionValue.Px(Math.Max(240, width - 24)),
                    Height = DimensionValue.Px(30),
                    Radius = Radii.All(6),
                    Background = ErrorBg,
                    Color = new UiColor(1.0, 0.95, 0.95, 1.0),
                },
                OnClick = _ =>
                {
                    demo.ErrorText = null;
                    demo.HudTree?.Invalidate();
                },
            };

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
                        Key = "hud-topbar",
                        Style = new UiStyle
                        {
                            Position = PositionMode.Absolute,
                            Left = DimensionValue.Px(12),
                            Top = DimensionValue.Px(10),
                            Width = DimensionValue.Px(Math.Max(240, width - 24)),
                            Height = DimensionValue.Px(68),
                            Radius = Radii.All(8),
                            Background = new UiColor(0.06, 0.08, 0.13, 0.86),
                            Border = new UiBorder(1.0, new UiColor(0.22, 0.3, 0.44, 0.9)),
                            Padding = Edges.All(8),
                            Gap = Gap.All(6),
                            FlexDirection = FlexDirection.Column,
                        },
                        Children =
                        [
                            new UiNode
                            {
                                Key = "hud-title-row",
                                Style = new UiStyle
                                {
                                    FlexDirection = FlexDirection.Row,
                                    JustifyContent = JustifyContent.SpaceBetween,
                                    AlignItems = AlignItems.Center,
                                },
                                Children =
                                [
                                    new UiNode
                                    {
                                        Key = "hud-title",
                                        Text = new UiText("ICICLE GPU UI 超分演示", new TextStyle("ui", 15.0, 21.0)),
                                        Style = new UiStyle { Color = UiColor.White },
                                    },
                                    new UiNode
                                    {
                                        Key = "hud-status",
                                        Text = new UiText(demo.StatusText, new TextStyle("ui", 13.0, 18.0)),
                                        Style = new UiStyle { Color = new UiColor(0.76, 0.86, 0.98, 1.0) },
                                    },
                                ],
                            },
                            new UiNode
                            {
                                Key = "hud-controls-row",
                                Style = new UiStyle
                                {
                                    FlexDirection = FlexDirection.Row,
                                    Gap = Gap.All(6),
                                    AlignItems = AlignItems.Center,
                                },
                                Children = controls,
                            },
                        ],
                    },
                    errorNode,
                ],
            };
        }

        return new UiTree(Build, demo.HudWidth, demo.HudHeight);
    }

    private static UiTree BuildWorldUiTree(DemoState demo)
    {
        UiNode Build(IUiBuildContext _) => new()
        {
            Key = "world-root",
            Style = new UiStyle
            {
                Width = DimensionValue.Percent(100),
                Height = DimensionValue.Percent(100),
                Background = new UiColor(0.08, 0.11, 0.18, 0.96),
                Border = new UiBorder(4.0, new UiColor(0.25, 0.6, 0.95, 1.0)),
                Radius = Radii.All(16),
                Padding = Edges.All(28),
                Gap = Gap.All(20),
                FlexDirection = FlexDirection.Column,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
            },
            Children =
            [
                new UiNode
                {
                    Key = "world-heading",
                    Text = new UiText("世界空间 3D UI 面板", new TextStyle("ui", 24.0, 33.0)),
                    Style = new UiStyle { Color = new UiColor(0.55, 0.85, 1.0, 1.0) },
                },
                new UiNode
                {
                    Key = "world-counter",
                    Text = new UiText($"3D PANEL CLICKS: {demo.WorldClicks}", new TextStyle("ui", 22.0, 30.0)),
                    Style = new UiStyle { Color = new UiColor(0.95, 0.98, 1.0, 1.0) },
                },
                new UiNode
                {
                    Key = "world-pulse-btn",
                    Role = UiRole.Button,
                    Text = new UiText("点击 3D 按钮 +1", new TextStyle("ui", 20.0, 27.0)),
                    Style = new UiStyle
                    {
                        Width = DimensionValue.Px(280),
                        Height = DimensionValue.Px(76),
                        Radius = Radii.All(12),
                        Background = demo.WorldClicks % 2 == 1 ? WorldActiveBg : WorldIdleBg,
                        Color = UiColor.White,
                    },
                    Variants = new UiVariants
                    {
                        Hover = new UiPaintStyle { Background = WorldHoverBg },
                    },
                    OnClick = _ =>
                    {
                        demo.WorldClicks += 1;
                        demo.WorldTree?.Invalidate();
                    },
                },
            ],
        };

        return new UiTree(Build, 512.0, 320.0);
    }

    private static readonly SystemDefinition OrbitAndSyncSystem = SystemDefinition.Define(
        "uiupscale.orbitAndSync",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.Query([QueryTerm.Read(OrbitOccluder), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["w"] = SystemParam.World(),
        },
        run: static ctx =>
        {
            var elapsed = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(OrbitOccluder, out var occCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                var occluders = occCol.AsSpan<OrbitOccluderComponent>();
                for (var i = from; i < to; i++)
                {
                    var occ = occluders[i];
                    var a = elapsed * occ.Speed + occ.Phase;
                    var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)(a * 1.2));
                    var tx = txCol.Get<TransformData>(i);
                    txCol.Set(i, tx with
                    {
                        Translation = new Vector3((float)(Math.Cos(a) * occ.Radius), 0.05f, (float)(Math.Sin(a) * occ.Radius)),
                        Rotation = new Vector4(q.X, q.Y, q.Z, q.W),
                    });
                }
            });

            var w = ctx.World;
            var demo = w.GetObjectResource(DemoStateResource);
            if (demo is null) return;
            var views = w.GetObjectResource<RenderViews>(RenderViews.Resource);
            if (views is null) return;

            CameraView? main3d = null;
            for (var i = 0; i < views.Views.Count; i++)
            {
                var v = views.Views[i];
                if (v.Window == "main" && v.Path.Id == "icicle.forwardPlus")
                {
                    main3d = v;
                    break;
                }
            }
            if (main3d is null) return;

            var (_, _, dw, dh) = main3d.Viewport;
            if (dw > 0 && dh > 0 && (dw != demo.HudWidth || dh != demo.HudHeight))
            {
                demo.HudWidth = dw;
                demo.HudHeight = dh;
                demo.HudTree?.SetViewport(dw, dh);
                demo.HudTree?.Invalidate();
            }

            var up = main3d.Upscaling;
            var rs = main3d.RenderSize;
            var status = up is not null
                ? $"Upscale: {up.Backend.ToWireName()} ({QualityWireName(up.Quality)} {rs?.Width}x{rs?.Height} -> {dw}x{dh})"
                : $"Upscale: OFF (Native {dw}x{dh})";
            if (!string.Equals(status, demo.StatusText, StringComparison.Ordinal))
            {
                demo.StatusText = status;
                demo.HudTree?.Invalidate();
            }
        });

    /// <summary>Native-resolution 2D HUD + 3D world-space UI panel over upscaled 3D scene.</summary>
    public static IPlugin CreatePlugin()
    {
        var assetsPlugin = CreateAssetsPlugin();
        return new PluginDefinition(
            "uiupscale",
            requires:
            [
                PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 1280, ["height"] = 720 }),
                RenderPlugins.Default,
                UiPlugin.Plugin,
                assetsPlugin,
            ],
            register: [DemoStateResource, OrbitOccluder, OrbitAndSyncSystem],
            startSync: static (ctx, _) =>
            {
                var w = ctx.World;
                var views = w.GetObjectResource<RenderViews>(RenderViews.Resource);
                int hudW = 1280, hudH = 720;
                if (views is not null && views.Targets.Windows.TryGetValue("main", out var mainTex))
                {
                    hudW = (int)mainTex.Width;
                    hudH = (int)mainTex.Height;
                }
                var demo = new DemoState { HudWidth = hudW, HudHeight = hudH };
                w.InsertObjectResource(DemoStateResource, demo);

                var assets = w.GetObjectResource<AssetStore>(CoreResources.Assets);
                if (assets is null) return;
                var panelMesh = assets.Load("icicle.mesh:world-panel.mesh");
                var occluderMesh = assets.Load("icicle.mesh:occluder.mesh");
                var floorMesh = assets.Load("icicle.mesh:floor.mesh");

                // 1. Offscreen 3D world-space UI camera rendering into icicle.image:0.
                w.Spawn([.. UiPlugin.UiWorldCamera(0, 512, 320), CoreComponents.Transform.Init(TransformData.Identity)]);
                // 2. Main 3D camera looking at the world-space UI panel and orbiting occluder.
                var cam3d = CameraComponents.Camera3d(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["clearColor"] = new float[] { 0.03f, 0.05f, 0.09f, 1f },
                });
                w.Spawn(
                [
                    .. cam3d,
                    CoreComponents.Transform.Init(new TransformData(
                        new Vector3(0f, 0.35f, 3.8f),
                        new Vector4(-0.04f, 0f, 0f, (float)Math.Sqrt(1.0 - 0.04 * 0.04)),
                        Vector3.One)),
                ]);
                // 3. Floor plane and 3D world-space UI panel.
                var halfSin = (float)(1.0 / Math.Sqrt(2.0));
                w.Spawn(
                    MeshRendererComponents.MeshRenderer.Init(("mesh", floorMesh)),
                    CoreComponents.Transform.Init(new TransformData(
                        new Vector3(0f, -1.1f, 0f),
                        new Vector4(-halfSin, 0f, 0f, halfSin),
                        Vector3.One)));
                var panelEntity = w.Spawn(
                    MeshRendererComponents.MeshRenderer.Init(("mesh", panelMesh)),
                    CoreComponents.Transform.Init(TransformData.Identity));
                // 4. Orbiting foreground 3D box passing in front of and behind the 3D UI panel.
                w.Spawn(
                    MeshRendererComponents.MeshRenderer.Init(("mesh", occluderMesh)),
                    CoreComponents.Transform.Init(TransformData.Identity with { Translation = new Vector3(1.5f, 0.05f, 0.8f) }),
                    OrbitOccluder.Init(new OrbitOccluderComponent { Radius = 1.55f, Speed = 0.75f, Phase = 0.45f }));
                // 5. Native-resolution 2D HUD overlay camera.
                w.Spawn([.. UiPlugin.UiHudCamera(), CoreComponents.Transform.Init(TransformData.Identity)]);

                void ApplyUpscaling(string backend, UpscaleQuality quality)
                {
                    var rv = w.GetObjectResource<RenderViews>(RenderViews.Resource);
                    if (rv is null) return;
                    try
                    {
                        if (backend == "none")
                        {
                            rv.SetUpscaling("main", null);
                        }
                        else
                        {
                            rv.SetUpscaling("main", new UpscalingSettings(backend, quality, Sharpness: 0.3f));
                        }
                        demo.Backend = backend;
                        demo.Quality = quality;
                        demo.ErrorText = null;
                    }
                    catch (Exception ex)
                    {
                        // Never fall back silently: keep previous active backend and show an in-engine error banner.
                        demo.ErrorText = ex.Message;
                    }
                    demo.HudTree?.Invalidate();
                }

                var ui = w.GetObjectResource<UiRuntime>(UiRuntime.Resource);
                if (ui is not null)
                {
                    demo.HudTree = BuildHudTree(
                        demo,
                        b => ApplyUpscaling(b, demo.Quality),
                        q => ApplyUpscaling(demo.Backend, q));
                    demo.WorldTree = BuildWorldUiTree(demo);
                    ui.SetWindowUi("main", demo.HudTree);
                    ui.SetImageUi(0, demo.WorldTree);
                    ui.RegisterWorldSurface("ui-upscale-panel", new WorldUiSurfaceOptions
                    {
                        Image = 0,
                        Entity = panelEntity,
                        Width = 2.7,
                        Height = 1.7,
                    });
                }

                // Enable wgsl-fsr Quality by default so native HUD vs upscaled 3D contrast is visible immediately.
                ApplyUpscaling("wgsl-fsr", UpscaleQuality.Quality);
            });
    }
}
