using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>The Plugins of a Project's running Game that its manifest has tables for: which Optional Plugins are on and what holds them there, and the options of all.</summary>
internal sealed class ProjectPlugins(EnginePlugins engine, IPlugin game, ProjectManifest manifest, IReadOnlyList<AuthoredNames> files)
{
    private readonly IReadOnlyList<IPlugin> _offered = engine.OfferedBy(game);
    private readonly Dictionary<string, IReadOnlySet<string>> _contents = engine.OfferedBy(game).ToDictionary(static p => p.Name, p => engine.Contents(p, game), StringComparer.Ordinal);
    private readonly JsonObject _tables = manifest.Plugins ?? [];

    public static async Task<ProjectPlugins> ReadAsync(EnginePlugins engine, IPlugin game, ProjectManifest manifest, App app)
    {
        var own = AssetMounts.OwnFile(manifest);
        var files = await AssetAuthoring.FindNamesAsync(app.Assets).ConfigureAwait(false);
        return new(engine, game, manifest, [.. files.Where(file => own(file.File))]);
    }

    public JsonObject ToJson()
    {
        var needs = _offered.ToDictionary(static p => p.Name, p => engine.NeedsOf(p, game), StringComparer.Ordinal);
        var configured = engine.ConfiguredInCode(game, [.. _tables.Select(static table => table.Key)]);
        var plugins = new JsonArray();

        JsonObject Add(IPlugin plugin, string group)
        {
            var id = plugin.Name;
            var row = new JsonObject
            {
                ["id"] = id,
                ["group"] = group,
                ["on"] = group == "always" || _tables.ContainsKey(id),
                ["options"] = _tables[id]?.DeepClone() ?? new JsonObject(),
                ["schema"] = plugin.ConfigSchema?.DeepClone(),
            };
            if (configured.TryGetValue(id, out var by)) row["configuredBy"] = by;
            if (plugin.Summary is { } summary) row["summary"] = summary;
            if (plugin.Icon is { } icon) row["icon"] = icon;
            plugins.Add((JsonNode)row);
            return row;
        }

        foreach (var plugin in engine.AlwaysOnWithOptions(game)) Add(plugin, "always");
        foreach (var plugin in _offered)
        {
            var id = plugin.Name;
            var neededBy = _offered.Select(static p => p.Name).Where(other => _tables.ContainsKey(other) && needs[other].Contains(id)).ToList();
            if (engine.NeedsOf(game, game).Contains(id)) neededBy.Add(game.Name);
            // What needs it would have to go first.
            var others = _tables.Select(static table => table.Key).Where(other => other != id && !(needs.GetValueOrDefault(other)?.Contains(id) ?? false));
            var row = Add(plugin, engine.Optional.Contains(plugin) ? "engine" : "game");
            row["needs"] = JsonUtil.StringArray(needs[id]);
            row["neededBy"] = JsonUtil.StringArray(neededBy);
            row["registers"] = JsonUtil.StringArray(_contents[id].Order(StringComparer.Ordinal));
            row["usedBy"] = JsonUtil.StringArray(FilesThatLose([id], others));
        }
        return new JsonObject { ["content"] = _tables.DeepClone(), ["game"] = game.Name, ["plugins"] = plugins };
    }

    /// <summary>Refuses <paramref name="next"/> when it turns off what a file of the Project still uses.</summary>
    public void CheckNoneInUse(JsonObject next)
    {
        foreach (var (id, _) in _tables)
        {
            if (next.ContainsKey(id) || FilesThatLose([id], next.Select(static table => table.Key)) is not { Length: > 0 } files) continue;
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                $"\"{id}\" cannot be turned off: {(files.Length == 1 ? "a file uses" : $"{files.Length} files use")} what it registers: {string.Join(", ", files)}.",
                new JsonObject { ["files"] = JsonUtil.StringArray(files) },
                hint: "Remove its Components from them first.");
        }
    }

    // An Asset of the Plugin's own kind does not hold it by itself: something has to use the Asset.
    private string[] FilesThatLose(IEnumerable<string> off, IEnumerable<string> on)
    {
        var lost = off.SelectMany(Contents).Except(on.SelectMany(Contents)).ToHashSet(StringComparer.Ordinal);
        return [.. files.Where(file => !lost.Contains(file.Kind) && file.Names.Overlaps(lost)).Select(static file => file.File).Order(StringComparer.Ordinal)];

        IEnumerable<string> Contents(string id) => _contents.GetValueOrDefault(id) ?? Enumerable.Empty<string>();
    }
}

/// <summary>A change of the <c>[plugins]</c> in a Project's <c>project.icicle</c>, which reaches the file only once an App runs with it.</summary>
internal sealed class ManifestChange
{
    private readonly string _before;
    private readonly string _after;

    private ManifestChange(string path, string before, string after)
    {
        Path = path;
        _before = before;
        _after = after;
        Manifest = ProjectManifestCodec.FromToml(after);
    }

    public string Path { get; }
    public ProjectManifest Manifest { get; }
    public JsonObject Previous => ProjectManifestCodec.FromToml(_before).Plugins ?? [];

    public static async Task<ManifestChange> OfAsync(string projectDir, Func<JsonObject, JsonObject> change, CancellationToken ct)
    {
        var path = System.IO.Path.Combine(projectDir, ProjectManifestCodec.FileName);
        var before = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return new(path, before, ProjectManifestCodec.WithPlugins(before, change(ProjectManifestCodec.FromToml(before).Plugins ?? [])));
    }

    public Task WriteAsync(CancellationToken ct) => ReplaceAsync(_before, _after, ct);

    /// <summary>Takes a written change back, for an App that then did not take its place.</summary>
    public Task RevertAsync() => ReplaceAsync(_after, _before, CancellationToken.None);

    private async Task ReplaceAsync(string expected, string text, CancellationToken ct)
    {
        if (await File.ReadAllTextAsync(Path, ct).ConfigureAwait(false) != expected)
            throw IcicleError.Conflict("plugins", $"another program changed {ProjectManifestCodec.FileName} meanwhile");
        if (text != expected) await AtomicFile.WriteWholeAsync(Path, System.Text.Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
    }
}
