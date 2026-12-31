using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Timeline;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor.Inspector;

public sealed partial class InspectorPanel
{
    /// <summary>The name of an Entity in a Cutscene.</summary>
    /// <param name="Component">What it has to have.</param>
    /// <param name="Nobody">What it says without a name.</param>
    private sealed record NameFieldShape(string? Component, Func<MessageCatalog, string>? Nobody = null) : FieldShape;

    /// <summary>A list of names, with commas between them.</summary>
    private sealed record NamesFieldShape : FieldShape;

    private const string TransformComponent = "icicle.Transform";
    /// <summary>For how long a clip blends in and out when the file does not say; as a float it would not be 0.2.</summary>
    private const double CutsceneFadeSeconds = 0.2;

    private static readonly NumberFieldShape Seconds = new(new NumberSpec(Unit: "s", Min: 0.0, Step: 1.0 / TimelineTime.Fps, Decimals: 2));

    private (CutsceneData? Of, JsonObject? Json) _cutsceneJson;

    private JsonObject? CutsceneJson(string path)
    {
        var cutscene = _options.Cutscenes!.Documents.At(path).Doc;
        if (!ReferenceEquals(cutscene, _cutsceneJson.Of)) _cutsceneJson = (cutscene, cutscene is null ? null : CutsceneEditor.ToFields(cutscene));
        return _cutsceneJson.Json;
    }

    /// <summary>The Cutscene without the <paramref name="changed"/> field, when that is empty or has the value which it has anyway.</summary>
    private static CutsceneData ReadCutscene(BoundField changed, JsonObject json)
    {
        var value = GetIn(json, changed.Path);
        var says = !(JsonNodeHelpers.TryGetString(value, out var text) && text.Length == 0) && !JsonNode.DeepEquals(value, changed.Default);
        return CutsceneEditor.FromFields(says ? json : (JsonObject)SetIn(json, changed.Path, null)!);
    }

    /// <summary>The fields of an <c>icicle.Cutscene</c> that say something to an author: whom it gives goes by the names in the file, and how far it is does the Timeline show.</summary>
    private IEnumerable<UiNode> BuildCutsceneFields(BuildContext ctx, JsonObject schema, FieldOwner owner, bool readOnly)
    {
        IReadOnlyList<string> names = _options.Cutscenes is { } cutscenes && cutscenes.Player == owner.Entities[0] ? cutscenes.Data?.Cast ?? [] : [];
        return InspectorSchema.FieldsOf(schema).SelectMany(f => f switch
        {
            { Key: "time" or "told" } => [],
            { Key: "cast", Shape: GroupFieldShape cast } => cast.Fields.Zip(names, (slot, name) => BuildFieldNode(ctx, slot with { Label = name }, owner, [f.Key, slot.Key], readOnly)),
            _ => [BuildFieldNode(ctx, f, owner, [f.Key], readOnly)],
        });
    }

    /// <summary>The cards of a Cutscene: what is selected in it, and what holds for all of it.</summary>
    private IEnumerable<UiNode> BuildCutscene(BuildContext ctx, string path)
    {
        var cutscenes = _options.Cutscenes!;
        var doc = cutscenes.Documents.At(path);
        if (doc.Doc is not { } data)
        {
            if (doc.Error is { } error) yield return Body([Row(Wrong(ctx, "cutscene-error", error))]);
            yield break;
        }
        var m = ctx.Messages;
        var isOpen = cutscenes.Open?.Path == path;
        string? told = null;
        if (isOpen && cutscenes.Selected is [var part])
        {
            told = cutscenes.ProblemOf(m, part);
            var (title, icon) = KindOf(part.List);
            yield return BuildCard(ctx, "cutscene:part", m.Get(title), icon,
                () => [.. PartFields(ctx, path, data, part, readOnly: !doc.Editable), .. told is null ? [] : (UiNode[])[Wrong(ctx, "cutscene-part-problem", told)]],
                menu: null, titleVerbatim: false);
        }
        var problem = isOpen && cutscenes.Problem != told ? cutscenes.Problem : null;
        var owner = new FieldOwner(OwnerKind.Cutscene, path, [], "cutscene");
        yield return BuildCard(ctx, "cutscene:file", _options.Assets.NameOf(path), IconName.Keyframe,
            () =>
            [
                BuildFieldNode(ctx, new("duration", "", null, Seconds), owner, ["duration"], !doc.Editable),
                BuildFieldNode(ctx, new("bars", "", JsonValue.Create(0.0), new NumberFieldShape(new NumberSpec(Min: 0.0, Step: 0.05, Decimals: 2)), m.Get(I18nKeys.InspectorCutsceneBars)), owner, ["bars"], !doc.Editable),
                BuildFieldNode(ctx, new("cast", "", null, new NamesFieldShape(), m.Get(I18nKeys.InspectorCutsceneCast)), owner, ["cast"], !doc.Editable),
                .. problem is null ? [] : (UiNode[])[Wrong(ctx, "cutscene-problem", problem)],
            ],
            menu: null);

        static (string Title, IconName Icon) KindOf(CutsceneList list) => list switch
        {
            CutsceneList.Shots => (I18nKeys.TimelineShot, IconName.Camera),
            CutsceneList.Clips => (I18nKeys.TimelinePlayedClip, IconName.Animation),
            CutsceneList.Sounds => (I18nKeys.TimelineSound, IconName.Audio),
            CutsceneList.Texts => (I18nKeys.TimelineTexts, IconName.Tag),
            CutsceneList.Events => (I18nKeys.TimelineEvent, IconName.Notifications),
            CutsceneList.Keys => (I18nKeys.TimelineKey, IconName.Keyframe),
            _ => (I18nKeys.TimelineFade, IconName.LightDirectional),
        };
    }

