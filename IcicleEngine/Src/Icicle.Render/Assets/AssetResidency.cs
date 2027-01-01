using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Deform;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Textures;

namespace Icicle.Render;

/// <summary>Resident mesh allocated in <see cref="GeometryPool"/> together with each section's default material handle.</summary>
public sealed record ResidentMesh(
    GeometryMesh Mesh,
    uint[] Materials,
    uint[]? SdfIds = null);

/// <summary>Event tuple delivered to <see cref="AssetResidency.BeginFrame"/>.</summary>
public readonly record struct AssetResidencyEvent(uint Asset, string Event);

/// <summary>
/// Keeps <c>icicle.mesh</c>, <c>icicle.texture</c>, and <c>icicle.material</c> assets resident on the GPU
/// within their Residency Budgets, logging a warning for each asset that is refused.
/// </summary>
public sealed class AssetResidency : IDisposable
{
    /// <summary>The Resource that holds it. Its object is null while nothing draws.</summary>
    public static ResourceDefinition<AssetResidency> Resource { get; } =
        ResourceDefinition.DefineObject<AssetResidency>("icicle.AssetResidency", state: false);

    private const string TextureRefPrefix = "icicle.texture:";

    private readonly AssetStore _assets;
    private readonly TexturePages _pages;
    private readonly TextureTable _textures;
    private readonly Dictionary<uint, ResidentMesh> _meshes = [];
    private readonly Dictionary<uint, string[]> _unresolvedMeshMaterials = [];
    private readonly Dictionary<uint, TexturePlacement> _residentTextures = [];
    private readonly Dictionary<uint, uint> _textureHandles = [];
    private readonly Dictionary<uint, BakedTexture> _painted = [];
    private readonly HashSet<uint> _unseenMaterials = [];
    private readonly Dictionary<uint, string[]> _wholeOf = [];
    private readonly Dictionary<string, int> _wholeTextures = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, MaterialData> _residentMaterials = [];
    private readonly Dictionary<MaterialTable, Dictionary<uint, int>> _materialTables = [];
    private readonly Dictionary<uint, AssetPlacementRecord> _placements = [];
    private bool _disposed;

    public IReadOnlyList<string> Kinds { get; } = [RenderAssets.Mesh.Id, RenderAssets.Texture.Id, RenderAssets.Material.Id];
    public GeometryPool Geometry { get; }
    public MeshSdfPool MeshSdf { get; }
    public GeometryStreamer Streamer { get; }
    public TextureStreamer TextureStreamer => _pages.Streamer;
    public IPageFeedbackSink FeedbackSink => Streamer;

    public AssetResidency(
        GpuSession session,
        AssetStore assets,
        TexturePages pages,
        TextureTable textures,
        IReadOnlyDictionary<string, ulong>? budgets = null,
        Action? onStreamingWorkReady = null)
    {
        _assets = assets;
        _pages = pages;
        _textures = textures;
        ulong? geomBudget = budgets is not null && budgets.TryGetValue("geometry", out var gb) ? gb : null;
        Geometry = new GeometryPool(session, geomBudget);
        MeshSdf = new MeshSdfPool(session);
        Streamer = new GeometryStreamer(new GeometryStreamerOptions
        {
            Session = session,
            Geometry = Geometry,
            ReadChunkAsync = async (meshKey, chunkId) =>
            {
                var info = assets.GetInfo(meshKey)
                    ?? throw new InvalidOperationException($"Streamed mesh handle {meshKey} is no longer registered.");
                return await assets.ReadChunkAsync(info.Path, chunkId).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Missing geometry page chunk \"{chunkId}\" for \"{info.Path}\".");
            },
            OnWorkReady = onStreamingWorkReady,
        });

        pages.Streamer.OnWorkReady = onStreamingWorkReady;
        if (budgets is not null)
        {
            if (budgets.TryGetValue("textures", out var textureBudget)) pages.Budget = textureBudget;
            if (budgets.TryGetValue("atlas", out var atlasBudget)) pages.AtlasBudget = atlasBudget;
        }

