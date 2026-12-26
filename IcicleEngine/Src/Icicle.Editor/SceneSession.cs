using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor;

/// <summary>Persists unsaved scene recovery snapshots (<c>.icicle/editor/recovery.json</c>).</summary>
public interface IRecoveryStore
{
    Task<string?> ReadAsync();
    Task WriteAsync(string text);
    Task RemoveAsync();
}

/// <summary>Minimal summary of an indexed project asset.</summary>
public sealed record AssetEntrySummary(string Path, string Kind);

/// <summary>Visual presentation metadata (icon and accent color) for an Asset Kind.</summary>
public sealed record AssetKindLook(IconName Icon, UiColor Color, string Label);

/// <summary>Display name and optional disambiguating folder for an asset reference.</summary>
public sealed record ShownAsset(string Name, Func<MessageCatalog, string>? Folder = null, bool Missing = false);

/// <summary>Read/index seam consumed by sessions, drag-and-drop, and reference pickers.</summary>
public interface IAssetCatalogue
{
    Task PullAsync();
    string? RefOf(string kind, string path);
    string? PathOf(string reference);
    string NameOf(string path);
    string? IdOf(string path);
    (string Stem, string Extension) Split(string path);
    ShownAsset Shown(string reference);
    AssetEntrySummary? AssetOf(string path);
    AssetKindLook LookOf(string kind, DesignTokens? tokens = null);
    IReadOnlyList<QuickPickItem<JsonObject>> Items(string kind);
    void OnChanged(Action listener);
}

public sealed record SceneHeaderSummary(
    string Project,
    Func<MessageCatalog, string> Scene,
    IReadOnlyList<string> Data,
    bool Dirty);

public sealed record SceneSessionOptions(
    string? Project,
    Func<IRecoveryStore?> Recovery,
    AppCall Call,
    IAssetCatalogue Assets,
    UndoStack Undo,
    Func<Task> CancelGestures,
    ISelectionStore Selection,
    Action<EditorToast> Toast,
    Action Rebuild,
    Func<string?>? StartedFrom = null,
    Func<string?>? GetProject = null);

/// <summary>
/// Tracks the active project and scene in <c>main</c>, dirty detection against <see cref="UndoStack.Position"/>,
/// 2 s automatic recovery writes, external asset moves, and the seven <c>scene.*</c> commands.
/// </summary>
public sealed partial class SceneSession
{
    public const string SceneKind = "icicle.scene";
    public const double RecoveryIntervalMs = 2000.0;

    [GeneratedRegex(@"/(\./)+", RegexOptions.CultureInvariant)]
    private static partial Regex DotSegmentRegex();

    private sealed record OpenScene(string? Path, string? Ref, int SavedPosition);

    private readonly SceneSessionOptions _options;
    private string? _assetsDir;
    private OpenScene? _scene;
    private string? _pendingRecovery;
    private int? _recoveredPosition;
    private double _lastWrite = double.NegativeInfinity;
    private bool _writing;

    public SceneSession(SceneSessionOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Assets.OnChanged(() =>
        {
            if (_scene?.Path is null) return;
            var moved = _scene.Ref is null ? null : _options.Assets.PathOf(_scene.Ref);
            _scene = MakeScene(moved ?? _scene.Path, _scene.SavedPosition);
            _options.Rebuild();
        });
    }

    private string? CurrentProject => _options.GetProject is not null ? _options.GetProject() : _options.Project;

    public bool IsDirty => _scene is not null && _options.Undo.Position != _scene.SavedPosition;
    public bool RecoveryPending => _pendingRecovery is not null;

    public (EditorProjectState? Project, EditorSceneState? Scene) State() => (
        CurrentProject is { } project && _assetsDir is not null
            ? new EditorProjectState(project, Paths.BaseName(project))
            : null,
        _assetsDir is not null && _scene is not null
            ? new EditorSceneState(_scene.Path, IsDirty)
            : null);

    public SceneHeaderSummary? View()
    {
        if (CurrentProject is not { } project || _assetsDir is null) return null;
        var data = new List<string>(2);
        if (_scene?.Path is { } p)
        {
            data.Add(p);
            if (_options.Assets.IdOf(p) is { } id) data.Add(id);
        }
        return new SceneHeaderSummary(
            Project: Paths.BaseName(project),
            Scene: msg =>
            {
                var folder = _scene?.Ref is not null ? _options.Assets.Shown(_scene.Ref).Folder?.Invoke(msg) : null;
                var name = ShownName(msg);
                return folder is not null ? msg.Format(I18nKeys.AssetsInFolder, ("name", name), ("folder", folder)) : name;
            },
            Data: data,
            Dirty: IsDirty);
    }

