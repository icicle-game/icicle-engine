using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Dnd;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.Editor.Viewport;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor.Timeline;

// The commands of a Cutscene.
public sealed partial class TimelinePanel
{
    /// <summary>For how many seconds something new is on.</summary>
    private const float NewSeconds = 2f;

    private static readonly MenuEntry[] AddEntries =
    [
        new MenuCommand("timeline.add-shot"), new MenuCommand("timeline.add-clip"), new MenuCommand("timeline.add-sound"), new MenuCommand("timeline.add-text"),
        MenuEntry.Separator,
        new MenuCommand("timeline.add-event"), new MenuCommand("timeline.add-keys"), new MenuCommand("timeline.add-fade"),
    ];

    private UiNode BuildAddMenu(BuildContext ctx)
    {
        var name = ctx.Messages.Get(I18nKeys.TimelineAdd);
        return Chip(ctx, "add", IconName.Add, name, name, new UiTooltip(name), _addMenu);
    }

    private Func<MessageCatalog, string>? NeedsCutscene() =>
        Cutscenes.Open is { Editable: true, HasFile: true } ? null : static m => m.Get(I18nKeys.TimelineNoCutsceneShown);

    private Func<MessageCatalog, string>? NeedsSelected() =>
        (Cutscenes.IsOpen ? Cutscenes.Selected.IsEmpty : _selected.IsEmpty) ? Cutscenes.IsOpen ? static m => m.Get(I18nKeys.TimelineNoneSelected) : static m => m.Get(I18nKeys.TimelineNoKeys) : null;

    /// <summary>Writes a change of the Cutscene and selects what it gives.</summary>
    private async Task CommitAsync(Func<CutsceneData, ImmutableArray<CutscenePart>, (CutsceneData Next, ImmutableArray<CutscenePart> Parts)> change, IUndoRecorder group)
    {
        if (Cutscenes.Open is not { File: { } file } open) return;
        var (next, parts) = change(file, Cutscenes.Selected);
        var written = open.CommitAsync(next, group, new CommitOptions(Rejects: true));
        Cutscenes.Select(parts);
        await written;
    }

    /// <summary>Where a key goes: into the fields and the fade that are selected, or else into all of them.</summary>
    private CutscenePart[] KeyedParts()
    {
        if (Cutscenes.Data is not { } data) return [];
        CutscenePart[] selected = [.. Cutscenes.Selected.Where(static part => part.List >= CutsceneList.Keys)];
        return selected.Length > 0 ? selected : [.. CutsceneRows.Where(static row => row.List >= CutsceneList.Keys).Select(row => PartsOf(data, row).First())];
    }

    private Task AddCutsceneKeysAsync(IUndoRecorder group)
    {
        var parts = KeyedParts();
        // The only field of the engine that is a rotation and can have keys.
        return CommitAsync((cutscene, selected) => (CutsceneEditor.AddKeys(cutscene, parts, _time, static path => path.EndsWith(".rotation", StringComparison.Ordinal)), selected), group);
    }