        pages.OnRepack = moves =>
        {
            textures.Move(moves);
            foreach (var placement in _residentTextures.Values) placement.Moved(moves);
        };

        // Upload any already-ready assets on session creation / rebuild after device loss.
        SyncExisting();
    }

    public ResidentMesh? MeshOf(uint handle) =>
        handle != 0u && _meshes.TryGetValue(handle, out var rm) ? rm : null;

    /// <summary>
    /// The Texture Handle of the Asset <paramref name="handle"/> for a feature that samples it without Views noting which
    /// pages, so all of them are kept.
    /// </summary>
    public uint TextureHandleOf(uint handle)
    {
        if (handle == 0u) return 0u;
        if (_textureHandles.TryGetValue(handle, out var cached)) return cached;
        var info = _assets.GetInfo(handle);
        if (info is null) return 0u;
        var resolved = _textures.HandleOf(info.Ref);
        _textureHandles[handle] = resolved;
        KeepWhole(handle);
        return resolved;
    }

    /// <summary>Notes that <paramref name="material"/> is drawn where Views do not note which pages it samples, so all of its Textures are kept.</summary>
    public void KeepTexturesOf(uint material)
    {
        if (_unseenMaterials.Add(material)) KeepTexturesOf(material, _residentMaterials.GetValueOrDefault(material));
    }

    // Views note only what opaque surfaces sample, and the holes of a cutout also shape shadows that no View sees.
    private void KeepTexturesOf(uint handle, MaterialData? material)
    {
        string[] now = material is not null && (material.RenderState.AlphaMode != AlphaMode.Opaque || _unseenMaterials.Contains(handle))
            ? [.. material.Params.Values.OfType<JsonValue>()
                .Select(static value => value.TryGetValue<string>(out var reference) ? reference : "")
                .Where(static reference => reference.StartsWith(TextureRefPrefix, StringComparison.Ordinal)).Distinct()]
            : [];
        _wholeOf.Remove(handle, out var before);
        if (now.Length > 0) _wholeOf[handle] = now;
        foreach (var reference in now) _wholeTextures[reference] = _wholeTextures.GetValueOrDefault(reference) + 1;
        foreach (var reference in before ?? [])
        {
            if (--_wholeTextures[reference] == 0) _wholeTextures.Remove(reference);
        }
        if (now.Length == 0 && before is null) return;
        foreach (var (texture, placement) in _residentTextures)
        {
            if (now.Contains(placement.Key) || before?.Contains(placement.Key) == true) KeepWhole(texture);
        }
    }

    private void KeepWhole(uint texture)
    {
        if (_residentTextures.GetValueOrDefault(texture) is { Paged: { } paged } placement)
            _pages.Streamer.KeepWhole(paged, _textureHandles.ContainsKey(texture) || _wholeTextures.ContainsKey(placement.Key));
    }

    /// <summary>Subscribes a <see cref="MaterialTable"/> to live material residency updates and returns its slot lookup.</summary>
    public Func<uint, int?> AddMaterialTable(MaterialTable table)
    {
        var slots = new Dictionary<uint, int>();
        _materialTables[table] = slots;
        foreach (var (handle, mat) in _residentMaterials)
            WriteMaterialToTable(table, slots, handle, mat);
        return h => slots.TryGetValue(h, out var s) ? s : null;
    }

    /// <summary>Processes asset lifecycle events from the current Step.</summary>
    public void BeginFrame(IReadOnlyList<AssetResidencyEvent> events, SystemLogger? log = null)
    {
        if (events.Count == 0) return;

        // Retry previously unresolved anonymous section material references.
        if (_unresolvedMeshMaterials.Count > 0)
        {
            var keys = _unresolvedMeshMaterials.Keys.ToArray();
            foreach (var h in keys)
            {
                var refs = _unresolvedMeshMaterials[h];
                var mats = ResolveMaterialRefs(refs);
                if (_meshes.TryGetValue(h, out var rm))
                    _meshes[h] = rm with { Materials = mats };
                if (!mats.Contains(0u)) _unresolvedMeshMaterials.Remove(h);
            }
        }

        // Pre-build deform streams and reserve geometry pool once for batched meshes.
        var prepared = new Dictionary<uint, MeshData>();
        foreach (var ev in events)
        {
            if (ev.Event is "released" or "failed" || prepared.ContainsKey(ev.Asset)) continue;
            var info = _assets.GetInfo(ev.Asset);
            if (info is null || info.Kind != RenderAssets.Mesh.Id) continue;
            if (_assets.GetData(ev.Asset) is BakedMesh baked)
            {
                var deform = Deformer.BuildDeformData(baked);
                prepared[ev.Asset] = deform is not null ? baked with { Deform = deform } : baked;
            }
        }

        Geometry.Batch(() =>
        {
            foreach (var ev in events)
                ApplyEvent(ev.Asset, ev.Event, prepared, log);
            return 0;
        }, reserve: prepared.Count > 1 ? prepared.Values : null);
    }

    public ResidencyReport Report()
    {
        var records = _placements
            .Select(kv => _residentTextures.GetValueOrDefault(kv.Key)?.Paged is { } paged ? kv.Value with { Pages = TextureStreamer.PagesOf(paged) } : kv.Value)
            .OrderBy(r => r.Asset, StringComparer.Ordinal)
            .ToArray();
        return new ResidencyReport(Geometry.Stats(), _pages.Stats(), records);
    }

    /// <summary>Creates a <see cref="MeshExtractTarget"/> backed by this residency instance and a material table lookup.</summary>
    public MeshExtractTarget CreateMeshExtractTarget(
        GpuSession session,
        InstancePool instances,
        MaterialTable materials,
        Func<uint, int?> slotOf,
        IDeformerPlacer? deformer = null)
    {
        Func<uint, bool> loaded = h => slotOf(h) is not null;
        return new(
            session,
            instances,
            (meshHandle, materialHandle, overrides) =>
            {
                var resident = MeshOf(meshHandle);
                if (resident is null) return null;
                var secCount = resident.Mesh.Sections.Count;
                var slots = new uint[secCount];
                for (var i = 0; i < secCount; i++)
                {
                    var mh = MaterialOverridePairs.Shown(materialHandle, resident.Materials[i], overrides, loaded);
                    var slot = slotOf(mh);
                    if (slot is null) return null;
                    slots[i] = (uint)slot.Value;
                }
                return new ResolvedMesh(resident.Mesh, slots, resident.SdfIds);
            },
            deformer,
            slot => materials.OutlineReachOf(slot),
            material =>
            {
                if (!_residentMaterials.TryGetValue(material, out var m) || m.ShadingModel != BuiltInShadingModels.Pbr.Id) return null;
                KeepTexturesOf(material);
                return slotOf(material);
            });
    }

    private void SyncExisting()
    {
        var ready = new List<AssetResidencyEvent>();
        foreach (var kind in Kinds)
        {
            foreach (var info in _assets.GetEntries(kind))
            {
                if (info.State == AssetState.Ready) ready.Add(new AssetResidencyEvent(info.Handle, "loaded"));
                else if (info.State == AssetState.Failed) ready.Add(new AssetResidencyEvent(info.Handle, "failed"));
            }
        }
        if (ready.Count > 0) BeginFrame(ready);
    }

    private void ApplyEvent(uint handle, string ev, Dictionary<uint, MeshData> prepared, SystemLogger? log)
    {
        var info = _assets.GetInfo(handle);
        if (info is null)
        {
            _textureHandles.Remove(handle);
            return;
        }
        var kind = info.Kind;
        var reference = info.Ref;

        if (ev is "released" or "failed")
        {
            var released = ev == "released";
            if (kind == RenderAssets.Mesh.Id) RemoveMesh(handle);
            else if (kind == RenderAssets.Texture.Id) RemoveTexture(handle, reference, released);
            else if (kind == RenderAssets.Material.Id) RemoveMaterial(handle);
            _placements.Remove(handle);
            return;
        }

        var data = _assets.GetData(handle);
        if (data is null) return;

        AssetPlacementRecord? rec = null;
        try
        {
            if (kind == RenderAssets.Mesh.Id && data is BakedMesh bakedMesh)
            {
                PlaceMesh(handle, reference, bakedMesh, prepared.GetValueOrDefault(handle) ?? bakedMesh);
            }
            else if (kind == RenderAssets.Texture.Id && data is BakedTexture bakedTex)
            {
                rec = PlaceTexture(handle, reference, bakedTex);
            }
            else if (kind == RenderAssets.Material.Id && data is MaterialData mat)
            {
                PlaceMaterial(handle, reference, mat);
            }
        }
        catch (ArgumentOutOfRangeException ex)
        {
            rec = _placements[handle] = new AssetPlacementRecord(reference, kind, "refused", ex.Message);
        }
        if (rec?.Placement == "refused")
            log?.Warn($"Asset \"{reference}\" refused by residency budget: {rec.Reason}");
    }

    private void PlaceMesh(uint handle, string reference, BakedMesh baked, MeshData uploadData)
    {
        RemoveMesh(handle);
        var refs = new string[baked.BakedSections.Count];
        for (var i = 0; i < refs.Length; i++) refs[i] = baked.BakedSections[i].Material;
        var mats = ResolveMaterialRefs(refs);
        var resident = Geometry.Add(uploadData);
        Streamer.RegisterMesh(handle, resident);
        var sdfIds = new uint[resident.Sections.Count];
        for (var i = 0; i < sdfIds.Length; i++)
        {
            var secSdf = baked.Sdfs is not null && i < baked.Sdfs.Count ? baked.Sdfs[i] : null;
            sdfIds[i] = MeshSdf.Add(secSdf, resident.Aabb);
        }
        _meshes[handle] = new ResidentMesh(resident, mats, sdfIds);
        if (mats.Contains(0u)) _unresolvedMeshMaterials[handle] = refs;
        _placements[handle] = new AssetPlacementRecord(reference, RenderAssets.Mesh.Id, "resident");
    }

    private void RemoveMesh(uint handle)
    {
        if (!_meshes.Remove(handle, out var old)) return;
        Streamer.UnregisterMesh(handle);
        if (old.SdfIds is not null)
        {
            foreach (var sid in old.SdfIds)
            {
                if (sid != 0u) MeshSdf.Release(sid);
            }
        }
        Geometry.Release(old.Mesh);
        _unresolvedMeshMaterials.Remove(handle);
    }

    /// <summary>
    /// Shows <paramref name="picture"/> wherever the loaded Texture <paramref name="texture"/> is used, until that is loaded again; the Asset stays
    /// as it is. It is for a System in <see cref="CoreSchedules.Extract"/>, after <c>icicle.residency.sync</c> and with
    /// <see cref="EditPolicy.Run"/>, that paints what the World holds: then a past Step shows what it was like. Call it for every picture:
    /// nothing is done while <paramref name="picture"/> is the same object.
    /// </summary>
    public void Paint(uint texture, BakedTexture picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (_painted.TryGetValue(texture, out var shown) && ReferenceEquals(shown, picture)) return;
        if (_assets.GetData(texture) is not BakedTexture) throw new ArgumentException($"{texture} is no Texture that is loaded.", nameof(texture));
        PlaceTexture(texture, _assets.GetInfo(texture)!.Ref, picture);
        _painted[texture] = picture;
    }

    private AssetPlacementRecord PlaceTexture(uint handle, string reference, BakedTexture baked)
    {
        _painted.Remove(handle);
        // Free the old Texture first so a reload reuses its room instead of growing its Texture Page Group.
        if (_residentTextures.Remove(handle, out var prev))
        {
            prev.Key = reference;
            prev.Release(TexturePlaceholder.White);
        }

        var placement = new TexturePlacement(_pages, _textures, reference);
        var path = _assets.GetInfo(handle)!.Path;
        var placed = placement.Replace(baked, async chunk => await _assets.ReadChunkAsync(path, chunk).ConfigureAwait(false)
            ?? throw new InvalidDataException("it is not among the imported files."));
        if (!placed.Placed)
        {
            RemoveTexture(handle, reference, released: false);
            return _placements[handle] = new AssetPlacementRecord(reference, RenderAssets.Texture.Id, "refused", placed.Reason);
        }

        _residentTextures[handle] = placement;
        if (_textureHandles.ContainsKey(handle)) _textureHandles[handle] = _textures.HandleOf(reference);
        KeepWhole(handle);
        return _placements[handle] = new AssetPlacementRecord(reference, RenderAssets.Texture.Id, "resident");
    }

    private void RemoveTexture(uint handle, string reference, bool released)
    {
        var placement = _residentTextures.Remove(handle, out var old) ? old : new TexturePlacement(_pages, _textures, reference);
        placement.Key = reference;
        placement.Release(released ? TexturePlaceholder.White : TexturePlaceholder.Magenta);
        _textureHandles.Remove(handle);
        _painted.Remove(handle);
    }

    private void PlaceMaterial(uint handle, string reference, MaterialData raw)
    {
        var canonicalParams = new Dictionary<string, JsonNode?>(raw.Params.Count, StringComparer.Ordinal);
        foreach (var (k, v) in raw.Params)
        {
            if (v is JsonValue jv && jv.TryGetValue<string>(out var s) &&
                s.StartsWith(TextureRefPrefix, StringComparison.Ordinal))
            {
                canonicalParams[k] = JsonValue.Create(_assets.CanonicalRef(s));
            }
            else
            {
                canonicalParams[k] = v?.DeepClone();
            }
        }
        var mat = raw with { Params = canonicalParams };
        _residentMaterials[handle] = mat;
        KeepTexturesOf(handle, mat);
        foreach (var (table, slots) in _materialTables)
            WriteMaterialToTable(table, slots, handle, mat);
        _placements[handle] = new AssetPlacementRecord(reference, RenderAssets.Material.Id, "resident");
    }

    private void RemoveMaterial(uint handle)
    {
        _residentMaterials.Remove(handle);
        _unseenMaterials.Remove(handle);
        KeepTexturesOf(handle, null);
        foreach (var (table, slots) in _materialTables)
            WriteMaterialToTable(table, slots, handle, null);
    }

    private static void WriteMaterialToTable(
        MaterialTable table,
        Dictionary<uint, int> slots,
        uint handle,
        MaterialData? material)
    {
        var hasSlot = slots.TryGetValue(handle, out var slot);
        if (material is not null && table.TakesPart(material))
        {
            if (!hasSlot) slots[handle] = table.Add(material);
            else table.Set(slot, material);
        }
        else if (hasSlot)
        {
            table.Remove(slot);
            slots.Remove(handle);
        }
    }

    private uint[] ResolveMaterialRefs(string[] refs)
    {
        var result = new uint[refs.Length];
        for (var i = 0; i < refs.Length; i++)
        {
            var r = refs[i];
            if (string.IsNullOrEmpty(r)) continue;
            var existing = _assets.Lookup(r);
            if (existing is uint h) result[i] = h;
            else if (!r.Contains(":#", StringComparison.Ordinal)) result[i] = _assets.Load(r);
        }
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _textureHandles.Clear();
        Streamer.Dispose();
        MeshSdf.Dispose();
        Geometry.Dispose();
    }
}