    private IEnumerable<UiNode> PartFields(BuildContext ctx, string path, CutsceneData data, CutscenePart part, bool readOnly)
    {
        var list = part.List.ToString().ToLowerInvariant();
        var (at, key) = (part.Index.ToString(CultureInfo.InvariantCulture), part.Key.ToString(CultureInfo.InvariantCulture));
        var owner = new FieldOwner(OwnerKind.Cutscene, path, [], "cutscene");
        UiNode Field(string name, FieldShape shape, JsonNode? by = null) => At(name, shape, by, list, at, name);
        UiNode At(string name, FieldShape shape, JsonNode? by, params string[] place) => BuildFieldNode(ctx, new(name, "", by, shape), owner, place, readOnly);
        UiNode Number(string name, double by, NumberSpec spec) => Field(name, new NumberFieldShape(spec), JsonValue.Create(by));
        UiNode Time(string name, double by) => Field(name, Seconds, JsonValue.Create(by));
        // Without one of its own it is as long as what it plays.
        UiNode Length(CutsceneData whole)
        {
            var (from, to) = CutsceneEditor.SpanOf(whole, part, _options.Cutscenes!.LengthOf);
            return Time("length", Math.Round(to - from, 3));
        }
        // Who is in the Scene is known only of one who plays the Cutscene there.
        FieldShape Who(string component, Func<MessageCatalog, string>? nobody = null) => _options.Cutscenes!.Player is null ? new StringFieldShape() : new NameFieldShape(component, nobody);
        // What means something else here than in the rest of the file.
        UiNode Own(string name, FieldShape shape, params string[] place) => BuildFieldNode(ctx, new(name, "", null, shape), owner with { SchemaId = $"cutscene.{list}" }, place, readOnly);
        static IReadOnlyList<T> With<T>(IReadOnlyList<T> blocks, int index, Func<T, T> change) => [.. blocks.Select((b, i) => i == index ? change(b) : b)];

        return part.List switch
        {
            CutsceneList.Shots =>
            [
                Field("view", Who(CutsceneSession.ShotComponent, static m => m.Get(I18nKeys.TimelineGameCamera))),
                Field("at", Seconds), Time("blend", 0.0), Field("ease", new EnumFieldShape(["smooth", "linear"]), "smooth"),
            ],
            CutsceneList.Clips =>
            [
                Field("who", Who(CutsceneSession.PlayerComponent)), Field("clip", new AssetFieldShape(AnimationCodec.ClipKind.Id)), Field("mark", Who(TransformComponent, static m => m.Get(I18nKeys.InspectorNone))),
                Field("at", Seconds), Length(data with { Clips = With(data.Clips, part.Index, static c => c with { Length = null }) }), Time("from", 0.0),
                Number("speed", 1.0, new NumberSpec(Min: 0.01, Step: 0.05, Decimals: 2)), Field("loop", new BoolFieldShape(), false),
                Time("fadeIn", CutsceneFadeSeconds), Time("fadeOut", CutsceneFadeSeconds),
            ],
            CutsceneList.Sounds =>
            [
                Field("sound", new AssetFieldShape(SoundKind)), Own("who", Who(TransformComponent, static m => m.Get(I18nKeys.InspectorCutsceneEverywhere)), list, at, "who"),
                Field("at", Seconds), Length(data with { Sounds = With(data.Sounds, part.Index, static s => s with { Length = null }) }), Field("loop", new BoolFieldShape(), false),
                Number("gain", 1.0, new NumberSpec(Min: 0.0, SoftMax: 2.0, Step: 0.05, Decimals: 2)), Field("bus", new EnumFieldShape([.. CutsceneSound.Buses]), CutsceneSound.DefaultBus),
                Time("fadeIn", 0.0), Time("fadeOut", 0.0),
            ],
            CutsceneList.Texts => [Field("speaker", new StringFieldShape()), Field("text", new StringFieldShape()), Field("at", Seconds), Field("length", Seconds)],
            CutsceneList.Events => [Field("name", new StringFieldShape()), Field("at", Seconds), Field("payload", new StringFieldShape()), Number("value", 0.0, NumberSpec.Default)],
            CutsceneList.Keys => [Field("who", Who(TransformComponent)), At("at", Seconds, null, list, at, "times", key), KeyValue(), .. Interpolation()],
            _ =>
            [
                At("at", Seconds, null, list, "times", key), Own("value", new NumberFieldShape(new NumberSpec(Min: 0.0, Max: 1.0, Step: 0.05, Decimals: 2)), list, "values", key),
                At("color", new ColorFieldShape(Alpha: false, Linear: true), new JsonArray(0.0, 0.0, 0.0), list, "color"),
            ],
        };

        // Those of a spline have tangents, so they cannot be made into others.
        IEnumerable<UiNode> Interpolation() => data.Keys[part.Index].Interpolation == AnimationInterpolation.CubicSpline ? [] :
            [Field("interpolation", new EnumFieldShape([AnimationInterpolation.Linear.ToWireName(), AnimationInterpolation.Step.ToWireName()]), AnimationInterpolation.Linear.ToWireName())];

        // As the Component of the field shows it.
        UiNode KeyValue()
        {
            var keys = data.Keys[part.Index];
            var dot = keys.Path.LastIndexOf('.');
            var (component, name) = (keys.Path[..Math.Max(dot, 0)], keys.Path[(dot + 1)..]);
            var width = CutsceneEditor.WidthOf(keys);
            var field = (_componentSchemas?.GetValueOrDefault(component) is { } schema ? InspectorSchema.FieldsOf(schema).FirstOrDefault(f => f.Key == name) : null)
                ?? new(name, InspectorSchema.Humanize(name), null, width == 1 ? new NumberFieldShape(NumberSpec.Default) : new VectorFieldShape(width, NumberSpec.Default));
            var place = keys.Interpolation == AnimationInterpolation.CubicSpline ? part.Key * 3 + 1 : part.Key;
            return BuildFieldNode(ctx, field with { Default = null }, owner with { SchemaId = component }, [list, at, "values", place.ToString(CultureInfo.InvariantCulture)], readOnly);
        }
    }

