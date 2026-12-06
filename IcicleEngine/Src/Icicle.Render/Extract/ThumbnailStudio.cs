using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Sprites;

namespace Icicle.Render.Extract;

/// <summary>
/// Isolated offscreen 3D (<see cref="ForwardPlusRenderer"/>) and 2D (<see cref="Path2dRenderer"/>) thumbnail studios
/// sharing <see cref="AssetResidency"/> GPU storage to render <c>icicle.mesh</c>, <c>icicle.material</c>, and
/// <c>icicle.scene</c> thumbnails without touching the live World.
/// </summary>
public static class ThumbnailStudio
{
    public const string PendingErrorCode = "icicle.thumbnail_pending";

    private sealed class Studio3d
    {
        public required RenderGraph Graph { get; init; }
        public required RenderViews Views { get; init; }
        public required InstancePool Instances { get; init; }
        public required RenderPath Path { get; init; }
        public required Func<uint, int?> SlotOf { get; init; }
        public GeometryMesh? Sphere { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private sealed class Studio2d
    {
        public required RenderGraph Graph { get; init; }
        public required RenderViews Views { get; init; }
        public required SpritePool Pool { get; init; }
        public required RenderPath Path { get; init; }
        public required Func<uint, int?> SlotOf { get; init; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private sealed record MeshDrawItem(GeometryMesh Mesh, uint[] Slots, float[] World);
    private sealed record Shot(IReadOnlyList<MeshDrawItem> Draws, float[] Center, float Radius, float[] Box, bool Round = false);
    private sealed record SpriteDrawItem(SpriteData Sprite, float[] World, SortKeyValue Key);

    private static readonly ConditionalWeakTable<AssetResidency, Studio3d> Studios3d = new();
    private static readonly ConditionalWeakTable<AssetResidency, Studio2d> Studios2d = new();

    private const float FovY = MathF.PI / 6f;
    private static readonly float[] Identity = [1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f];
    private static readonly Vector3 CamZ = Vector3.Normalize(new Vector3(0.45f, 0.4f, 0.8f));
    private static readonly Vector3 CamX = Vector3.Normalize(new Vector3(CamZ.Z, 0f, -CamZ.X));
    private static readonly Vector3 CamY = Vector3.Cross(CamZ, CamX);

    private static float[] LookingAtOrigin(float dist) =>
    [
        CamX.X, CamY.X, CamZ.X, CamZ.X * dist,
        CamX.Y, CamY.Y, CamZ.Y, CamZ.Y * dist,
        CamX.Z, CamY.Z, CamZ.Z, CamZ.Z * dist,
    ];

    private static float DistanceToFit(float[] aabb)
    {
        var t = 0.95f * MathF.Tan(FovY * 0.5f);
        var dist = 0f;
        for (var c = 0; c < 8; c++)
        {
            var p = new Vector3(
                aabb[(c & 1) != 0 ? 3 : 0],
                aabb[(c & 2) != 0 ? 4 : 1],
                aabb[(c & 4) != 0 ? 5 : 2]);
            var reach = MathF.Max(MathF.Abs(Vector3.Dot(p, CamX)), MathF.Abs(Vector3.Dot(p, CamY)));
            dist = MathF.Max(dist, Vector3.Dot(p, CamZ) + reach / t);
        }
        return dist;
    }

    private static ThumbnailDrawResult EmptyResult(int size) => new(new RgbaImage(size, size, new byte[4 * size * size]), null, size, size);

    private static (Renderer Renderer, AssetResidency Residency) RequireLive(App app)
    {
        var renderer = Renderer.RenderingOf(app);
        var residency = app.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "The App renders nothing: its Host has no GPU.");
        return (renderer, residency);
    }

    // Inspection calls can run off the stepping thread; writes to the shared residency and pools must not overlap a Step.
    private static T BetweenSteps<T>(App app, Func<T> write)
    {
        T result = default!;
        app.BetweenSteps(() => result = write());
        return result;
    }

    private static Studio3d GetStudio3d(App app, Renderer renderer, AssetResidency residency) =>
        BetweenSteps(app, () => Studios3d.GetValue(residency, _ =>
        {
            var session = renderer.Session;
            var instances = new InstancePool(session);
            var views = new RenderViews();
            var models = app.Registry.GetEntries(ShadingModelDefinition.RegistryKind).Select(static e => e.Value).ToArray();
            var fp = new ForwardPlusRenderer(new OpaqueGeometryOptions
            {
                Session = session,
                Models = models,
                Geometry = residency.Geometry,
                Instances = instances,
                Textures = renderer.Textures,
                Pages = renderer.Pages,
                Views = views,
                Frame = new StaticFrameInputs { Lighting = Lighting.Default },
                ShadowMapSize = 512,
                ShadowDistance = 8f,
            });
            var features = new List<IRenderFeature>(fp.Features) { CompositeFeature.Create(session) };
            var graph = new RenderGraph(session, new RenderGraphOptions { Features = features });
            var featureIds = features.Select(static f => f.Id).ToArray();
            return new Studio3d
            {
                Graph = graph,
                Views = views,
                Instances = instances,
                Path = fp.Path with { Id = "icicle.thumbnail", Features = featureIds },
                SlotOf = residency.AddMaterialTable(fp.Materials),
            };
        }));

    private static Studio2d GetStudio2d(App app, Renderer renderer, AssetResidency residency) =>
        BetweenSteps(app, () => Studios2d.GetValue(residency, _ =>
        {
            var session = renderer.Session;
            var pool = new SpritePool();
            var views = new RenderViews();
            var models = app.Registry.GetEntries(ShadingModelDefinition.RegistryKind).Select(static e => e.Value).ToArray();
            var flat = new Path2dRenderer(new Path2dOptions
            {
                Session = session,
                Pool = pool,
                Views = views,
                Pages = renderer.Pages,
                Textures = renderer.Textures,
                Models = models,
            });
            var slotOf = residency.AddMaterialTable(flat.Materials);
            pool.TextureHandle = tex => residency.TextureHandleOf(tex);
            pool.ImageHandle = static _ => 0u;
            pool.MaterialSlot = mat => mat == 0u ? 0u : (slotOf(mat) is int s ? (uint)s : 0xFFFF_FFFFu);
            var features = new List<IRenderFeature>(flat.Features) { CompositeFeature.Create(session) };
            return new Studio2d
            {
                Graph = new RenderGraph(session, new RenderGraphOptions { Features = features }),
                Views = views,
                Pool = pool,
                Path = new RenderPath("icicle.thumbnail2d", ["icicle.sprite.cull", "icicle.transparent2d", "icicle.tonemap"]),
                SlotOf = slotOf,
            };
        }));

    private static async Task<ThumbnailDrawResult> ShootAsync(
        App app,
        RenderGraph graph,
        RenderViews views,
        RenderPath path,
        int size,
        float[] projection,
        float[] transform,
        bool readBack)
    {
        var session = Renderer.RenderingOf(app).Session;
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "thumbnail",
            Size = new GpuExtent3D((uint)size, (uint)size, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding | GpuTextureUsage.CopySrc,
        });
        var cv = new CameraView
        {
            Id = "thumbnail",
            Camera = Entity.None,
            Window = null,
            Path = path,
            Target = target,
            Order = 0,
            Viewport = (0, 0, size, size),
            ClearColor = [0f, 0f, 0f, 0f],
            Layers = 1u,
            Projection = projection,
            Transform = transform,
        };
        views.SetDirectViews([cv]);
        var rv = cv.ToRenderView(new GpuColor(0, 0, 0, 0));
        try
        {
            // Inspection calls can run off the stepping thread, and the draw shares Texture Pages and pools with Steps.
            await CaptureService.RenderSettledAsync(session, () => app.BetweenSteps(() => graph.Render([rv]))).ConfigureAwait(false);
            if (!readBack)
                return new ThumbnailDrawResult(null, target, size, size);
            var raw = await session.ReadTextureAsync(target).ConfigureAwait(false);
            return new ThumbnailDrawResult(new RgbaImage(size, size, PngEncoder.StraightAlpha(raw)), target, size, size);
        }
        catch
        {
            Thumbnailers.DisposeTexture(target);
            throw;
        }
    }

    private static async Task<ThumbnailDrawResult> Render3dAsync(Studio3d studio, App app, Shot shot, int size, bool readBack)
    {
        if (shot.Draws.Count == 0) return EmptyResult(size);
        var s = shot.Radius > 0f ? 1f / shot.Radius : 1f;
        var fitted = new float[6];
        for (var i = 0; i < 6; i++) fitted[i] = (shot.Box[i] - shot.Center[i % 3]) * s;

        var totalSlots = 0;
        foreach (var d in shot.Draws) totalSlots += d.Mesh.Sections.Count;
        var slot = studio.Instances.Allocate(1ul, totalSlots);
        foreach (var draw in shot.Draws)
        {
            var placed = new float[12];
            for (var i = 0; i < 12; i++)
                placed[i] = (i & 3) == 3 ? (draw.World[i] - shot.Center[i >> 2]) * s : draw.World[i] * s;
            for (var i = 0; i < draw.Mesh.Sections.Count; i++)
            {
                var sec = draw.Mesh.Sections[i];
                studio.Instances.Write(slot++, new InstanceRecord
                {
                    World = placed,
                    Bounds = draw.Mesh.Bounds,
                    FirstCluster = (uint)sec.FirstCluster,
                    ClusterCount = (uint)sec.ClusterCount,
                    Material = draw.Slots[i],
                    Flags = 0u,
                    DeformVertexBase = (uint)draw.Mesh.VertexBase,
                    StaticVertexBase = (uint)draw.Mesh.StaticVertexBase,
                    InstanceData = 0u,
                });
            }
        }

        var proj = new ProjectionData { Kind = "perspective", FovY = FovY, Near = 0.1f, Far = 10f };
        var dist = shot.Round ? fitted[3] / MathF.Sin(FovY * 0.5f) / 0.95f : DistanceToFit(fitted);
        try
        {
            return await ShootAsync(
                app,
                studio.Graph,
                studio.Views,
                studio.Path,
                size,
                CameraComponents.ProjectionMatrix(proj, size, size),
                LookingAtOrigin(dist),
                readBack).ConfigureAwait(false);
        }
        finally
        {
            studio.Instances.Free(1ul);
        }
    }

    private static async Task<ThumbnailDrawResult> Render2dAsync(Studio2d studio, App app, IReadOnlyList<SpriteDrawItem> draws, int size, float fill, bool readBack)
    {
        if (draws.Count == 0) return EmptyResult(size);
        var pool = studio.Pool;
        float[] min = [float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity];
        float[] max = [float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity];
        var count = 0;
        try
        {
            foreach (var d in draws)
            {
                var (w, h) = SpritePool.ResolveSpriteSize(d.Sprite.Size[0], d.Sprite.Size[1], d.Sprite.Texture, d.Sprite.Rect, pool.TextureSize);
                if (w == 0f || h == 0f) continue;
                pool.Write(new Entity((ulong)(++count)), d.Sprite, d.World, d.Key);
                for (var c = 0; c < 4; c++)
                {
                    var lx = ((c & 1) - d.Sprite.Anchor[0]) * w;
                    var ly = ((c >> 1) - d.Sprite.Anchor[1]) * h;
                    for (var r = 0; r < 3; r++)
                    {
                        var v = d.World[4 * r] * lx + d.World[4 * r + 1] * ly + d.World[4 * r + 3];
                        if (v < min[r]) min[r] = v;
                        if (v > max[r]) max[r] = v;
                    }
                }
            }
            if (count == 0) return EmptyResult(size);
            pool.Sort();
            var width = max[0] - min[0];
            var height = max[1] - min[1];
            var depth = max[2] - min[2];
            var cx = (min[0] + max[0]) * 0.5f;
            var cy = (min[1] + max[1]) * 0.5f;
            var cz = (min[2] + max[2]) * 0.5f;
            var span = MathF.Max(width, height);
            var proj = new ProjectionData
            {
                Kind = "orthographic",
                Near = -depth * 0.5f - 1f,
                Far = depth * 0.5f + 1f,
                Scaling = "fixedHeight",
                Height = span > 0f ? span / fill : 1f,
            };
            return await ShootAsync(
                app,
                studio.Graph,
                studio.Views,
                studio.Path,
                size,
                CameraComponents.ProjectionMatrix(proj, size, size),
                [1f, 0f, 0f, cx, 0f, 1f, 0f, cy, 0f, 0f, 1f, cz],
                readBack).ConfigureAwait(false);
        }
        finally
        {
            for (var i = count; i > 0; i--) pool.Free(new Entity((ulong)i));
        }
    }

    private static string RefOf(App app, uint asset) => app.Assets.GetInfo(asset)?.Ref ?? $"#{asset}";

    private static IcicleError NotResident(string assetRef) =>
        new(
            IcicleErrorCodes.BadState,
            $"Asset \"{assetRef}\" is not resident on the GPU, or a Material it draws with is not.",
            hint: "render.thumbnail draws Assets the render side holds; the log says why one has no room.");

    private static IcicleError Unready(App app, uint owner, IEnumerable<uint> missing)
    {
        var infos = missing.Distinct().Select(h => app.Assets.GetInfo(h)).ToArray();
        if (infos.Length == 0 || infos.Any(static i => i is null || i.State != AssetState.Loading))
            return NotResident(RefOf(app, owner));

        var waiting = new JsonArray();
        foreach (var i in infos)
        {
            waiting.Add((JsonNode?)new JsonObject
            {
                ["ref"] = i!.Ref,
                ["generation"] = i.Generation,
            });
        }
        return new IcicleError(
            PendingErrorCode,
            $"Assets \"{RefOf(app, owner)}\" draws with have requests yet to take effect.",
            data: new JsonObject { ["details"] = new JsonObject { ["waitingFor"] = waiting } },
            hint: "Retry when asset.changes reports these generations or later ones.");
    }

    private static uint[] ResolveMaterialSlots(App app, uint owner, uint[] materials, Func<uint, int?> slotOf, MaterialOverridePairs? overrides = null)
    {
        var absent = new List<uint>();
        var result = new uint[materials.Length];
        for (var i = 0; i < materials.Length; i++)
        {
            var mh = materials[i];
            if (overrides is { } ov)
            {
                for (var k = 0; k < ov.From.Length; k++)
                {
                    if (ov.From[k] != 0u && ov.From[k] == mh && ov.To[k] != 0u)
                    {
                        mh = ov.To[k];
                        break;
                    }
                }
            }
            if (mh == 0u)
            {
                result[i] = 0u;
                continue;
            }
            var slot = slotOf(mh);
            if (slot is int s) result[i] = (uint)s;
            else absent.Add(mh);
        }
        if (absent.Count > 0) throw Unready(app, owner, absent);
        return result;
    }

    private static Shot Alone(GeometryMesh mesh, uint[] slots, bool round = false) =>
        new(
            [new MeshDrawItem(mesh, slots, Identity)],
            [mesh.Bounds[0], mesh.Bounds[1], mesh.Bounds[2]],
            mesh.Bounds[3],
            mesh.Aabb,
            round);

    public static ThumbnailerEntry MeshThumbnailer { get; } = new(
        "icicle.mesh",
        static async (app, asset, size, readBack) =>
        {
            var (renderer, residency) = RequireLive(app);
            var studio = GetStudio3d(app, renderer, residency);
            await studio.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var resident = residency.MeshOf(asset) ?? throw NotResident(RefOf(app, asset));
                var slots = ResolveMaterialSlots(app, asset, resident.Materials, studio.SlotOf);
                return await Render3dAsync(studio, app, Alone(resident.Mesh, slots), size, readBack).ConfigureAwait(false);
            }
            finally
            {
                studio.Gate.Release();
            }
        });

