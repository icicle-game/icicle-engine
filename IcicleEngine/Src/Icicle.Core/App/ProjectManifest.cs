using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>
/// Parsed <c>project.icicle</c> manifest (<c>format = "icicle.project@2"</c>). <see cref="StorageId"/> is
/// <c>settings.storageId</c>, the Project's fixed identity that names its player storage on every host;
/// <see cref="Settings"/> holds the other project-level settings. <see cref="Plugins"/> has one table for each Optional
/// Plugin that is on, with its options.
/// </summary>
public sealed record ProjectManifest(
    string Format,
    string Game,
    string Assets,
    string Code,
    string StorageId,
    string? StartScene = null,
    JsonObject? Settings = null,
    JsonObject? Plugins = null)
{
    public const string CurrentFormat = "icicle.project@2";
    public string AssetsDir => Assets;
    public string CodeDir => Code;

    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["format"] = Format,
            ["game"] = Game,
            ["assets"] = Assets,
            ["code"] = Code,
        };
        if (StartScene is not null) obj["startScene"] = StartScene;
        var settings = Settings is null ? new JsonObject() : (JsonObject)Settings.DeepClone();
        settings["storageId"] = StorageId;
        obj["settings"] = settings;
        if (Plugins is not null) obj["plugins"] = Plugins.DeepClone();
        return obj;
    }
}

public sealed record ProjectInfo(
    ProjectManifest Manifest,
    string? GamePath = null,
    string? StartScenePath = null);

/// <summary>An opened Project resolving manifest references against source files or baked manifest.</summary>
public sealed class OpenedProject
{
    private readonly Func<string, Task<string>> _read;
    private readonly AssetManifest? _packed;
    private readonly Func<IReadOnlyList<string>, IReadOnlyList<string>, Task<IEnumerable<(string Path, string Id)>>>? _ids;

    internal OpenedProject(
        string root,
        ProjectManifest manifest,
        AssetManifest? packed,
        bool baked,
        Func<string, Task<string>> read,
        Func<IReadOnlyList<string>, IReadOnlyList<string>, Task<IEnumerable<(string Path, string Id)>>>? ids)
    {
        Root = root;
        Manifest = manifest;
        _packed = packed;
        Baked = baked;
        _read = read;
        _ids = ids;
    }

    public string Root { get; }
    public ProjectManifest Manifest { get; }
    public bool Baked { get; }

    /// <summary>The same Project as <paramref name="manifest"/> describes it.</summary>
    public OpenedProject With(ProjectManifest manifest) => new(Root, manifest, _packed, Baked, _read, _ids);

    private async Task<List<(string Path, string Id)>> HeldAsync(string reference)
    {
        var target = TargetOf(reference);
        if (!AssetId.IsValid(target) || _ids is null) return [];
        var list = await _ids([Manifest.Assets, Manifest.Code], [AssetSuffixes.Scene]).ConfigureAwait(false);
        return [.. list];
    }

    private async Task<string?> ResolveNowAsync(string reference)
    {
        var held = await HeldAsync(reference).ConfigureAwait(false);
        var direct = ProjectManifestCodec.ProjectFile(reference, held);
        if (direct is not null) return direct;
        string seen;
        try { seen = await _read(AssetIndex.SeenFile).ConfigureAwait(false); }
        catch { seen = string.Empty; }
        return ProjectManifestCodec.ProjectFile(reference, held, seen);
    }

    private Task<string?> TryGamePathAsync() =>
        _packed?.Game is { } g ? Task.FromResult<string?>(g) : ResolveNowAsync(Manifest.Game);

    private Task<string?> TryStartScenePathAsync()
    {
        if (Manifest.StartScene is null) return Task.FromResult<string?>(null);
        if (Baked && _packed is not null)
        {
            var entries = _packed.Ids.Select(static kv => (kv.Key, kv.Value));
            return Task.FromResult(ProjectManifestCodec.ProjectFile(Manifest.StartScene, entries));
        }
        return ResolveNowAsync(Manifest.StartScene);
    }

    public async Task<ProjectInfo> GetInfoAsync() =>
        new(Manifest, await TryGamePathAsync().ConfigureAwait(false), await TryStartScenePathAsync().ConfigureAwait(false));

    public async Task<string> GetGamePathAsync()
    {
        var path = await TryGamePathAsync().ConfigureAwait(false);
        if (path is not null) return path;
        throw await LostErrorAsync("Game", "game", Manifest.Game).ConfigureAwait(false);
    }

    public async Task<string?> GetStartScenePathAsync()
    {
        if (Manifest.StartScene is null) return null;
        var path = await TryStartScenePathAsync().ConfigureAwait(false);
        if (path is not null) return path;
        throw await LostErrorAsync("start Scene", "startScene", Manifest.StartScene).ConfigureAwait(false);
    }