public static class AssetResidencyPlugin
{
    public static SystemDefinition SyncSystem { get; } = SystemDefinition.Define(
        "icicle.residency.sync",
        on: CoreSchedules.Extract,
        before: ["icicle.meshRenderer.extract", "icicle.sprite.extract"],
        pinned: true,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["log"] = SystemParam.Log(),
            ["events"] = SystemParam.ReadMessages(CoreMessages.AssetEvent),
        },
        run: static ctx =>
        {
            var residency = ctx.World.GetObjectResource<AssetResidency>(AssetResidency.Resource);
            if (residency is null) return;
            List<AssetResidencyEvent>? list = null;
            foreach (var msg in ctx.MessagesReader("events").Read())
            {
                list ??= [];
                list.Add(new AssetResidencyEvent((uint)msg["asset"]!, (string)msg["event"]!));
            }
            if (list is not null) residency.BeginFrame(list, ctx.Logger);
            residency.Streamer.Tick(ctx.Logger);
            residency.TextureStreamer.Tick(ctx.Logger);
        });

    public static InspectionMethodDefinition ResidencyMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.residency",
        "Reports live GPU memory usage, page group stats, residency budgets, and per-asset placement status, of ref alone when given.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["ref"] = JsonSchemaValidator.StringSchema() }),
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            _ = Renderer.LiveOf(ctx.App);
            var residency = ctx.App.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "AssetResidency is not active.");
            var rep = residency.Report();
            var streamsObj = new JsonObject();
            foreach (var (name, s) in rep.Geometry.Streams)
            {
                streamsObj[name] = new JsonObject
                {
                    ["used"] = s.Used,
                    ["capacity"] = s.Capacity,
                    ["largestFree"] = s.LargestFree,
                };
            }
            var geomBytes = new JsonObject
            {
                ["used"] = rep.Geometry.Bytes.Used,
                ["capacity"] = rep.Geometry.Bytes.Capacity,
            };
            if (rep.Geometry.Bytes.Budget is ulong gb) geomBytes["budget"] = gb;

            var pagesArr = new JsonArray();
            foreach (var p in rep.TexturePages)
            {
                var bObj = new JsonObject
                {
                    ["used"] = p.Bytes.Used,
                    ["capacity"] = p.Bytes.Capacity,
                };
                if (p.Bytes.Budget is ulong tb) bObj["budget"] = tb;
                var pObj = new JsonObject
                {
                    ["key"] = p.Key,
                    ["slots"] = new JsonObject { ["used"] = p.Slots.Used, ["capacity"] = p.Slots.Capacity },
                    ["bytes"] = bObj,
                };
                if (p.HoleArea is long ha) pObj["holeArea"] = ha;
                pagesArr.Add((JsonNode?)pObj);
            }

            var assets = rep.Assets;
            if (args.StringOrNull("ref") is { } reference)
            {
                // A reference that is not even valid is just one no Asset has.
                var canonical = AssetReference.TryParseParts(reference) is null ? reference : ctx.App.Assets.CanonicalRef(reference);
                assets = [.. assets.Where(a => string.Equals(a.Asset, canonical, StringComparison.Ordinal))];
                if (assets.Count == 0)
                {
                    throw IcicleError.UnknownName(
                        "loaded Mesh, Texture or Material",
                        reference,
                        rep.Assets.Select(static a => a.Asset),
                        "ref",
                        "render.residency without ref lists every Mesh, Texture and Material whose load took effect.");
                }
            }
            var assetsArr = new JsonArray();
            foreach (var a in assets)
            {
                var aObj = new JsonObject
                {
                    ["asset"] = a.Asset,
                    ["kind"] = a.Kind,
                    ["placement"] = a.Placement,
                };
                if (a.Reason is not null) aObj["reason"] = a.Reason;
                if (a.Pages is { } held) aObj["pages"] = new JsonObject { ["resident"] = held.Resident, ["total"] = held.Total };
                assetsArr.Add((JsonNode?)aObj);
            }

            var result = new JsonObject
            {
                ["geometry"] = new JsonObject
                {
                    ["bytes"] = geomBytes,
                    ["streams"] = streamsObj,
                    ["regions"] = new JsonObject
                    {
                        ["count"] = rep.Geometry.Regions.Count,
                        ["vertices"] = rep.Geometry.Regions.Vertices,
                        ["bytes"] = rep.Geometry.Regions.Bytes,
                    },
                },
                ["texturePages"] = pagesArr,
                ["assets"] = assetsArr,
            };
            var streaming = residency.Streamer.Stats();
            if (streaming.Pages.Total > 0)
            {
                var stBytes = new JsonObject { ["resident"] = streaming.Bytes.Resident };
                if (streaming.Bytes.Budget is ulong sb) stBytes["budget"] = sb;
                result["streaming"] = new JsonObject
                {
                    ["pages"] = new JsonObject
                    {
                        ["total"] = streaming.Pages.Total,
                        ["resident"] = streaming.Pages.Resident,
                        ["pinned"] = streaming.Pages.Pinned,
                        ["loading"] = streaming.Pages.Loading,
                        ["requested"] = streaming.Pages.Requested,
                        ["failed"] = streaming.Pages.Failed,
                    },
                    ["bytes"] = stBytes,
                    ["counters"] = new JsonObject
                    {
                        ["loads"] = streaming.Counters.Loads,
                        ["evictions"] = streaming.Counters.Evictions,
                        ["hits"] = streaming.Counters.Hits,
                    },
                };
            }
            var textures = residency.TextureStreamer.Stats();
            if (textures.Total > 0)
            {
                result["textureStreaming"] = new JsonObject
                {
                    ["pages"] = new JsonObject { ["total"] = textures.Total, ["wanted"] = textures.Wanted, ["resident"] = textures.Resident },
                    ["tiles"] = new JsonObject { ["loading"] = textures.LoadingTiles, ["failed"] = textures.FailedTiles },
                    ["feedback"] = textures.Asks,
                };
            }
            return result;
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.assetResidency",
        summary: "Keeps meshes and textures in GPU memory while something draws them.",
        config: JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["budgets"] = new()
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["geometry"] = JsonSchemaValidator.IntegerSchema(0, long.MaxValue),
                    ["textures"] = JsonSchemaValidator.IntegerSchema(0, long.MaxValue),
                    ["atlas"] = JsonSchemaValidator.IntegerSchema(0, long.MaxValue),
                },
                ["additionalProperties"] = false,
                ["default"] = new JsonObject(),
                ["description"] = "The most bytes of GPU memory for `geometry`, `textures` and the sprite `atlas`. Without a number textures may take 256 MiB, and the others have no limit.",
            },
        }),
        requires: [RenderAssetsPlugin.Plugin, RenderPlugin.Plugin],
        register: [AssetResidency.Resource, SyncSystem, ResidencyMethod],
        start: static async (ctx, config, _) =>
        {
            var renderer = ctx.World.GetObjectResource<Renderer>(Renderer.Resource);
            if (renderer is null) return;
            var assets = ctx.World.GetObjectResource<AssetStore>(CoreResources.Assets)!;
            var given = new JsonFields(config).Object("budgets");
            var budgets = given.Names.ToDictionary(static pool => pool, pool => (ulong)given.Long(pool), StringComparer.Ordinal);
            await renderer.OnSession(r =>
            {
                r.Own(AssetResidency.Resource, new AssetResidency(
                    r.Session,
                    assets,
                    r.Pages,
                    r.Textures,
                    budgets,
                    onStreamingWorkReady: () =>
                    {
                        ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource)?.InputsChanged();
                        ctx.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
                    }));
            }).ConfigureAwait(false);
        });
}
