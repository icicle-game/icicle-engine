using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor.Hierarchy;

/// <summary>Anchor point (window logical pixels) and 3D world spawn position for <c>entity.add-menu</c>.</summary>
public readonly record struct EntityAddPoint((double X, double Y) Anchor, (double X, double Y, double Z) At);

/// <summary>Configuration options for <see cref="EntityCommands"/>.</summary>
public sealed record EntityCommandOptions(
    Func<AppSession> World,
    Func<UiSurface?> Surface,
    IMenuController Menus,
    Func<Task<EntityAddPoint>> AddPoint,
    Func<Task<JsonObject>>? MakeGround = null,
    Action? TakeBrush = null);

/// <summary>
/// Registers the <c>entity.*</c> commands (create, create-empty, create-child, add-menu, delete,
/// duplicate, copy, paste, paste-as-child, copy-scene-id, build-ragdoll, group, unparent, move-up, move-down)
/// and constructs the dynamic <c>Create ▸</c> menu filtered by registered components.
/// </summary>
public sealed class EntityCommands
{
    private sealed record EntityKindSpec(
        string Component,
        string MessageKey,
        string Stem,
        Func<JsonObject> InitialValue,
        Func<JsonObject>? ExtraComponents = null,
        string? Needs = null);

    private const string TerrainComponent = "icicle.Terrain";
    private const string WindComponent = "icicle.Wind";

    private static readonly ImmutableArray<EntityKindSpec> AllKinds =
    [
        new("icicle.Camera", "camera", "camera", static () => new JsonObject()),
        // What draws the UI of a Game, over the picture of the other cameras.
        new("icicle.Camera", "uiCamera", "ui-camera", static () => new JsonObject { ["path"] = UiRenderer.PathId, ["order"] = 100, ["clear"] = "none" },
            ExtraComponents: static () => new JsonObject { ["icicle.Projection"] = new JsonObject { ["kind"] = "orthographic", ["near"] = -1.0, ["far"] = 1.0 } },
            Needs: UiRuntime.Resource.Id),
        new("icicle.MeshRenderer", "mesh", "mesh", static () => new JsonObject()),
        new("icicle.Sprite", "sprite", "sprite", static () => new JsonObject()),
        new("icicle.DirectionalLight", "directionalLight", "directional-light", static () => new JsonObject()),
        new("icicle.PointLight", "pointLight", "point-light", static () => new JsonObject()),
        new("icicle.SpotLight", "spotLight", "spot-light", static () => new JsonObject()),
        new("icicle.SkyEnvironment", "sky", "sky", static () => new JsonObject()),
        new("icicle.PostProcess", "postProcess", "post-process", static () => new JsonObject()),
        new("icicle.ParticleSystem", "particles", "particles", static () => new JsonObject()),
        new("icicle.Volume", "volume", "volume", static () => new JsonObject()),
        new("icicle.TriggerVolume", "triggerVolume", "trigger-volume", static () => new JsonObject()),
        new("icicle.KillVolume", "killVolume", "kill-volume", static () => new JsonObject()),
        new("icicle.PhysicsVolume", "physicsVolume", "physics-volume", static () => new JsonObject()),
        new("icicle.BlockingVolume", "blockingVolume", "blocking-volume", static () => new JsonObject()),
        new("icicle.NavBoundsVolume", "navBoundsVolume", "nav-bounds-volume", static () => new JsonObject()),
        new("icicle.NavModifierVolume", "navModifierVolume", "nav-modifier-volume", static () => new JsonObject()),
        new("icicle.AudioVolume", "audioVolume", "audio-volume", static () => new JsonObject()),
        new("icicle.LightmapImportanceVolume", "lightmapImportanceVolume", "lightmap-importance-volume", static () => new JsonObject()),
        new("icicle.FogVolume", "fogVolume", "fog-volume", static () => new JsonObject()),
        new("icicle.Water", "water", "water", static () => new JsonObject(),
            ExtraComponents: static () => new JsonObject { ["icicle.Volume"] = new JsonObject { ["halfExtents"] = new JsonArray(10.0, 2.0, 10.0) } }),
        new(TerrainComponent, "terrain", "terrain", static () => new JsonObject()),
        new(WindComponent, "wind", "wind", static () => new JsonObject()),
        new("icicle.Decal", "decal", "decal", static () => new JsonObject()),
        new("icicle.SubScene", "subScene", "sub-scene", static () => new JsonObject(),
            ExtraComponents: static () => new JsonObject { ["icicle.Volume"] = new JsonObject() }),
        new("icicle.StreamingSource", "streamingSource", "streaming-source", static () => new JsonObject()),
        new("icicle.ReflectionProbe", "reflectionProbe", "reflection-probe", static () => new JsonObject
        {
            ["halfExtents"] = new JsonArray(5.0, 5.0, 5.0),
            ["blendDistance"] = 1.0,
            ["boxProjection"] = 1,
            ["intensity"] = 1.0,
            ["priority"] = 0,
            ["captureOffset"] = new JsonArray(0.0, 0.0, 0.0),
        }),
    ];

