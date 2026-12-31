using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor.Inspector;

/// <summary>The files of the ground: how large it is, and the kinds of plants on it. What is where is painted in the Viewport.</summary>
public sealed partial class InspectorPanel
{
    private const string TerrainComponent = "icicle.Terrain";
    private const string PlantsComponent = "icicle.Plants";
    private const string PlantsKind = "icicle.plants";

    private static readonly ImmutableArray<SchemaField> PlantKindFields = PlantKindSchema();

    private readonly GroundFiles _ground;
    private (PlantField? Of, JsonObject? Json) _plantsJson;

    private IReadOnlyList<UiNode> BuildTerrain(BuildContext ctx, string path)
    {
        var doc = _ground.Terrains.At(path);
        if (doc.Doc is not { } field)
            return doc.Error is null ? [] : [Row(Caption(ctx, "terrain-error", doc.Error, verbatim: true))];
        static string Name(int size) => size.ToString(CultureInfo.InvariantCulture);
        var sizes = new List<DropdownOption>();
        for (var size = TerrainField.SizeStep; size <= TerrainField.MaxSize; size *= 2) sizes.Add(new(Name(size), $"{size} × {size} m"));
        if (!sizes.Exists(option => option.Value == Name(field.Size))) sizes.Add(new(Name(field.Size), $"{field.Size} × {field.Size} m"));
        return
        [
            _options.Fields.Dropdown(ctx, new DropdownFieldSpec(path + "/size", ctx.Messages.Get(I18nKeys.InspectorTerrainSize), FieldValue<string>.Of(Name(field.Size)), sizes, edit =>
            {
                if (edit.Phase == FieldPhase.Cancel) return;
                var size = int.Parse(edit.Apply(Name(field.Size)), CultureInfo.InvariantCulture);
                if (size != field.Size)
                    EditorAsync.Track(_options.Main.Undo.GroupAsync(msg => msg.Get(I18nKeys.InspectorTerrainSize), group => doc.CommitAsync(field.WithSize(size), group)), "inspector.terrain");
            })),
        ];
    }

    /// <summary>The file that the ground of the one selected Entity is in.</summary>
    private string? ShownTerrain() => ShownFile(TerrainComponent, "heights");

    /// <summary>The file that its Plants are painted in.</summary>
    private string? ShownPlants() => ShownFile(PlantsComponent, "paint");

    private string? ShownFile(string component, string field) =>
        Target() is { Ids.Length: 1 } target && _data.GetValueOrDefault(target.Ids[0])?.GetValueOrDefault(component) is JsonObject held &&
        JsonNodeHelpers.TryGetString(held[field], out var reference) && reference.Length > 0 ? _options.Assets.PathOf(reference) : null;

    private JsonObject? PlantsJson(string path)
    {
        var field = _ground.Plants.At(path).Doc;
        if (!ReferenceEquals(field, _plantsJson.Of)) _plantsJson = (field, field is null ? null : KindsJson(field));
        return _plantsJson.Json;
    }

    // Only the kinds: paint goes by their names, and must follow one that gets another.
    private static JsonObject KindsJson(PlantField field) => new() { ["kinds"] = new JsonArray([.. field.Kinds.Select(static kind => kind.ToJson())]) };

    private static PlantField WithKinds(PlantField field, JsonObject json) =>
        field.WithKinds([.. json["kinds"]!.AsArray().Select(static (kind, i) => (PlantKind.Parse(kind, $"kinds[{i}]"), i))]);

    private void ChangePlants(string path, Func<PlantField, PlantField> change)
    {
        var doc = _ground.Plants.At(path);
        if (!doc.HasFile || doc.File is not { } field) return;
        static string Label(MessageCatalog m) => m.Get(I18nKeys.InspectorPlantsEdit);
        try
        {
            var next = change(field);
            EditorAsync.Track(_options.Main.Undo.GroupAsync(Label, group => doc.CommitAsync(next, group)), "inspector.plants");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            Context()?.Toast(EditorToast.Failed(Label, ex.Message));
            Invalidate();
        }
    }

    /// <summary>The kinds of plants of a file, one line for each, which opens.</summary>
    private IReadOnlyList<UiNode> BuildPlants(BuildContext ctx, string path)
    {
        var doc = _ground.Plants.At(path);
        if (doc.Doc is not { } field)
            return doc.Error is null ? [] : [Row(Caption(ctx, "plants-error", doc.Error, verbatim: true))];
        var m = ctx.Messages;
        var rows = new List<UiNode> { ListHead(ctx, "kinds", I18nKeys.InspectorPlantsKinds, anchor => AddPlantsAsync(m, path, anchor)) };
        if (field.Kinds.Count == 0) rows.Add(Row(Caption(ctx, "plants-none", m.Get(I18nKeys.InspectorPlantsNone))));
        for (var i = 0; i < field.Kinds.Count; i++)
        {
            var (number, kind) = (i, field.Kinds[i]);
            var at = number.ToString(CultureInfo.InvariantCulture);
            rows.Add(ListItem(ctx, $"{path}/kinds/{at}", kind.Name, kind.Name, verbatim: true,
            [
                EditorControls.IconButton(ctx.Tokens, new IconButtonSpec("remove", IconName.Remove, new UiTooltip(m.Get(I18nKeys.InspectorPlantsRemove)), Size: ctx.Tokens.Size.ControlSm,
                    OnClick: _ => ChangePlants(path, now => now.WithKinds([.. now.Kinds.Select(static (k, n) => (k, n)).Where(k => k.n != number)])))),
            ],
            () => PlantKindBody(ctx, path, kind, number, at)));
        }
        return rows;
    }