    public string? Name(MessageCatalog msg) =>
        CurrentProject is not null && _assetsDir is not null ? ShownName(msg) : null;

    public (bool ProjectOpen, bool SceneOpen, bool SceneDirty) ContextKeys() =>
        (_assetsDir is not null, true, IsDirty);

    public Task<bool> ConfirmAsync(CommandContext ctx) => GoOnAsync(ctx, offerSave: true);

    public async Task StartAsync()
    {
        _assetsDir = null;
        _scene = null;
        _pendingRecovery = null;
        _recoveredPosition = null;
        if (CurrentProject is not { } project)
        {
            _options.Rebuild();
            return;
        }
        try
        {
            var manifest = await _options.Call("host.project") as JsonObject;
            var nested = manifest?["manifest"] as JsonObject;
            if (manifest is null ||
                (!JsonNodeHelpers.TryGetString(manifest["assets"], out var dir) &&
                 !JsonNodeHelpers.TryGetString(nested?["assets"], out dir)))
            {
                return;
            }
            _assetsDir = dir;
            try { await _options.Assets.PullAsync(); }
            catch (Exception ex) { EditorAsync.ReportIfUnexpected("scene.assets_pull", ex); }
            var startScene = JsonNodeHelpers.TryGetString(manifest["startScenePath"], out var sp) ||
                             JsonNodeHelpers.TryGetString(manifest["startScene"], out sp)
                ? sp
                : null;
            var initial = ProjectPathOf(_options.StartedFrom?.Invoke(), project) ?? startScene;
            _scene = MakeScene(initial, _options.Undo.Position);
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("scene.start", ex);
            return;
        }

        if (_options.Recovery() is { } recovery)
        {
            try { _pendingRecovery = await recovery.ReadAsync(); }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpectedParseOrIo("scene.recovery_read", ex);
                _pendingRecovery = null;
            }
        }
        if (_pendingRecovery is not null)
        {
            _options.Toast(new EditorToast(
                ToastKind.Info,
                static m => m.Get(I18nKeys.CommandsRecovered),
                Actions: ["scene.restore-recovery", "scene.discard-recovery"]));
        }
        _options.Rebuild();
    }

    /// <summary>When <see cref="Frame"/> next writes recovery, or <see cref="double.PositiveInfinity"/> while nothing waits.</summary>
    public double NextRecoveryAt =>
        _options.Recovery() is null || _writing || !IsDirty || _recoveredPosition == _options.Undo.Position
            ? double.PositiveInfinity
            : _lastWrite + RecoveryIntervalMs;

    /// <summary>Once per frame: saves a recovery snapshot when the scene has unwritten changes at most every 2 s.</summary>
    public void Frame(double now)
    {
        if (now < NextRecoveryAt) return;
        _writing = true;
        _lastWrite = now;
        var at = _options.Undo.Position;
        EditorAsync.Track(WriteRecoveryAsync(at), "scene.recovery_write");
    }

    public static bool IsValidScenePath(string path) =>
        path.EndsWith(AssetSuffixes.Scene, StringComparison.OrdinalIgnoreCase) &&
        !path.StartsWith('/') &&
        !path.Contains('\\', StringComparison.Ordinal) &&
        !path.Split('/').Contains("..", StringComparer.Ordinal);

    public void Register(EditorCommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        Func<MessageCatalog, string>? NeedsProject(CommandContext _) =>
            _assetsDir is null ? static m => m.Get(I18nKeys.CommandsRequiresProject) : null;
        Func<MessageCatalog, string>? NeedsChanges(CommandContext ctx) =>
            NeedsProject(ctx) ?? (IsDirty && _scene?.Path is not null ? null : static m => m.Get(I18nKeys.CommandsRequiresChanges));

        var badPath = $"must be the Asset Path of a {AssetSuffixes.Scene} file, such as assets/scenes/main{AssetSuffixes.Scene}";
        var validatePath = CommandArgs.CheckedProperty("path", p => IsValidScenePath(p) ? null : badPath);
        var validateOptionalPath = CommandArgs.CheckedProperty("path", p => IsValidScenePath(p) ? null : badPath, optional: true);

        registry.Register(new EditorCommand(
            Id: "scene.new",
            Title: static m => m.Get(I18nKeys.CommandsSceneNew),
            Run: async (_, _) =>
            {
                await ReplaceAsync(new JsonObject { ["scene"] = EmptyScene() });
                Loaded(null);
                return null;
            })
        {
            Icon = IconName.Scene,
            Enabled = NeedsProject,
            Ask = async ctx => await GoOnAsync(ctx, offerSave: true) ? (true, new JsonObject()) : (false, null),
        });

        registry.Register(new EditorCommand(
            Id: "scene.open",
            Title: static m => m.Get(I18nKeys.CommandsSceneOpen),
            Run: async (ctx, args) =>
            {
                var path = ((JsonObject)args!)["path"]!.GetValue<string>();
                if (ctx.Interactive && !await GoOnAsync(ctx, offerSave: true)) return null;
                await ReplaceAsync(new JsonObject { ["path"] = path });
                Loaded(path);
                return null;
            })
        {
            Icon = IconName.FolderOpen,
            Enabled = NeedsProject,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject> { ["path"] = JsonSchemaValidator.StringSchema() },
                required: ["path"]),
            CustomArgsValidator = validatePath,
            Ask = async ctx =>
            {
                await _options.Assets.PullAsync();
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsSearchScenes),
                    Items: _options.Assets.Items(SceneKind),
                    ActiveId: _scene?.Path));
                return picked && value is not null ? (true, value) : (false, null);
            },
        });

        registry.Register(new EditorCommand(
            Id: "scene.save",
            Title: static m => m.Get(I18nKeys.CommandsSceneSave),
            Run: async (ctx, args) =>
            {
                var given = args is JsonObject o && JsonNodeHelpers.TryGetString(o["path"], out var gp) ? gp : null;
                var to = given ?? _scene?.Path;
                if (string.IsNullOrEmpty(to))
                    throw new InvalidOperationException("The scene is Untitled; scene.save-as saves it to a path.");
                await SaveAsync(ctx, to);
                return null;
            })
        {
            Icon = IconName.Save,
            Enabled = NeedsProject,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["path"] = JsonSchemaValidator.StringSchema(),
            }),
            CustomArgsValidator = validateOptionalPath,
            Ask = async ctx =>
            {
                if (_scene?.Path is not null) return (true, new JsonObject());
                var given = await AskPathAsync(ctx);
                return given is not null ? (true, new JsonObject { ["path"] = given }) : (false, null);
            },
        });

        registry.Register(new EditorCommand(
            Id: "scene.save-as",
            Title: static m => m.Get(I18nKeys.CommandsSceneSaveAs),
            Run: async (ctx, args) =>
            {
                var to = ((JsonObject)args!)["path"]!.GetValue<string>();
                await SaveAsync(ctx, to);
                return null;
            })
        {
            Enabled = NeedsProject,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject> { ["path"] = JsonSchemaValidator.StringSchema() },
                required: ["path"]),
            CustomArgsValidator = validatePath,
            Ask = async ctx =>
            {
                var given = await AskPathAsync(ctx);
                return given is not null ? (true, new JsonObject { ["path"] = given }) : (false, null);
            },
        });

        registry.Register(new EditorCommand(
            Id: "scene.revert",
            Title: static m => m.Get(I18nKeys.CommandsSceneRevert),
            Run: async (_, _) =>
            {
                var from = _scene!.Path!;
                await ReplaceAsync(new JsonObject { ["path"] = from });
                Loaded(from);
                return null;
            })
        {
            Icon = IconName.Reset,
            Enabled = NeedsChanges,
            Ask = async ctx => await GoOnAsync(ctx, offerSave: false) ? (true, new JsonObject()) : (false, null),
        });

        registry.Register(new EditorCommand(
            Id: "scene.restore-recovery",
            Title: static m => m.Get(I18nKeys.CommandsSceneRestoreRecovery),
            Run: async (_, _) =>
            {
                var parsed = JsonNode.Parse(_pendingRecovery!) as JsonObject
                    ?? throw new InvalidDataException("Recovery snapshot is not a JSON object.");
                await ReplaceAsync(new JsonObject { ["scene"] = parsed });
                _pendingRecovery = null;
                _scene = new OpenScene(null, null, -1);
                _recoveredPosition = _options.Undo.Position;
                _options.Rebuild();
                return null;
            })
        {
            Palette = false,
            Enabled = _ => _pendingRecovery is null ? static m => m.Get(I18nKeys.CommandsRequiresChanges) : null,
        });

        registry.Register(new EditorCommand(
            Id: "scene.discard-recovery",
            Title: static m => m.Get(I18nKeys.CommandsSceneDiscardRecovery),
            Run: async (_, _) =>
            {
                _pendingRecovery = null;
                if (_options.Recovery() is { } recovery) await recovery.RemoveAsync();
                return null;
            })
        {
            Palette = false,
            Enabled = _ => _pendingRecovery is null ? static m => m.Get(I18nKeys.CommandsRequiresChanges) : null,
        });
    }

    private OpenScene MakeScene(string? path, int saved) =>
        new(path, path is null ? null : _options.Assets.RefOf(SceneKind, path), saved);

    private string ShownName(MessageCatalog msg) =>
        _scene?.Path is not null ? _options.Assets.NameOf(_scene.Path) : msg.Get(I18nKeys.ShellUntitledScene);

    private void ForgetRecovery()
    {
        _recoveredPosition = null;
        if (_options.Recovery() is { } rec)
            EditorAsync.Track(rec.RemoveAsync(), "scene.recovery_remove");
    }

    private void Loaded(string? path)
    {
        _scene = MakeScene(path, _options.Undo.Position);
        ForgetRecovery();
        _options.Rebuild();
    }

    private async Task ReplaceAsync(JsonObject parameters)
    {
        await _options.CancelGestures();
        parameters["mode"] = "replace";
        await _options.Call("scene.load", parameters);
        _options.Undo.Clear();
        _options.Selection.Set(SelectionOps.Empty);
    }

    private async Task SaveAsync(CommandContext ctx, string path)
    {
        await _options.Call("scene.save", new JsonObject { ["path"] = path });
        Loaded(path);
        ctx.Status(m => m.Format(I18nKeys.CommandsSavedScene, ("name", _options.Assets.NameOf(path))));
    }

    private async Task<string?> AskPathAsync(CommandContext ctx)
    {
        static string WithSuffix(string text) =>
            text.EndsWith(AssetSuffixes.Scene, StringComparison.OrdinalIgnoreCase) ? text : text + AssetSuffixes.Scene;

        var defaultValue = _scene?.Path is not null
            ? _options.Assets.Split(_scene.Path).Stem
            : $"{_assetsDir}/scenes/untitled";

        var typed = await ctx.InputBoxAsync(new InputBoxSpec(
            Placeholder: static m => m.Get(I18nKeys.CommandsSceneFileName),
            Value: defaultValue,
            Validate: text => IsValidScenePath(WithSuffix(text)) ? null : static m => m.Get(I18nKeys.CommandsSceneFileInvalid)));
        return typed is null ? null : WithSuffix(typed);
    }

    private async Task<bool> GoOnAsync(CommandContext ctx, bool offerSave)
    {
        if (!IsDirty) return true;
        var items = new List<QuickPickItem<bool?>>(3);
        if (offerSave)
            items.Add(new QuickPickItem<bool?>("save", true, static m => m.Get(I18nKeys.CommandsSave)));
        items.Add(new QuickPickItem<bool?>(
            "discard",
            false,
            offerSave ? static m => m.Get(I18nKeys.CommandsDontSave) : static m => m.Get(I18nKeys.CommandsSceneDiscardRecovery)));
        items.Add(new QuickPickItem<bool?>("cancel", null, static m => m.Get(I18nKeys.CommandsCancel)));

        var (picked, choice) = await ctx.QuickPickAsync(new QuickPickSpec<bool?>(
            Placeholder: m => m.Format(I18nKeys.CommandsSceneUnsaved, ("name", ShownName(m))),
            Items: items));
        if (!picked || !choice.HasValue) return false;
        if (!choice.Value) return true;
        var path = _scene?.Path ?? await AskPathAsync(ctx);
        if (path is null) return false;
        await SaveAsync(ctx, path);
        return true;
    }

    private async Task WriteRecoveryAsync(int at)
    {
        try
        {
            var recovery = _options.Recovery();
            var saved = await _options.Call("scene.save", new JsonObject()) as JsonObject;
            // A Project that was left meanwhile keeps no recovery, and the one opened since has another Scene.
            if (saved?["scene"] is { } sceneNode && recovery is not null && ReferenceEquals(recovery, _options.Recovery()))
            {
                await recovery.WriteAsync(JsonUtil.ToCompactJson(sceneNode));
                _recoveredPosition = at;
                if (!IsDirty) ForgetRecovery();
            }
        }
        catch (Exception ex)
        {
            // Ignore recovery write failures.
            EditorAsync.ReportIfUnexpected("scene.recovery_write", ex);
        }
        finally
        {
            _writing = false;
        }
    }

    private static string? ProjectPathOf(string? path, string root)
    {
        if (path is null) return null;
        static string Slashed(string p) => DotSegmentRegex().Replace(p.Replace('\\', '/'), "/");
        var under = Slashed(root).TrimEnd('/') + "/";
        var file = Slashed(path);
        return file.StartsWith(under, StringComparison.Ordinal) ? file[under.Length..] : null;
    }

    private static JsonObject EmptyScene() => new()
    {
        ["format"] = SceneDocument.CurrentFormat,
        ["components"] = new JsonObject(),
        ["entities"] = new JsonArray(),
    };
}