    private static readonly Dictionary<string, EntityKindSpec> KindByName =
        AllKinds.ToDictionary(static k => k.Stem, StringComparer.Ordinal);

    private readonly EntityCommandOptions _options;
    private ImmutableArray<string> _copied = [];

    /// <summary>Ids of the Components and Resources registered by the currently shown App.</summary>
    public IReadOnlySet<string> Registered { get; set; } = new HashSet<string>(StringComparer.Ordinal);

    public EntityCommands(EntityCommandOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public void Opened() => _copied = [];

    /// <summary>Computes the sibling ordering after shifting every entity in <paramref name="moving"/> one slot up or down.</summary>
    public static ulong[] Shifted(IReadOnlyList<ulong> siblings, IReadOnlySet<ulong> moving, bool down)
    {
        ArgumentNullException.ThrowIfNull(siblings);
        ArgumentNullException.ThrowIfNull(moving);
        var list = siblings.ToArray();
        if (down) Array.Reverse(list);
        for (var i = 1; i < list.Length; i++)
        {
            var a = list[i - 1];
            var b = list[i];
            if (moving.Contains(b) && !moving.Contains(a))
            {
                list[i - 1] = b;
                list[i] = a;
            }
        }
        if (down) Array.Reverse(list);
        return list;
    }

    public IReadOnlyList<MenuEntry> CreateMenu((double X, double Y, double Z)? at = null)
    {
        JsonObject MakeArgs(string? kind = null)
        {
            var obj = new JsonObject();
            if (kind is not null) obj["kind"] = kind;
            if (at is { } p) obj["at"] = new JsonArray(p.X, p.Y, p.Z);
            return obj;
        }

        var entries = new List<MenuEntry>
        {
            new MenuCommand("entity.create-empty", MakeArgs()),
            new MenuCommand("entity.create-child", MakeArgs()),
            MenuEntry.Separator,
        };
        foreach (var k in AvailableKinds())
        {
            var spec = k;
            entries.Add(new MenuCommand(
                Command: "entity.create",
                Args: MakeArgs(spec.Stem),
                Key: spec.Stem,
                Label: m => m.Get("hierarchy", spec.MessageKey),
                Icon: _options.World().Icons.Of(spec.Component)));
        }
        return entries;
    }

    public void Register(EditorCommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        var atArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["at"] = CommandArgs.PointSchema(),
        });
        var kindArgs = JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["kind"] = new JsonObject { ["enum"] = JsonUtil.StringArray(AllKinds.Select(static k => k.Stem)) },
                ["at"] = CommandArgs.PointSchema(),
            },
            required: ["kind"]);

        Func<MessageCatalog, string>? NeedsSelection(CommandContext ctx) =>
            ctx.Selection.Current.IsEmpty ? static m => m.Get(I18nKeys.CommandsRequiresSelection) : null;

        static List<string> SceneIdsOf(CommandContext ctx) =>
            ctx.Selection.Current.Ids.Where(static id => !SelectionIds.TryParseEntityNumber(id, out _)).ToList();

        Func<MessageCatalog, string>? NeedsSceneId(CommandContext ctx) =>
            NeedsSelection(ctx) ?? (SceneIdsOf(ctx).Count == 0 ? static m => m.Get(I18nKeys.CommandsRequiresSceneId) : null);

        Func<MessageCatalog, string>? NeedsCopied(CommandContext _) =>
            _copied.IsEmpty ? static m => m.Get(I18nKeys.CommandsRequiresCopiedEntity) : null;

        registry.Register(new EditorCommand(
            Id: "entity.create-empty",
            Title: static m => m.Get(I18nKeys.CommandsEntityCreateEmpty),
            Run: (ctx, args) => SpawnAsync(ctx, "entity", new JsonObject(), args?["at"], parent: null))
        {
            Icon = IconName.Entity,
            ParamsSchema = (JsonObject)atArgs.DeepClone(),
        });

        registry.Register(new EditorCommand(
            Id: "entity.create-child",
            Title: static m => m.Get(I18nKeys.CommandsEntityCreateChild),
            Run: (ctx, args) => SpawnAsync(ctx, "entity", new JsonObject(), args?["at"], parent: ctx.Selection.Current.Active))
        {
            Icon = IconName.Entity,
            ParamsSchema = (JsonObject)atArgs.DeepClone(),
            Enabled = NeedsSelection,
        });

        registry.Register(new EditorCommand(
            Id: "entity.create",
            Title: static m => m.Get(I18nKeys.CommandsEntityCreate),
            Run: (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                var spec = KindByName[obj["kind"]!.GetValue<string>()];
                if (spec.Component == TerrainComponent && _options.MakeGround is { } makeGround) return AddTerrainAsync(ctx, spec.Stem, makeGround);
                var comps = new JsonObject { [spec.Component] = spec.InitialValue() };
                if (spec.ExtraComponents is not null)
                {
                    foreach (var (k, v) in spec.ExtraComponents())
                        comps[k] = v?.DeepClone();
                }
                return SpawnAsync(ctx, spec.Stem, comps, obj["at"], parent: null);
            })
        {
            Icon = IconName.Entity,
            ParamsSchema = kindArgs,
            Ask = async ctx =>
            {
                var items = AvailableKinds()
                    .Select(k => new QuickPickItem<JsonObject>(
                        Id: k.Stem,
                        Value: new JsonObject { ["kind"] = k.Stem },
                        Label: m => m.Get("hierarchy", k.MessageKey),
                        Icon: _options.World().Icons.Of(k.Component)))
                    .ToList();
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsSearchEntityKinds),
                    Items: items));
                return picked && value is not null ? (true, value) : (false, null);
            },
        });

        registry.Register(new EditorCommand(
            Id: "entity.add-menu",
            Title: static m => m.Get(I18nKeys.CommandsEntityAddMenu),
            Run: async (_, _) =>
            {
                var pt = await _options.AddPoint();
                _options.Menus.Open(new MenuSpec(
                    Entries: CreateMenu(pt.At),
                    Anchor: pt.Anchor,
                    Keyboard: true,
                    Source: CommandSource.ContextMenu));
                return null;
            })
        {
            Icon = IconName.Add,
        });

        registry.Register(new EditorCommand(
            Id: "entity.delete",
            Title: static m => m.Get(I18nKeys.CommandsEntityDelete),
            Run: async (ctx, _) =>
            {
                var index = await _options.World().CurrentAsync();
                var ops = new JsonArray();
                var parts = new List<string>();
                foreach (var e in TopMost(index, ctx))
                {
                    if (index.Promoted(e) != e) parts.Add(index.IdOf(e));
                    else ops.Add((JsonNode)new JsonObject { ["op"] = "despawn", ["entity"] = e });
                }
                if (ops.Count > 0)
                    await ctx.CallAsync(ctx.World, "world.apply", new JsonObject { ["ops"] = ops });
                ctx.Selection.Set(SelectionOps.Of(parts, comparer: StringComparer.Ordinal));
                if (parts.Count > 0) ctx.Status(static m => m.Get(I18nKeys.CommandsInstancePartsStay));
                return null;
            })
        {
            Icon = IconName.Delete,
            Enabled = NeedsSelection,
        });

        registry.Register(new EditorCommand(
            Id: "entity.duplicate",
            Title: static m => m.Get(I18nKeys.CommandsEntityDuplicate),
            Run: async (ctx, _) =>
            {
                var index = await _options.World().CurrentAsync();
                var targets = TopMost(index, ctx).Select(static e => (JsonNode)JsonValue.Create(e)).ToList();
                var copies = await DuplicateAllAsync(ctx, targets);
                ctx.Selection.Set(SelectionOps.Of(copies, comparer: StringComparer.Ordinal));
                return new JsonObject { ["entities"] = JsonUtil.StringArray(copies) };
            })
        {
            Enabled = NeedsSelection,
        });

        registry.Register(new EditorCommand(
            Id: "entity.copy",
            Title: static m => m.Get(I18nKeys.CommandsEntityCopy),
            Run: async (ctx, _) =>
            {
                var index = await _options.World().CurrentAsync();
                var ids = TopMost(index, ctx)
                    .Select(e => index.SceneIdOf(e))
                    .Where(static s => s is not null)
                    .Cast<string>()
                    .ToImmutableArray();
                _copied = ids;
                _options.Surface()?.Copy(string.Join('\n', ids));
                var count = ids.Length;
                ctx.Status(m => m.Format(I18nKeys.CommandsCopiedEntities, ("n", count)));
                return new JsonObject { ["entities"] = JsonUtil.StringArray(ids) };
            })
        {
            Icon = IconName.Copy,
            Enabled = NeedsSceneId,
        });

        registry.Register(new EditorCommand(
            Id: "entity.paste",
            Title: static m => m.Get(I18nKeys.CommandsEntityPaste),
            Run: (ctx, _) => PasteAsync(ctx, static (idx, active) => idx.ParentOf(idx.Promoted(active))))
        {
            Icon = IconName.Paste,
            Enabled = NeedsCopied,
        });

        registry.Register(new EditorCommand(
            Id: "entity.paste-as-child",
            Title: static m => m.Get(I18nKeys.CommandsEntityPasteAsChild),
            Run: (ctx, _) => PasteAsync(ctx, static (_, active) => active))
        {
            Icon = IconName.Paste,
            Enabled = ctx => NeedsCopied(ctx) ?? NeedsSelection(ctx),
        });

        registry.Register(new EditorCommand(
            Id: "entity.copy-scene-id",
            Title: static m => m.Get(I18nKeys.CommandsEntityCopySceneId),
            Run: (ctx, _) =>
            {
                var text = string.Join('\n', SceneIdsOf(ctx));
                _options.Surface()?.Copy(text);
                ctx.Status(static m => m.Format(I18nKeys.InspectorCopied, ("name", m.Get(I18nKeys.HierarchyRename))));
                return Task.FromResult<JsonNode?>(new JsonObject { ["text"] = text });
            })
        {
            Icon = IconName.Copy,
            Enabled = NeedsSceneId,
        });

        ulong[] Animated(CommandContext ctx) => _options.World().LastIndex is { } index
            ? [.. ctx.Selection.Current.Ids.Select(index.EntityOf).OfType<ulong>().Where(e => index.ComponentsOf(e).Contains("icicle.AnimationPlayer"))]
            : [];
        registry.Register(new EditorCommand(
            Id: "entity.build-ragdoll",
            Title: static m => m.Get(I18nKeys.CommandsEntityBuildRagdoll),
            Run: async (ctx, _) =>
            {
                var index = await _options.World().CurrentAsync();
                var ops = new JsonArray();
                foreach (var player in Animated(ctx))
                {
                    foreach (var op in await RagdollBuild.OpsAsync(_options.World(), index, player)) ops.Add(op!.DeepClone());
                }
                await ctx.CallAsync(ctx.World, "world.apply", new JsonObject { ["ops"] = ops });
                return null;
            })
        {
            Icon = IconName.Skeleton,
            Enabled = ctx => !Registered.Contains("icicle.RagdollPart") ? static m => m.Get(I18nKeys.CommandsRequiresRagdollPlugin)
                : Animated(ctx).Length == 0 ? static m => m.Get(I18nKeys.CommandsRequiresAnimationPlayer) : null,
        });

        registry.Register(new EditorCommand(
            Id: "entity.group",
            Title: static m => m.Get(I18nKeys.CommandsEntityGroup),
            Run: async (ctx, _) =>
            {
                var index = await _options.World().CurrentAsync();
                var roots = TopMost(index, ctx);
                var parents = new HashSet<ulong?>();
                foreach (var r in roots) parents.Add(index.ParentOf(r));
                ulong? singleParent = parents.Count == 1 ? parents.First() : null;
                var sceneId = $"group-{Guid.NewGuid().ToString("N")[..8]}";
                var center = await MiddleAsync(ctx, index, roots);
                var ops = new JsonArray
                {
                    (JsonNode)new JsonObject
                    {
                        ["op"] = "spawn",
                        ["sceneId"] = sceneId,
                        ["components"] = new JsonObject
                        {
                            ["icicle.Transform"] = new JsonObject
                            {
                                ["translation"] = new JsonArray(center.X, center.Y, center.Z),
                            },
                        },
                    },
                    (JsonNode)PlaceOp(
                        JsonValue.Create(sceneId),
                        singleParent.HasValue ? JsonValue.Create(singleParent.Value) : null,
                        parents.Count == 1 && roots.Count > 0 ? JsonValue.Create(roots[0]) : null),
                };
                foreach (var r in roots)
                    ops.Add((JsonNode)PlaceOp(JsonValue.Create(r), JsonValue.Create(sceneId), null));
                await ctx.CallAsync(ctx.World, "world.apply", new JsonObject { ["ops"] = ops });
                ctx.Selection.Set(SelectionOps.Of([sceneId], comparer: StringComparer.Ordinal));
                return new JsonObject { ["sceneId"] = sceneId };
            })
        {
            Icon = IconName.Hierarchy,
            Enabled = NeedsSelection,
        });

        registry.Register(new EditorCommand(
            Id: "entity.unparent",
            Title: static m => m.Get(I18nKeys.CommandsEntityUnparent),
            Run: async (ctx, _) =>
            {
                var index = await _options.World().CurrentAsync();
                var ops = new JsonArray();
                foreach (var e in TopMost(index, ctx))
                {
                    if (index.ParentOf(e).HasValue)
                        ops.Add((JsonNode)PlaceOp(JsonValue.Create(e), null, null));
                }
                if (ops.Count > 0)
                    await ctx.CallAsync(ctx.World, "world.apply", new JsonObject { ["ops"] = ops });
                return null;
            })
        {
            Enabled = NeedsSelection,
        });

        RegisterMove(registry, down: false, NeedsSelection);
        RegisterMove(registry, down: true, NeedsSelection);
    }

    private void RegisterMove(
        EditorCommandRegistry registry,
        bool down,
        Func<CommandContext, Func<MessageCatalog, string>?> needsSelection)
    {
        registry.Register(new EditorCommand(
            Id: down ? "entity.move-down" : "entity.move-up",
            Title: down
                ? static m => m.Get(I18nKeys.CommandsEntityMoveDown)
                : static m => m.Get(I18nKeys.CommandsEntityMoveUp),
            Run: async (ctx, _) =>
            {
                var index = await _options.World().CurrentAsync();
                var moving = new HashSet<ulong>(TopMost(index, ctx));
                var parents = new List<ulong?>();
                var seenParents = new HashSet<ulong>();
                var sawRoot = false;
                foreach (var e in moving)
                {
                    var p = index.ParentOf(e);
                    if (p.HasValue)
                    {
                        if (seenParents.Add(p.Value)) parents.Add(p.Value);
                    }
                    else if (!sawRoot)
                    {
                        sawRoot = true;
                        parents.Add(null);
                    }
                }

                var ops = new JsonArray();
                foreach (var parent in parents)
                {
                    IReadOnlyList<ulong> siblings = parent.HasValue
                        ? index.ChildrenOf(parent.Value)
                        : index.Order.Where(e => !index.ParentOf(e).HasValue).ToArray();
                    var target = Shifted(siblings, moving, down);
                    // Emit last-to-first so each `before` sibling is already settled in its destination slot.
                    for (var i = target.Length - 1; i >= 0; i--)
                    {
                        var entity = target[i];
                        if (!moving.Contains(entity) || siblings[i] == entity) continue;
                        ops.Add((JsonNode)new JsonObject
                        {
                            ["op"] = "reparent",
                            ["entity"] = entity,
                            ["parent"] = parent.HasValue ? JsonValue.Create(parent.Value) : null,
                            ["before"] = i + 1 < target.Length ? JsonValue.Create(target[i + 1]) : null,
                        });
                    }
                }
                if (ops.Count > 0)
                    await ctx.CallAsync(ctx.World, "world.apply", new JsonObject { ["ops"] = ops });
                return null;
            })
        {
            Enabled = needsSelection,
            Burst = static ctx => $"entity.move {string.Join(',', ctx.Selection.Current.Ids)}",
        });
    }

    private IEnumerable<EntityKindSpec> AvailableKinds() =>
        AllKinds.Where(k => Registered.Contains(k.Component) && (k.Needs is null || Registered.Contains(k.Needs)));

    /// <summary>Ground around the origin with files of its own, wind if there is none yet, and the brush in the hand.</summary>
    private async Task<JsonNode?> AddTerrainAsync(CommandContext ctx, string stem, Func<Task<JsonObject>> makeGround)
    {
        var components = await makeGround();
        foreach (var name in components.Select(static c => c.Key).Where(name => !Registered.Contains(name)).ToArray()) components.Remove(name);
        var index = await _options.World().CurrentAsync();
        if (Registered.Contains(WindComponent) && !index.Order.Any(entity => index.ComponentsOf(entity).Contains(WindComponent)))
            await SpawnAsync(ctx, "wind", new JsonObject { [WindComponent] = new JsonObject() }, at: null, parent: null);
        // A little above the floor that Scenes begin with, which would flicker through it.
        var made = await SpawnAsync(ctx, stem, components, at: new JsonArray(0.0, 0.02, 0.0), parent: null);
        _options.TakeBrush?.Invoke();
        return made;
    }

    private async Task<JsonNode?> SpawnAsync(
        CommandContext ctx,
        string stem,
        JsonObject components,
        JsonNode? at,
        string? parent)
    {
        var sceneId = $"{stem}-{Guid.NewGuid().ToString("N")[..8]}";
        var transform = new JsonObject();
        if (at is not null) transform["translation"] = at.DeepClone();
        var allComps = new JsonObject { ["icicle.Transform"] = transform };
        foreach (var (k, v) in components) allComps[k] = v?.DeepClone();

        var ops = new JsonArray
        {
            (JsonNode)new JsonObject
            {
                ["op"] = "spawn",
                ["sceneId"] = sceneId,
                ["components"] = allComps,
            },
        };
        if (parent is not null)
        {
            ops.Add((JsonNode)(at is not null
                ? PlaceOp(JsonValue.Create(sceneId), JsonValue.Create(parent), null)
                : new JsonObject { ["op"] = "reparent", ["entity"] = sceneId, ["parent"] = parent }));
        }
        var applied = await ctx.CallAsync(ctx.World, "world.apply", new JsonObject { ["ops"] = ops }) as JsonObject;
        ctx.Selection.Set(SelectionOps.Of([sceneId], comparer: StringComparer.Ordinal));
        var entityNode = applied?["results"] is JsonArray res && res.Count > 0 && res[0] is JsonObject r0
            ? r0["entity"]?.DeepClone()
            : null;
        return new JsonObject
        {
            ["entity"] = entityNode,
            ["sceneId"] = sceneId,
        };
    }

    private static async Task<List<string>> DuplicateAllAsync(CommandContext ctx, IReadOnlyList<JsonNode> entities)
    {
        var copies = new List<string>(entities.Count);
        foreach (var entity in entities)
        {
            var resp = await ctx.CallAsync(ctx.World, "world.duplicate", new JsonObject
            {
                ["entity"] = entity.DeepClone(),
            }) as JsonObject;
            var num = WorldCache.ReadEntity(resp?["entity"]);
            var sid = JsonNodeHelpers.TryGetString(resp?["sceneId"], out var s) ? s : null;
            copies.Add(SelectionIds.ForEntity(num, sid));
        }
        return copies;
    }

    private async Task<JsonNode?> PasteAsync(
        CommandContext ctx,
        Func<EntityIndex, ulong, ulong?> parentOf)
    {
        var index = await _options.World().CurrentAsync();
        var active = ctx.Selection.Current.Active;
        var at = active is null ? null : index.EntityOf(active);
        var parent = at.HasValue ? parentOf(index, at.Value) : null;
        var there = _copied.Where(id => index.EntityOf(id).HasValue).ToList();
        if (there.Count == 0)
            throw new InvalidOperationException("None of the copied Entities are there any more.");

        var copies = await DuplicateAllAsync(ctx, there.Select(static id => (JsonNode)JsonValue.Create(id)).ToList());
        var ops = new JsonArray();
        foreach (var id in copies)
            ops.Add((JsonNode)PlaceOp(JsonValue.Create(id), parent.HasValue ? JsonValue.Create(parent.Value) : null, null));
        await ctx.CallAsync(ctx.World, "world.apply", new JsonObject { ["ops"] = ops });
        ctx.Selection.Set(SelectionOps.Of(copies, comparer: StringComparer.Ordinal));
        return new JsonObject { ["entities"] = JsonUtil.StringArray(copies) };
    }

    private async Task<(double X, double Y, double Z)> MiddleAsync(
        CommandContext ctx,
        EntityIndex index,
        IReadOnlyList<ulong> roots)
    {
        var all = new List<ulong>();
        void Collect(ulong e)
        {
            all.Add(e);
            foreach (var c in index.ChildrenOf(e)) Collect(c);
        }
        foreach (var r in roots) Collect(r);

        var points = new List<(double X, double Y, double Z)>();
        try
        {
            var arr = new JsonArray();
            foreach (var e in all) arr.Add((JsonNode?)JsonValue.Create(e));
            var box = await ctx.CallAsync(ctx.World, "render.bounds", new JsonObject { ["entities"] = arr }) as JsonObject;
            if (box?["min"] is JsonArray mn && mn.Count >= 3 && box["max"] is JsonArray mx && mx.Count >= 3 &&
                JsonNodeHelpers.TryGetDouble(mn[0], out var minX) &&
                JsonNodeHelpers.TryGetDouble(mn[1], out var minY) &&
                JsonNodeHelpers.TryGetDouble(mn[2], out var minZ) &&
                JsonNodeHelpers.TryGetDouble(mx[0], out var maxX) &&
                JsonNodeHelpers.TryGetDouble(mx[1], out var maxY) &&
                JsonNodeHelpers.TryGetDouble(mx[2], out var maxZ))
            {
                points.Add((minX, minY, minZ));
                points.Add((maxX, maxY, maxZ));
            }
        }
        catch (Exception ex)
        {
            // Fall back to the origins of the Entities.
            EditorAsync.ReportIfUnexpected("entity_commands.bounds", ex);
        }

        if (points.Count == 0)
        {
            foreach (var entity in roots)
            {
                if (await _options.World().PlaceAsync(entity) is { } place) points.Add((place[3], place[7], place[11]));
            }
        }

        if (points.Count == 0) return (0.0, 0.0, 0.0);
        return (
            (points.Min(static p => p.X) + points.Max(static p => p.X)) * 0.5,
            (points.Min(static p => p.Y) + points.Max(static p => p.Y)) * 0.5,
            (points.Min(static p => p.Z) + points.Max(static p => p.Z)) * 0.5);
    }

    private static List<ulong> TopMost(EntityIndex index, CommandContext ctx)
    {
        var chosen = new HashSet<ulong>();
        foreach (var id in ctx.Selection.Current.Ids)
        {
            if (index.EntityOf(id) is { } e) chosen.Add(e);
        }
        var result = new List<ulong>();
        foreach (var e in index.Order)
        {
            if (!chosen.Contains(e)) continue;
            var hasAncestor = false;
            for (var a = index.ParentOf(e); a.HasValue; a = index.ParentOf(a.Value))
            {
                if (chosen.Contains(a.Value)) { hasAncestor = true; break; }
            }
            if (!hasAncestor) result.Add(e);
        }
        return result;
    }

    private static JsonObject PlaceOp(JsonNode entity, JsonNode? parent, JsonNode? before) => new()
    {
        ["op"] = "reparent",
        ["entity"] = entity,
        ["parent"] = parent,
        ["before"] = before,
        ["keepWorldTransform"] = true,
    };
}