    private async Task<IcicleError> LostErrorAsync(string what, string key, string reference)
    {
        var target = TargetOf(reference);
        var held = await HeldAsync(reference).ConfigureAwait(false);
        var several = held.Where(x => string.Equals(x.Id, target, StringComparison.Ordinal))
            .Select(x => x.Path)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();
        if (several.Length > 0)
        {
            return new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"The {what} \"{reference}\" is several files: {string.Join(", ", several.Select(p => $"\"{p}\""))}.",
                new JsonObject { ["candidates"] = JsonUtil.StringArray(several) },
                hint: "Assign ids with --fix to leave the shortest path its Asset Id and give the others their own.",
                candidates: several);
        }
        var kind = reference[..reference.IndexOf(':')];
        return new IcicleError(
            IcicleErrorCodes.InvalidInput,
            $"The {what} \"{reference}\" names no file: no file has that Asset Id.",
            hint: $"Set {key} in {ProjectManifestCodec.FileName} to \"{kind}:<its path>\", then assign asset ids.");
    }

    private static string TargetOf(string reference) => reference[(reference.IndexOf(':') + 1)..];
}

/// <summary>Parsing, validation, canonical TOML serialization, and opening for <c>project.icicle</c>.</summary>
public static partial class ProjectManifestCodec
{
    public const string FileName = "project.icicle";
    public const string NoProjectManifestHint = "A Project directory holds project.icicle.";