    private List<UiNode> PlantKindBody(BuildContext ctx, string path, PlantKind kind, int number, string at)
    {
        var owner = new FieldOwner(OwnerKind.Plants, path, [], PlantsKind);
        var rows = new List<UiNode>();
        foreach (var field in PlantKindFields)
        {
            // One with a trunk is there however far away the camera is.
            if (field.Key == "mesh" && kind.Shape != PlantShape.Mesh || field.Key == "range" && kind.Trunk is not null) continue;
            if (field.Key != "trunk")
            {
                rows.Add(BuildFieldNode(ctx, field, owner, ["kinds", at, field.Key], readOnly: false));
                continue;
            }
            rows.Add(_options.Fields.Checkbox(ctx, new FieldSpec<bool>($"{path}/kinds/{at}/solid", InspectorSchema.FieldLabel(PlantsKind, field, ctx.Messages, out _), kind.Trunk is not null, edit =>
            {
                if (edit.Phase == FieldPhase.Cancel) return;
                var solid = edit.Apply(kind.Trunk is not null);
                ChangePlants(path, now => now.WithKinds([.. now.Kinds.Select((k, n) => (n == number ? k with { Trunk = solid ? k.Trunk ?? new TrunkShape(0.2f, 2f) : null } : k, n))]));
            })));
            if (kind.Trunk is null) continue;
            foreach (var part in ((GroupFieldShape)field.Shape).Fields) rows.Add(BuildFieldNode(ctx, part, owner, ["kinds", at, field.Key, part.Key], readOnly: false));
        }
        return rows;
    }

    private async Task AddPlantsAsync(MessageCatalog messages, string path, string anchor)
    {
        if (Context() is not { } ctx) return;
        var names = Enum.GetValues<PlantShape>();
        var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
            static m => m.Get(I18nKeys.InspectorPlantsSearch),
            [.. names.Select(static shape => new QuickPickItem<string>(shape.ToString(), shape.ToString(), m => ShapeName(m, shape)))], Anchor: anchor));
        if (!picked) return;
        var shape = Enum.Parse<PlantShape>(value!);
        ChangePlants(path, field =>
        {
            var word = ShapeName(messages, shape);
            var free = Enumerable.Range(1, field.Kinds.Count + 1).Select(n => n == 1 ? word : $"{word} {n}").First(name => field.Kinds.All(kind => kind.Name != name));
            _openGroups.Add($"{path}/kinds/{field.Kinds.Count}");
            return field.WithKinds([.. field.Kinds.Select(static (kind, i) => (kind, i)), (GroundFiles.KindOf(shape, free), -1)]);
        });
    }

    internal static string ShapeName(MessageCatalog m, PlantShape shape) => InspectorSchema.ValueLabel(PlantsKind, shape.ToString().ToLowerInvariant(), m, out _);

    private static ImmutableArray<SchemaField> PlantKindSchema()
    {
        var usual = new PlantKind();
        static SchemaField Of(string key, FieldShape shape, JsonNode? usual) => new(key, key, usual, shape);
        static NumberFieldShape Number(double min, double max, double step, string? unit = null, double? softMax = null) => new(new NumberSpec(Unit: unit, Min: min, Max: max, Step: step, SoftMax: softMax));
        static NumberFieldShape Height(double noLimit) => new(new NumberSpec(Unit: "m", Min: -TerrainField.MaxHeight, Max: TerrainField.MaxHeight, Step: 0.1, NoLimit: noLimit));
        return
        [
            Of("name", new StringFieldShape(), ""),
            Of("shape", new EnumFieldShape([.. Enum.GetNames<PlantShape>().Select(static name => name.ToLowerInvariant())]), "grass"),
            Of("mesh", new AssetFieldShape("icicle.mesh"), ""),
            Of("material", new AssetFieldShape("icicle.material"), ""),
            Of("perSquareMeter", Number(0.0001, 100, 0.1, softMax: 30), usual.PerSquareMeter),
            Of("minSize", Number(0.01, 100, 0.01, softMax: 3), usual.MinSize),
            Of("maxSize", Number(0.01, 100, 0.01, softMax: 3), usual.MaxSize),
            Of("range", Number(1, 2000, 1, "m", softMax: 300), usual.Range),
            Of("shadow", new BoolFieldShape(), false),
            Of("align", Number(0, 1, 0.01), usual.Align),
            Of("maxSlope", InspectorSchema.NumberShape(new(Unit: "rad", Min: 0, Max: 1.5708)), usual.MaxSlope),
            Of("minHeight", Height(noLimit: usual.MinHeight), usual.MinHeight),
            Of("maxHeight", Height(noLimit: usual.MaxHeight), usual.MaxHeight),
            Of("trunk", new GroupFieldShape([Of("radius", Number(0.01, 100, 0.01, "m"), 0.2), Of("height", Number(0.01, 100, 0.01, "m"), 2.0)]), null),
        ];
    }
}