    public static ThumbnailerEntry MaterialThumbnailer { get; } = new(
        "icicle.material",
        static async (app, asset, size, readBack) =>
        {
            var (renderer, residency) = RequireLive(app);
            if (renderer.Paths.ContainsKey(ForwardPlusRenderer.PathId))
            {
                var studio = GetStudio3d(app, renderer, residency);
                if (studio.SlotOf(asset) is not null)
                {
                    await studio.Gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        var slot = studio.SlotOf(asset) ?? throw NotResident(RefOf(app, asset));
                        studio.Sphere ??= BetweenSteps(app, () => residency.Geometry.Add(Primitives.CreateSphere(1f, 32, 16)));
                        return await Render3dAsync(studio, app, Alone(studio.Sphere, [(uint)slot], round: true), size, readBack).ConfigureAwait(false);
                    }
                    finally
                    {
                        studio.Gate.Release();
                    }
                }
            }

            var flat = GetStudio2d(app, renderer, residency);
            await flat.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _ = flat.SlotOf(asset) ?? throw NotResident(RefOf(app, asset));
                var draw = new SpriteDrawItem(
                    new SpriteData { Size = [1f, 1f], Material = asset },
                    Identity,
                    SortKeyPacker.Pack(0, 0, 0f));
                return await Render2dAsync(flat, app, [draw], size, 1f, readBack).ConfigureAwait(false);
            }
            finally
            {
                flat.Gate.Release();
            }
        });

    private static float[] ReadFloats(JsonNode? node, float[] fallback)
    {
        if (node is not JsonArray arr || arr.Count < fallback.Length) return (float[])fallback.Clone();
        var res = new float[fallback.Length];
        for (var i = 0; i < fallback.Length; i++)
            res[i] = RenderJson.TryGetDouble(arr[i], out var d) ? (float)d : fallback[i];
        return res;
    }

    private static TransformData ParseTransform(JsonObject? obj)
    {
        if (obj is null) return TransformData.Identity;
        var t = ReadFloats(obj["translation"], [0f, 0f, 0f]);
        var r = ReadFloats(obj["rotation"], [0f, 0f, 0f, 1f]);
        var s = ReadFloats(obj["scale"], [1f, 1f, 1f]);
        return new TransformData(new Vector3(t[0], t[1], t[2]), new Vector4(r[0], r[1], r[2], r[3]), new Vector3(s[0], s[1], s[2]));
    }

    public static ThumbnailerEntry SceneThumbnailer { get; } = new(
        "icicle.scene",
        static async (app, asset, size, readBack) =>
        {
            var (renderer, residency) = RequireLive(app);
            var store = app.Assets;
            var scene = store.GetData<SceneDocument>(asset);
            if (scene is null)
            {
                if (store.GetInfo(asset)?.State == AssetState.Loading) throw Unready(app, asset, [asset]);
                throw new IcicleError(IcicleErrorCodes.BadState, $"Asset \"{RefOf(app, asset)}\" does not hold a drawable Scene.");
            }

            uint HandleOf(JsonNode? node, string kindHint)
            {
                if (node is null) return 0u;
                if (RenderJson.TryGetString(node, out var s))
                {
                    if (string.IsNullOrEmpty(s)) return 0u;
                    return store.Lookup(s) ?? throw NotResident(s);
                }
                if (node is JsonObject obj)
                {
                    var inline = store.DecodeInline(kindHint, obj);
                    return store.Lookup(inline.Ref) ?? store.Create(inline.Ref, inline.Data);
                }
                throw new IcicleError(IcicleErrorCodes.BadState, "The Scene's inline Asset could not be loaded.");
            }

            var entities = new List<(JsonObject Components, float[] World)>();
            var queue = new Queue<(SceneDocument Doc, float[]? ParentWorld, HashSet<uint> Ancestors)>();
            queue.Enqueue((scene, null, [asset]));

            while (queue.Count > 0)
            {
                var (doc, parentWorld, ancestors) = queue.Dequeue();
                var byId = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                foreach (var e in doc.Entities) byId[e.Id] = e.Components;
                var worlds = new Dictionary<string, float[]?>(StringComparer.Ordinal);

                float[]? WorldOf(string id)
                {
                    if (worlds.TryGetValue(id, out var cached)) return cached;
                    var chain = new List<(string Id, JsonObject? Tr)>();
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    string? cursor = id;
                    float[]? rootWorld = null;
                    while (cursor is not null && seen.Add(cursor))
                    {
                        if (worlds.TryGetValue(cursor, out var known)) { rootWorld = known; break; }
                        if (!byId.TryGetValue(cursor, out var comps)) break;
                        chain.Add((cursor, comps["icicle.Transform"] as JsonObject));
                        var child = comps["icicle.ChildOf"] as JsonObject;
                        if (child is null) { rootWorld = parentWorld; break; }
                        cursor = RenderJson.OptString(child, "parent");
                    }
                    var w = rootWorld;
                    for (var i = chain.Count - 1; i >= 0; i--)
                    {
                        w = TransformMath.GlobalMatrix(ParseTransform(chain[i].Tr), w ?? ReadOnlySpan<float>.Empty);
                        worlds[chain[i].Id] = w;
                    }
                    return w;
                }

                foreach (var e in doc.Entities)
                {
                    var comps = e.Components;
                    var w = WorldOf(e.Id) ?? Identity;
                    if (comps["icicle.MeshRenderer"] is JsonObject mr && mr["mesh"] is not null)
                        entities.Add((comps, w));
                    else if (comps["icicle.Sprite"] is JsonObject)
                        entities.Add((comps, w));

                    if (comps["icicle.SceneInstance"] is JsonObject si && RenderJson.OptString(si, "scene") is { Length: > 0 } subRef)
                    {
                        var subHandle = store.Lookup(subRef) ?? throw NotResident(subRef);
                        if (ancestors.Contains(subHandle))
                            throw new IcicleError(IcicleErrorCodes.BadState, $"Scene Instance references \"{subRef}\" in its own ancestry.");
                        var subDoc = store.GetData<SceneDocument>(subHandle);
                        if (subDoc is null) throw Unready(app, asset, [subHandle]);
                        var nextAnc = new HashSet<uint>(ancestors) { subHandle };
                        queue.Enqueue((subDoc, w, nextAnc));
                    }
                }
            }

            if (renderer.Paths.ContainsKey(ForwardPlusRenderer.PathId) &&
                entities.Any(static e => e.Components["icicle.MeshRenderer"]?["mesh"] is not null))
            {
                var studio = GetStudio3d(app, renderer, residency);
                await studio.Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var draws = new List<MeshDrawItem>();
                    float[] min = [float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity];
                    float[] max = [float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity];
                    foreach (var (comps, w) in entities)
                    {
                        if (comps["icicle.MeshRenderer"] is not JsonObject mr || mr["mesh"] is null) continue;
                        var meshHandle = HandleOf(mr["mesh"], RenderAssets.Mesh.Id);
                        var resident = residency.MeshOf(meshHandle) ?? throw Unready(app, asset, [meshHandle]);
                        var matHandle = HandleOf(mr["material"], RenderAssets.Material.Id);
                        var mats = matHandle != 0u
                            ? Enumerable.Repeat(matHandle, resident.Materials.Length).ToArray()
                            : resident.Materials;
                        MaterialOverridePairs? overrides = null;
                        if (comps["icicle.MaterialOverrides"] is JsonObject ov)
                        {
                            var fromArr = (ov["from"] as JsonArray)?.Select(n => HandleOf(n, RenderAssets.Material.Id)).ToArray() ?? [];
                            var toArr = (ov["to"] as JsonArray)?.Select(n => HandleOf(n, RenderAssets.Material.Id)).ToArray() ?? [];
                            overrides = new MaterialOverridePairs(fromArr, toArr);
                        }
                        var slots = ResolveMaterialSlots(app, meshHandle, mats, studio.SlotOf, overrides);
                        draws.Add(new MeshDrawItem(resident.Mesh, slots, w));
                        var aabb = resident.Mesh.Aabb;
                        for (var c = 0; c < 8; c++)
                        {
                            var px = aabb[(c & 1) != 0 ? 3 : 0];
                            var py = aabb[(c & 2) != 0 ? 4 : 1];
                            var pz = aabb[(c & 4) != 0 ? 5 : 2];
                            for (var r = 0; r < 3; r++)
                            {
                                var v = w[4 * r] * px + w[4 * r + 1] * py + w[4 * r + 2] * pz + w[4 * r + 3];
                                if (v < min[r]) min[r] = v;
                                if (v > max[r]) max[r] = v;
                            }
                        }
                    }
                    float[] center = [(min[0] + max[0]) * 0.5f, (min[1] + max[1]) * 0.5f, (min[2] + max[2]) * 0.5f];
                    var radius = MathF.Sqrt(
                        (max[0] - center[0]) * (max[0] - center[0]) +
                        (max[1] - center[1]) * (max[1] - center[1]) +
                        (max[2] - center[2]) * (max[2] - center[2]));
                    return await Render3dAsync(studio, app, new Shot(draws, center, radius, [min[0], min[1], min[2], max[0], max[1], max[2]]), size, readBack).ConfigureAwait(false);
                }
                finally
                {
                    studio.Gate.Release();
                }
            }

            if (renderer.Paths.ContainsKey(Path2dRenderer.PathId) &&
                entities.Any(static e => e.Components["icicle.Sprite"] is JsonObject))
            {
                var flat = GetStudio2d(app, renderer, residency);
                await flat.Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var draws = new List<SpriteDrawItem>();
                    foreach (var (comps, w) in entities)
                    {
                        if (comps["icicle.Sprite"] is not JsonObject sp) continue;
                        var source = RenderJson.OptString(sp, "source") ?? "texture";
                        var mat = HandleOf(sp["material"], RenderAssets.Material.Id);
                        var tex = source == "image" ? 0u : HandleOf(sp["texture"], RenderAssets.Texture.Id);
                        if (mat != 0u && flat.SlotOf(mat) is null) throw Unready(app, asset, [mat]);
                        if (tex != 0u && store.GetInfo(tex) is { State: AssetState.Loading })
                            throw Unready(app, asset, [tex]);
                        var data = new SpriteData
                        {
                            Source = source,
                            Texture = tex,
                            Image = (uint)(RenderJson.OptInt(sp, "image") ?? 0),
                            Rect = ReadFloats(sp["rect"], [0f, 0f, 1f, 1f]),
                            Color = ReadFloats(sp["color"], [1f, 1f, 1f, 1f]),
                            Size = ReadFloats(sp["size"], [0f, 0f]),
                            Anchor = ReadFloats(sp["anchor"], [0.5f, 0.5f]),
                            Flags = (uint)(RenderJson.OptInt(sp, "flags") ?? 0),
                            Material = mat,
                        };
                        var sort = comps["icicle.Sorting"] as JsonObject;
                        var layer = (uint)(RenderJson.OptInt(sort, "layer") ?? 0);
                        var order = RenderJson.OptInt(sort, "order") ?? 0;
                        draws.Add(new SpriteDrawItem(data, w, SpriteComponents.ComputeSpriteSortKey(layer, order, w, null)));
                    }
                    return await Render2dAsync(flat, app, draws, size, 0.95f, readBack).ConfigureAwait(false);
                }
                finally
                {
                    flat.Gate.Release();
                }
            }

            return EmptyResult(size);
        });
}

/// <summary>Registers <c>icicle.material</c> and <c>icicle.scene</c> thumbnailers shared by 3D and 2D render paths.</summary>
public static class StudioThumbnailersPlugin
{
    public static PluginDefinition Plugin { get; } = new(
        "icicle.studioThumbnailers",
        register: [ThumbnailStudio.MaterialThumbnailer, ThumbnailStudio.SceneThumbnailer]);
}