    public static JsonObject Schema { get; } = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["format"] = new JsonObject { ["const"] = ProjectManifest.CurrentFormat },
            ["game"] = new JsonObject { ["type"] = "string" },
            ["assets"] = new JsonObject { ["type"] = "string" },
            ["code"] = new JsonObject { ["type"] = "string" },
            ["startScene"] = new JsonObject { ["type"] = "string" },
            ["settings"] = new JsonObject { ["type"] = "object" },
            ["plugins"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "object" } },
        },
        ["required"] = JsonUtil.StringArray(["format", "game", "assets", "code"]),
        ["additionalProperties"] = false,
    };

    public static ProjectManifest Parse(JsonObject json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var mismatch = Protocol.JsonSchemaValidator.Validate(json, Schema);
        if (mismatch is not null)
        {
            var where = string.IsNullOrEmpty(mismatch.Path) ? "it" : $"\"{mismatch.Path}\"";
            throw Invalid($"Invalid Project Manifest: {where} {mismatch.Message}.", mismatch.Path);
        }

        var game = json["game"]!.GetValue<string>();
        ValidateFileRef(game, "icicle.script", CodeAssetKinds.ScriptExtensions, "src/Game.cs", "game");

        var assets = json["assets"]!.GetValue<string>();
        ValidateMountedDir(assets, "the asset directory", "assets", "assets");

        var code = json["code"]!.GetValue<string>();
        ValidateMountedDir(code, "the directory of the Game's code", "src", "code");

        string? startScene = null;
        if (json.TryGetPropertyValue("startScene", out var startNode) && startNode is not null)
        {
            startScene = startNode.GetValue<string>();
            ValidateFileRef(startScene, "icicle.scene", [AssetSuffixes.Scene], "assets/main.scene", "startScene");
        }

        var settings = json["settings"] as JsonObject;
        if (json.ContainsKey("settings") && settings is null)
            throw Invalid("Invalid Project Manifest: \"settings\" must be an object.", "settings");

        if (settings is null || !settings.TryGetPropertyValue("storageId", out var id))
            throw Invalid("Invalid Project Manifest: it has no settings.storageId.", "settings.storageId",
                "Give the Project its storage ID with `icicle ids --fix`.");
        if (id is not JsonValue v || !v.TryGetValue<string>(out var storageId) || !Guid.TryParseExact(storageId, "N", out var guid)
            || guid == Guid.Empty || guid.ToString("N") != storageId)
            throw Invalid("Invalid Project Manifest: settings.storageId must be a nonzero UUID in 32 lowercase hexadecimal digits.", "settings.storageId");
        var rest = (JsonObject)settings.DeepClone();
        rest.Remove("storageId");

        var aNorm = assets.ToLowerInvariant() + "/";
        var cNorm = code.ToLowerInvariant() + "/";
        if (aNorm.StartsWith(cNorm, StringComparison.Ordinal) || cNorm.StartsWith(aNorm, StringComparison.Ordinal))
            throw Invalid("Invalid Project Manifest: \"code\" must be a directory apart from \"assets\".", "code");

        return new ProjectManifest(
            ProjectManifest.CurrentFormat,
            game,
            assets,
            code,
            storageId,
            startScene,
            rest.Count == 0 ? null : rest,
            json["plugins"] is JsonObject { Count: > 0 } plugins ? (JsonObject)plugins.DeepClone() : null);
    }

    public static ProjectManifest FromToml(string text)
    {
        try
        {
            return Parse(TomlParser.Parse(text));
        }
        catch (TomlSyntaxError ex)
        {
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid Project Manifest: {ex.Message}");
        }
    }

    public static string ToToml(ProjectManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return TomlEmitter.Emit(manifest.ToJson(), Schema);
    }

    /// <summary>
    /// The manifest <paramref name="text"/> given a fresh <c>settings.storageId</c>, written as <see cref="ToToml"/> writes it;
    /// <see langword="null"/> when it already has one. Any other problem in the manifest throws as <see cref="FromToml"/> does.
    /// </summary>
    public static string? AddStorageId(string text)
    {
        JsonObject json;
        try
        {
            json = TomlParser.Parse(text);
        }
        catch (TomlSyntaxError ex)
        {
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid Project Manifest: {ex.Message}");
        }
        if (!json.ContainsKey("settings")) json["settings"] = new JsonObject();
        if (json["settings"] is JsonObject settings)
        {
            if (settings.ContainsKey("storageId")) return null;
            settings["storageId"] = Guid.NewGuid().ToString("N");
        }
        return ToToml(Parse(json));
    }

    public static string? ProjectFile(string reference, IEnumerable<(string Path, string Id)> ids, string seen = "")
    {
        var target = reference[(reference.IndexOf(':') + 1)..];
        if (!AssetId.IsValid(target)) return AssetPath.Normalize(target);
        var found = ids.Where(x => string.Equals(x.Id, target, StringComparison.Ordinal))
            .Select(x => x.Path)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();
        if (found.Length == 1) return found[0];
        var index = new AssetIndex();
        index.Recall(seen);
        var last = index.LastPathOf(target);
        return last is not null && (found.Length == 0 || found.Contains(last, StringComparer.Ordinal)) ? last : null;
    }

    public static OpenedProject FromManifest(
        string root,
        ProjectManifest manifest,
        AssetManifest? packed,
        bool baked,
        Func<string, Task<string>> read,
        Func<IReadOnlyList<string>, IReadOnlyList<string>, Task<IEnumerable<(string Path, string Id)>>>? ids = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(read);
        return new OpenedProject(root, manifest, packed, baked && packed is not null, read, ids);
    }

    public static async Task<OpenedProject> OpenProjectAsync(
        string root,
        Func<string, Task<string>> read,
        bool baked = true,
        Func<IReadOnlyList<string>, IReadOnlyList<string>, Task<IEnumerable<(string Path, string Id)>>>? ids = null,
        Func<Task<AssetManifest?>>? readPackedManifest = null)
    {
        IcicleError Bad(string what, string file, Exception e, string hint) =>
            new(IcicleErrorCodes.InvalidInput, $"Cannot read the {what} \"{root.TrimEnd('/')}/{file}\": {e.Message}", hint: hint);

        string text;
        try { text = await read(FileName).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw Bad("Project Manifest", FileName, ex, NoProjectManifestHint); }

        var manifest = FromToml(text);
        AssetManifest? packed = null;
        if (readPackedManifest is not null)
        {
            try
            {
                packed = await readPackedManifest().ConfigureAwait(false);
            }
            catch (NotFoundError)
            {
                // No packaged content output; run from source.
            }
            catch (Exception ex) when (baked && ex is not OperationCanceledException)
            {
                throw Bad("Content Pack", $"{AssetManifest.ContentDirName}/*{ContentPack.FileExtension}", ex, "Run bake again to write it anew.");
            }
        }

        return new OpenedProject(root, manifest, packed, baked && packed is not null, read, ids);
    }

    public static async Task<JsonObject> ReadSceneRawAsync(string name, Func<Task<string>> read, string path = "scene")
    {
        try
        {
            return TomlParser.Parse(AssetId.WithoutAssetId(await read().ConfigureAwait(false)));
        }
        catch (NotFoundError)
        {
            throw IcicleError.UnknownName("Scene", name, [], path);
        }
        catch (Exception ex)
        {
            throw IcicleError.InvalidParams(path, $"is the Scene \"{name}\", which cannot be read: {ex.Message}");
        }
    }

    private static void ValidateFileRef(string value, string kind, IReadOnlyList<string> endings, string example, string path)
    {
        var prefix = kind + ":";
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            throw Invalid($"Invalid Project Manifest: \"{path}\" must be an \"{prefix}\" reference to a {string.Join(", ", endings)} file, like \"{prefix}{example}\".", path);
        var file = value[prefix.Length..];
        if (AssetId.IsValid(file)) return;
        if (file.Length == 0 || file.Contains('#') || !endings.Any(e => AssetId.EndsIn(file, e)))
            throw Invalid($"Invalid Project Manifest: \"{path}\" must be an \"{prefix}\" reference to a {string.Join(", ", endings)} file, like \"{prefix}{example}\".", path);
        if (!AssetPath.TryNormalize(file, out _))
            throw Invalid($"Invalid Project Manifest: \"{path}\" names a bad file \"{file}\".", path);
    }

    private static void ValidateMountedDir(string value, string what, string example, string path)
    {
        if (value.Contains('#') ||
            !AssetPath.TryNormalize(value, out var canonical) ||
            !string.Equals(canonical, value, StringComparison.Ordinal) ||
            value.StartsWith('@') ||
            value.Split('/').Any(AssetId.IsPassedOver))
        {
            throw Invalid($"Invalid Project Manifest: \"{path}\" must be {what}: a directory in the Project, like \"{example}\".", path);
        }
    }

    private static IcicleError Invalid(string message, string path, string? hint = null) =>
        new(IcicleErrorCodes.InvalidInput, message, new JsonObject { ["path"] = path }, hint: hint, path: path);
}