    /// <summary>What is wrong, in as many lines as it takes.</summary>
    private static UiNode Wrong(BuildContext ctx, string key, string problem) => new()
    {
        Key = key,
        Style = new UiStyle { Color = ctx.Tokens.Color.Status.Danger, Padding = new Edges(4.0, 0.0, 4.0, 0.0), MinWidth = 0.0 },
        Text = new UiText(problem, EditorControls.TextStyleOf(ctx.Tokens.Type.Caption), Verbatim: true, Wrap: TextWrap.Word),
    };

    /// <summary>Asks for one of <paramref name="names"/>, or for nobody.</summary>
    private async Task PickNameAsync(BoundField bound, IReadOnlyList<string> names, string? current, Func<MessageCatalog, string>? nobody, Func<string?, JsonNode?> encode, string anchor)
    {
        if (Context() is not { } ctx) return;
        var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<string?>(
            Placeholder: static m => m.Get(I18nKeys.CommandsSearchEntities),
            Items: [.. nobody is null ? [] : (QuickPickItem<string?>[])[new(string.Empty, null, nobody)], .. names.Select(static name => new QuickPickItem<string?>(name, name, _ => name, IconName.Entity))],
            ActiveId: current,
            Anchor: anchor));
        if (picked) await EditJsonAsync(bound, bound.Field.Shape, new FieldEdit<JsonNode?>(FieldPhase.Set, _ => encode(value)));
    }
}
