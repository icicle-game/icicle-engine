using System.Text.Json.Nodes;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.UI.Icons;

namespace Icicle.Editor.Dnd;

public sealed record DndCommandOptions(
    AppSession Main,
    AssetCatalogue Assets,
    Func<Task<EntityIndex>> Index);

/// <summary>Registers the pointer-free drag-and-drop command equivalents: <c>assets.place</c>, <c>assets.apply-material</c>, <c>entity.move-to</c>.</summary>
public static class DndCommands
{
    public static void Register(EditorCommandRegistry registry, DndCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);

        static JsonObject EntityRefSchema(bool allowNull)
        {
            var branches = new JsonArray(
                (JsonNode)JsonSchemaValidator.StringSchema(),
                (JsonNode)JsonSchemaValidator.IntegerSchema());
            if (allowNull) branches.Add((JsonNode)new JsonObject { ["type"] = "null" });
            return new JsonObject { ["anyOf"] = branches };
        }

        registry.Register(new EditorCommand(
            Id: "assets.place",
            Title: static m => m.Get(I18nKeys.DndPlaceAsset),
            Run: async (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                var path = obj["path"]!.GetValue<string>();
                double x = 0.0, y = 0.0, z = 0.0;
                if (obj["at"] is JsonArray atArr)
                {
                    if (atArr.Count > 0 && JsonNodeHelpers.TryGetDouble(atArr[0], out var ax)) x = ax;
                    if (atArr.Count > 1 && JsonNodeHelpers.TryGetDouble(atArr[1], out var ay)) y = ay;
                    if (atArr.Count > 2 && JsonNodeHelpers.TryGetDouble(atArr[2], out var az)) z = az;
                }

                await options.Assets.PullAsync();
                var asset = options.Assets.AssetOf(path);
                var components = asset is null ? null : DropRecipes.Build(asset.Kind, asset.Path, x, y, z);
                if (asset is null || components is null)
                {
                    var of = asset is null ? string.Empty : $", an Asset of kind {asset.Kind},";
                    throw new InvalidOperationException($"No Drop Recipe places \"{path}\"{of}; scenes, meshes and effects place.");
                }

                var (stem, _) = options.Assets.Split(Paths.BaseName(Paths.FileOf(asset.Path)));
                var sceneId = await DropRecipes.UniqueSceneIdAsync(stem, async id =>
                {
                    try
                    {
                        await options.Main.CallAsync("world.get_components", new JsonObject
                        {
                            ["entity"] = id,
                            ["components"] = new JsonArray(),
                        });
                        return true;
                    }
                    catch (Exception ex)
                    {
                        EditorAsync.ReportIfUnexpected("dnd.probe", ex);
                        return false;
                    }
                });

                var ops = new JsonArray(
                    (JsonNode)new JsonObject
                    {
                        ["op"] = "spawn",
                        ["sceneId"] = sceneId,
                        ["components"] = components,
                    });
                if (obj.ContainsKey("parent") || obj.ContainsKey("before"))
                {
                    ops.Add((JsonNode)new JsonObject
                    {
                        ["op"] = "reparent",
                        ["entity"] = sceneId,
                        ["parent"] = obj["parent"]?.DeepClone(),
                        ["before"] = obj["before"]?.DeepClone(),
                        ["keepWorldTransform"] = false,
                    });
                }

                var applied = await ctx.CallAsync(options.Main.Id, "world.apply", new JsonObject { ["ops"] = ops }) as JsonObject;
                ctx.Selection.Set(SelectionOps.Of([sceneId], comparer: StringComparer.Ordinal));
                var entityNode = applied?["results"] is JsonArray res && res.Count > 0 && res[0] is JsonObject r0
                    ? r0["entity"]?.DeepClone()
                    : null;
                return new JsonObject
                {
                    ["entity"] = entityNode,
                    ["sceneId"] = sceneId,
                };
            })
        {
            Icon = IconName.Add,
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["path"] = JsonSchemaValidator.StringSchema(),
                    ["at"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.NumberSchema()),
                    ["parent"] = EntityRefSchema(allowNull: true),
                    ["before"] = EntityRefSchema(allowNull: true),
                },
                required: ["path"]),
            Enabled = ctx => string.Equals(ctx.World, options.Main.Id, StringComparison.Ordinal)
                ? null
                : static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying),
        });

        registry.Register(new EditorCommand(
            Id: "assets.apply-material",
            Title: static m => m.Get(I18nKeys.DndApplyMaterial),
            Run: async (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                var path = obj["path"]!.GetValue<string>();
                var entityNode = obj["entity"]!;
                var entityText = JsonNodeHelpers.AsDisplayString(entityNode);

                await options.Assets.PullAsync();
                var asset = options.Assets.AssetOf(path);
                if (asset?.Kind != "icicle.material")
                    throw new InvalidOperationException($"\"{path}\" is no Material; only a Material draws an object.");

                var read = await options.Main.CallAsync("world.get_components", new JsonObject
                {
                    ["entity"] = entityNode.DeepClone(),
                    ["components"] = new JsonArray((JsonNode?)JsonValue.Create("icicle.MeshRenderer")),
                }) as JsonObject;
                if (read?["components"] is not JsonObject comps || !comps.ContainsKey("icicle.MeshRenderer"))
                    throw new InvalidOperationException($"\"{entityText}\" has no MeshRenderer for a Material to draw.");

                var entityNum = WorldCache.ReadEntity(read["entity"]);
                var idx = await options.Index();
                if (idx.Promoted(entityNum) != entityNum)
                {
                    throw new InvalidOperationException(
                        $"\"{entityText}\" is part of a Scene Instance, which its Scene rebuilds on reload; apply the Material in that Scene.");
                }

                await ctx.CallAsync(options.Main.Id, "world.apply", new JsonObject
                {
                    ["ops"] = new JsonArray((JsonNode)new JsonObject
                    {
                        ["op"] = "mutate",
                        ["entity"] = entityNode.DeepClone(),
                        ["components"] = new JsonObject
                        {
                            ["icicle.MeshRenderer"] = new JsonObject
                            {
                                ["material"] = $"icicle.material:{asset.Path}",
                            },
                        },
                    }),
                });
                if (JsonNodeHelpers.TryGetString(read["sceneId"], out var sid))
                    ctx.Selection.Set(SelectionOps.Of([sid], comparer: StringComparer.Ordinal));
                return null;
            })
        {
            Icon = IconName.Material,
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["path"] = JsonSchemaValidator.StringSchema(),
                    ["entity"] = EntityRefSchema(allowNull: false),
                },
                required: ["path", "entity"]),
            Enabled = ctx => string.Equals(ctx.World, options.Main.Id, StringComparison.Ordinal)
                ? null
                : static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying),
        });

        registry.Register(new EditorCommand(
            Id: "entity.move-to",
            Title: static m => m.Get(I18nKeys.DndMoveTo),
            Run: async (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                var parent = obj["parent"]?.DeepClone();
                var before = obj["before"]?.DeepClone();
                var keepWorld = !JsonNodeHelpers.TryGetBool(obj["keepWorldTransform"], out var kw) || kw;

                var idx = await options.Index();
                var orderMap = new Dictionary<string, int>(idx.Order.Length, StringComparer.Ordinal);
                for (var i = 0; i < idx.Order.Length; i++)
                    orderMap[idx.IdOf(idx.Order[i])] = i;
                var ordered = ctx.Selection.Current.Ids
                    .OrderBy(id => orderMap.TryGetValue(id, out var pos) ? pos : int.MaxValue)
                    .ToArray();

                var ops = new JsonArray();
                foreach (var entity in ordered)
                {
                    ops.Add((JsonNode)new JsonObject
                    {
                        ["op"] = "reparent",
                        ["entity"] = entity,
                        ["parent"] = parent?.DeepClone(),
                        ["before"] = before?.DeepClone(),
                        ["keepWorldTransform"] = keepWorld,
                    });
                }
                await ctx.CallAsync(ctx.World, "world.apply", new JsonObject { ["ops"] = ops });
                return null;
            })
        {
            Icon = IconName.Hierarchy,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["parent"] = EntityRefSchema(allowNull: true),
                    ["before"] = EntityRefSchema(allowNull: true),
                    ["keepWorldTransform"] = JsonSchemaValidator.BoolSchema(),
                },
                required: ["parent"]),
            Enabled = ctx => ctx.Selection.Current.Count > 0
                ? null
                : static m => m.Get(I18nKeys.CommandsRequiresSelection),
            Ask = async ctx =>
            {
                var idx = await options.Index();
                var selected = new HashSet<string>(ctx.Selection.Current.Ids, StringComparer.Ordinal);
                var items = new List<QuickPickItem<JsonObject>>
                {
                    new(string.Empty, new JsonObject { ["parent"] = null }, static m => m.Get(I18nKeys.DndSceneRoot), IconName.Scene),
                };
                foreach (var id in idx.Selectable)
                {
                    if (!selected.Contains(id))
                        items.Add(new QuickPickItem<JsonObject>(id, new JsonObject { ["parent"] = id }, _ => id, IconName.Entity));
                }
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.DndSearchParents),
                    Items: items));
                return picked && value is not null ? (true, value) : (false, null);
            },
        });
    }
}