    private void RegisterCutscene(EditorCommandRegistry commands)
    {
        commands.Register(new EditorCommand("timeline.open", static m => m.Get(I18nKeys.CommandsTimelineOpen), async (ctx, args) =>
        {
            var path = args!["path"]!.GetValue<string>();
            if (await Cutscenes.PlayerOfAsync(path) is { } player)
            {
                ctx.Selection.Set(SelectionOps.Of([player], player, StringComparer.Ordinal));
                _follow.Refresh();
            }
            else
            {
                if (_posed) await EndPreviewAsync();
                ShowClip(null);
                _openedOver = _options.Selection().Active;
                Cutscenes.ShowFile(path);
            }
            await commands.RunAsync("panel.focus.timeline", null, ctx.Source, interactive: false);
            return null;
        })
        {
            Icon = IconName.FolderOpen,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["path"] = JsonSchemaValidator.StringSchema() }, required: ["path"]),
            Enabled = _ => _options.Assets.Items(CutsceneData.KindId).Count > 0 ? null : static m => m.Get(I18nKeys.TimelineNoCutsceneFile),
            Ask = async ctx =>
            {
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(static m => m.Get(I18nKeys.CommandsTimelineOpen), _options.Assets.Items(CutsceneData.KindId), ActiveId: Cutscenes.Open?.Path));
                return (picked && value is not null, value);
            },
        });

        commands.Register(new EditorCommand("timeline.look-through", static m => m.Get(I18nKeys.CommandsTimelineLookThrough), (_, _) =>
        {
            Cutscenes.Through = !Cutscenes.Through;
            if (Cutscenes.Through) RequestPose();
            return Task.FromResult<JsonNode?>(null);
        })
        {
            Icon = IconName.Visible,
            Checked = _ => Cutscenes.Through,
            Enabled = _ => NeedsStop() ?? NeedsCutscene() ??
                (Cutscenes.Player is null ? static m => m.Get(I18nKeys.TimelineNoPlayerOfCutscene) : Cutscenes.Problem is { } problem && !Cutscenes.Through ? _ => problem : null),
        });

        commands.Register(new EditorCommand("timeline.stop", static m => m.Get(I18nKeys.CommandsTimelineStop), async (_, _) =>
        {
            await EndCutscenePreviewAsync();
            return null;
        })
        {
            Icon = IconName.Stop,
            Enabled = _ => Cutscenes.IsPreviewed ? null : static m => m.Get(I18nKeys.TimelineNotPreviewed),
        });

        commands.Register(new EditorCommand("timeline.duplicate", static m => m.Get(I18nKeys.CommandsTimelineDuplicate), async (ctx, _) =>
        {
            await CommitAsync((cutscene, parts) => CutsceneEditor.Duplicate(cutscene, parts, Cutscenes.LengthOf), ctx.Group);
            return null;
        })
        {
            Icon = IconName.Duplicate,
            Enabled = _ => NeedsCutscene() ?? (Cutscenes.Selected.Any(static part => part.List < CutsceneList.Keys) ? null : static m => m.Get(I18nKeys.TimelineNoneSelected)),
        });

        Add(commands, "timeline.add-shot", static m => m.Get(I18nKeys.CommandsTimelineAddShot), IconName.Camera,
            new() { ["view"] = JsonSchemaValidator.StringSchema(), ["new"] = JsonSchemaValidator.BoolSchema() },
            async ctx =>
            {
                var shots = Names(Cutscenes.Names(CutsceneSession.ShotComponent), "view", IconName.Camera);
                QuickPickItem<JsonObject>[] items =
                [
                    new("new", new JsonObject { ["new"] = true }, static m => m.Get(I18nKeys.TimelineNewShot), IconName.Add, DisabledReason: _options.Play.Playing ? static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying) : null),
                    .. shots,
                    new("game", new JsonObject(), static m => m.Get(I18nKeys.TimelineGameCamera), IconName.Game),
                ];
                return await PickAsync(ctx, static m => m.Get(I18nKeys.CommandsTimelineAddShot), items);
            },
            async (ctx, args, at) =>
            {
                var view = Text(args, "view");
                if (JsonNodeHelpers.TryGetBool(args["new"], out var isNew) && isNew) view = await SpawnShotAsync(ctx);
                return cutscene =>
                {
                    // A second shot from the same moment on is meant to come after what there is.
                    if (cutscene.Shots.Any(shot => shot.At == at)) at = (float)TimelineTime.Snap(cutscene.Shots[^1].At + NewSeconds);
                    return (
                        cutscene with { Shots = [.. cutscene.Shots, new CutsceneShot(at, view)], Duration = at < cutscene.Duration ? cutscene.Duration : at + NewSeconds },
                        new CutscenePart(CutsceneList.Shots, cutscene.Shots.Count));
                };
            });

        Add(commands, "timeline.add-clip", static m => m.Get(I18nKeys.CommandsTimelineAddClip), IconName.Animation,
            new() { ["who"] = JsonSchemaValidator.StringSchema(), ["clip"] = JsonSchemaValidator.StringSchema() },
            async ctx =>
            {
                if (await PickWhoAsync(ctx, CutsceneSession.PlayerComponent) is not { } who) return null;
                var picked = await PickAsync(ctx, static m => m.Get(I18nKeys.CommandsSearchClips), RefItems(await _options.Assets.RefsOfAsync(ClipKind), "clip"));
                if (picked is not null) picked["who"] = who;
                return picked;
            },
            async (ctx, args, at) =>
            {
                var who = Text(args, "who") ?? (ctx.Interactive ? await PickWhoAsync(ctx, CutsceneSession.PlayerComponent) : throw IcicleError.InvalidParams("who", "names nobody"));
                if (who is null) return null;
                var clip = new CutsceneClip(at, who, Needs(args, "clip"));
                return cutscene => (cutscene with { Clips = [.. cutscene.Clips, clip] }, new CutscenePart(CutsceneList.Clips, cutscene.Clips.Count));
            });

        Add(commands, "timeline.add-sound", static m => m.Get(I18nKeys.CommandsTimelineAddSound), IconName.Audio,
            new() { ["sound"] = JsonSchemaValidator.StringSchema(), ["who"] = JsonSchemaValidator.StringSchema() },
            async ctx => await PickAsync(ctx, static m => m.Get(I18nKeys.CommandsSearchSounds), RefItems(await _options.Assets.RefsOfAsync(CutsceneSession.SoundKind), "sound")),
            (_, args, at) => Made(cutscene => (
                cutscene with { Sounds = [.. cutscene.Sounds, new CutsceneSound(at, Needs(args, "sound"), Text(args, "who"))] }, new CutscenePart(CutsceneList.Sounds, cutscene.Sounds.Count))));

        Add(commands, "timeline.add-text", static m => m.Get(I18nKeys.CommandsTimelineAddText), IconName.Tag,
            new() { ["text"] = JsonSchemaValidator.StringSchema(), ["speaker"] = JsonSchemaValidator.StringSchema() },
            async ctx => await AskAsync(ctx, static m => m.Get(I18nKeys.TimelineWhatIsSaid), "text"),
            (_, args, at) => Made(cutscene =>
            {
                var next = cutscene.Texts.Select(static text => text.At).Where(other => other > at).DefaultIfEmpty(cutscene.Duration).Min();
                return (cutscene with { Texts = [.. cutscene.Texts, new CutsceneText(at, MathF.Min(NewSeconds, next - at), Needs(args, "text"), Text(args, "speaker"))] }, new CutscenePart(CutsceneList.Texts, cutscene.Texts.Count));
            }));

        Add(commands, "timeline.add-event", static m => m.Get(I18nKeys.CommandsTimelineAddEvent), IconName.Notifications,
            new() { ["name"] = JsonSchemaValidator.StringSchema() },
            async ctx => await AskAsync(ctx, static m => m.Get(I18nKeys.TimelineEventName), "name"),
            (_, args, at) => Made(cutscene => (
                cutscene with { Events = [.. cutscene.Events, new CutsceneEventData(at, Needs(args, "name"))] }, new CutscenePart(CutsceneList.Events, cutscene.Events.Count))));

        Add(commands, "timeline.add-keys", static m => m.Get(I18nKeys.CommandsTimelineAddKeys), IconName.Keyframe,
            new() { ["who"] = JsonSchemaValidator.StringSchema(), ["path"] = JsonSchemaValidator.StringSchema() },
            async ctx =>
            {
                if (await PickWhoAsync(ctx, null) is not { } who) return null;
                var fields = await FieldsOfAsync(who);
                var picked = await PickAsync(ctx, static m => m.Get(I18nKeys.CommandsSearchFields), [.. fields.Select(static field =>
                    new QuickPickItem<JsonObject>(
                        field.Path, new JsonObject { ["path"] = field.Path },
                        m => m.Format(I18nKeys.TimelineTrack, ("target", InspectorSchema.ComponentTitle(field.Path[..field.Path.LastIndexOf('.')], m, out _)), ("path", FieldOf(m, field.Path))),
                        Icons.ComponentIcon(field.Path[..field.Path.LastIndexOf('.')])))]);
                if (picked is not null) picked["who"] = who;
                return picked;
            },
            async (_, args, at) =>
            {
                var (who, path) = (Needs(args, "who"), Needs(args, "path"));
                var field = (await FieldsOfAsync(who)).FirstOrDefault(field => field.Path == path);
                if (field.Path is null) throw IcicleError.InvalidParams("path", $"names no field of \"{who}\" that can have keys: \"{path}\"");
                return cutscene => (
                    cutscene with { Keys = [.. cutscene.Keys, new CutsceneKeys(who, path, [at], field.Value, field.Steps ? AnimationInterpolation.Step : AnimationInterpolation.Linear)] },
                    new CutscenePart(CutsceneList.Keys, cutscene.Keys.Count));
            });

        Add(commands, "timeline.add-fade", static m => m.Get(I18nKeys.CommandsTimelineAddFade), IconName.LightDirectional, [], null,
            (_, _, at) => Made(cutscene =>
            {
                // At the start the picture comes out of the black; later it goes there and comes back.
                var fade = at <= 0f ? new CutsceneFade([0f, 1f], [1f, 0f]) : new CutsceneFade([at, at + 0.5f, at + 1f], [0f, 1f, 0f]);
                return (cutscene with { Fade = fade, Duration = MathF.Max(cutscene.Duration, fade.Times[^1]) }, new CutscenePart(CutsceneList.Fade, 0));
            }),
            () => Cutscenes.Data?.Fade is null ? null : static m => m.Get(I18nKeys.TimelineHasFade));
    }

    private static Task<Func<CutsceneData, (CutsceneData, CutscenePart)>?> Made(Func<CutsceneData, (CutsceneData, CutscenePart)> add) =>
        Task.FromResult<Func<CutsceneData, (CutsceneData, CutscenePart)>?>(add);

    /// <summary>A command that puts something new into the Cutscene, at <c>at</c> or at the playhead, and selects it.</summary>
    /// <param name="ask">What the author chooses; null when that is given up.</param>
    /// <param name="make">What to do to the Cutscene at that second, or null for nothing.</param>
    private void Add(
        EditorCommandRegistry commands, string id, Func<MessageCatalog, string> title, IconName icon, Dictionary<string, JsonObject> given,
        Func<CommandContext, Task<JsonObject?>>? ask, Func<CommandContext, JsonObject, float, Task<Func<CutsceneData, (CutsceneData, CutscenePart)>?>> make,
        Func<Func<MessageCatalog, string>?>? needs = null)
    {
        given["at"] = JsonSchemaValidator.NumberSchema();
        commands.Register(new EditorCommand(id, title, async (ctx, args) =>
        {
            var of = args as JsonObject ?? [];
            var at = (float)TimelineTime.Snap(JsonNodeHelpers.TryGetDouble(of["at"], out var second) ? second : _time);
            if (await make(ctx, of, at) is not { } add) return null;
            await CommitAsync((cutscene, _) =>
            {
                // Something has to be seen of what begins where the Cutscene ends so far.
                if (at >= cutscene.Duration) cutscene = cutscene with { Duration = at + NewSeconds };
                var (next, part) = add(cutscene);
                return CutsceneEditor.Added(next, part);
            }, ctx.Group);
            Reveal();
            return null;
        })
        {
            Icon = icon,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(given),
            Ask = ask is null ? null : async ctx => await ask(ctx) is { } chosen ? (true, chosen) : (false, null),
            Enabled = _ => NeedsCutscene() ?? needs?.Invoke(),
        });
    }

    private static string? Text(JsonObject args, string name) => JsonNodeHelpers.TryGetString(args[name], out var text) && text.Length > 0 ? text : null;

    private static string Needs(JsonObject args, string name) => Text(args, name) ?? throw IcicleError.InvalidParams(name, "must be given");

    private static async Task<JsonObject?> PickAsync(CommandContext ctx, Func<MessageCatalog, string> placeholder, IReadOnlyList<QuickPickItem<JsonObject>> items)
    {
        var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(placeholder, items));
        return picked ? value : null;
    }

    private static async Task<JsonObject?> AskAsync(CommandContext ctx, Func<MessageCatalog, string> placeholder, string name) =>
        await ctx.InputBoxAsync(new InputBoxSpec(placeholder)) is { } text && !string.IsNullOrWhiteSpace(text) ? new JsonObject { [name] = text.Trim() } : null;

    private static QuickPickItem<JsonObject>[] Names(IReadOnlyList<string> names, string argument, IconName icon) =>
        [.. names.Select(name => new QuickPickItem<JsonObject>(name, new JsonObject { [argument] = name }, _ => name, icon))];

    private IReadOnlyList<QuickPickItem<JsonObject>> RefItems(IReadOnlyList<string> refs, string argument) =>
        [.. _options.Assets.RefItems(refs).Select(item => item.With(new JsonObject { [argument] = item.Value }))];

    private async Task<string?> PickWhoAsync(CommandContext ctx, string? component) =>
        await PickAsync(ctx, static m => m.Get(I18nKeys.CommandsSearchEntities), Names(Cutscenes.Names(component), "who", IconName.Entity)) is { } picked ? Needs(picked, "who") : null;

    /// <summary>The fields of an Entity that can have keys, with what they are in the Scene.</summary>
    private async Task<IReadOnlyList<(string Path, float[] Value, bool Steps)>> FieldsOfAsync(string who)
    {
        if (Cutscenes.Find(who) is not { } entity) return [];
        var schema = (await _options.Main.OnceAsync("registry.schema"))?["components"] as JsonObject;
        var read = await _options.Main.CallAsync("world.get_components", new JsonObject { ["entity"] = entity });
        var fields = new List<(string, float[], bool)>();
        foreach (var (component, values) in read?["components"] as JsonObject ?? [])
        {
            foreach (var (field, of) in schema?[component]?["properties"] as JsonObject ?? [])
            {
                if (of?["x-icicle"] is not JsonObject hints || hints["animatable"] is null) continue;
                var value = values?[field];
                var numbers = (value as JsonArray ?? [value?.DeepClone()]).Select(static n => JsonNodeHelpers.TryGetDouble(n, out var number) ? (float)number : float.NaN).ToArray();
                if (numbers.Length == 0 || numbers.Any(float.IsNaN)) continue;
                var type = (of["items"] ?? of)["type"]?.GetValue<string>();
                fields.Add(($"{component}.{field}", numbers, hints["discrete"] is not null || type == "integer"));
            }
        }
        return fields;
    }

    /// <summary>Puts a shot where the camera of the Viewport is, with the same view.</summary>
    private async Task<string> SpawnShotAsync(CommandContext ctx)
    {
        if (_options.Camera() is not { } camera) throw new InvalidOperationException("The Viewport shows nothing yet.");
        var index = await _options.Main.CurrentAsync();
        var id = DropRecipes.UniqueSceneId("shot", name => index.EntityOf(name) is not null);
        await ctx.CallAsync(_options.Main.Id, "world.apply", new JsonObject
        {
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "spawn",
                ["sceneId"] = id,
                ["components"] = new JsonObject
                {
                    ["icicle.Transform"] = CameraMath.TransformJson(camera),
                    [CutsceneSession.ShotComponent] = new JsonObject { ["fovY"] = camera.FovY },
                },
            }),
        });
        return id;
    }

    // ---- Drops from Assets ----

    private static UiDropAcceptance? AcceptDrop(UiDragPayload payload, (double X, double Y) at) => DroppedAsset(payload) is null ? null : UiDropEffect.Link;

    private static (string Path, string Kind)? DroppedAsset(UiDragPayload payload) =>
        DragPayloads.AssetsOf(payload) is { Kinds: [ClipKind or CutsceneSession.SoundKind] } dropped ? (dropped.Paths[0], dropped.Kinds[0]) : null;

    private void OnDrop(UiDragPayload payload, (double X, double Y) point, UiDropEffect effect)
    {
        if (_registry is null || DroppedAsset(payload) is not var (path, kind) || _view is not { } v || LaneOrigin() is not { } lane) return;
        var args = new JsonObject
        {
            [kind == ClipKind ? "clip" : "sound"] = _options.Assets.RefOf(kind, path),
            ["at"] = TimelineTime.Snap(TimelineTime.XToTime(v, Math.Max(point.X - lane.X, 0.0))),
        };
        var rows = CutsceneRows;
        // Whom a row is of may have nothing to play a clip with: then it is asked for.
        if (RowAt(point.Y) is >= 0 and var row && row < rows.Length && rows[row].Who is { } who && (kind != ClipKind || Cutscenes.Names(CutsceneSession.PlayerComponent).Contains(who))) args["who"] = who;
        EditorAsync.Track(_registry.RunAsync(kind == ClipKind ? "timeline.add-clip" : "timeline.add-sound", args, CommandSource.Drop, interactive: true), "timeline.drop");
    }
}
