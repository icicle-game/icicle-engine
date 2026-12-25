using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Themes;
using Icicle.Host.Native;
using Icicle.IO;
using Icicle.UI;
using Icicle.UI.Tokens;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Cli;

/// <summary>Implements <c>icicle theme list|check|init</c> reusing <see cref="UserThemeCodec"/>.</summary>
public static class ThemeCommand
{
    /// <summary>Returns built-in theme ids, plus user theme ids when <paramref name="named"/> includes a non-builtin id.</summary>
    public static async Task<IReadOnlyList<string>> ThemeIdsAsync(
        string named,
        string? configDir = null,
        CancellationToken cancellationToken = default)
    {
        var builtins = UiThemes.BuiltinThemes.Select(static t => t.Id).ToArray();
        if (named.Split(',').All(id => builtins.Contains(id, StringComparer.Ordinal)))
            return builtins;

        var store = new UserPreferenceStore(configDir ?? UserConfigPaths.UserConfigDir());
        IReadOnlyList<UserThemeFileText> files;
        try
        {
            files = await store.ListThemesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            files = [];
        }

        return [.. builtins, .. files.Select(static f => f.Id)];
    }

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter stdout,
        string? configDir = null,
        CancellationToken cancellationToken = default)
    {
        var bag = CliFlagParser.ParseArgs(args, Launch.ThemeFlags);
        var asJson = bag.GetBool("json");
        var action = bag.Positionals.Count > 0 ? bag.Positionals[0] : null;
        var target = bag.Positionals.Count > 1 ? bag.Positionals[1] : null;
        var hasExtra = bag.Positionals.Count > 2;

        var effectiveConfigDir = configDir ?? UserConfigPaths.UserConfigDir();
        var store = new UserPreferenceStore(effectiveConfigDir);

        if (string.Equals(action, "list", StringComparison.Ordinal) && target is null)
        {
            var userFiles = await LoadUserThemesAsync(store, cancellationToken).ConfigureAwait(false);
            var catalog = UserThemeCodec.ResolveThemeCatalog(userFiles);
            if (asJson)
            {
                var arr = new JsonArray();
                foreach (var entry in catalog)
                    arr.Add((JsonNode?)AvailableThemeJson(entry));
                var envelope = new JsonObject { ["ok"] = true, ["themes"] = arr };
                await stdout.WriteLineAsync(JsonUtil.ToCompactJson(envelope)).ConfigureAwait(false);
                return 0;
            }

            var width = catalog.Length == 0 ? 2 : catalog.Max(static e => e.Id.Length) + 2;
            foreach (var e in catalog)
            {
                await stdout.WriteLineAsync(
                    $"{e.Id.PadRight(width)}{StatusWire(e.Status).PadRight(10)}{SourceWire(e.Source).PadRight(9)}{e.Name}")
                    .ConfigureAwait(false);
            }
            return 0;
        }

        if (string.Equals(action, "init", StringComparison.Ordinal) && target is not null && !hasExtra)
        {
            return await RunInitAsync(target, bag, store, stdout, asJson, cancellationToken).ConfigureAwait(false);
        }

        if (!string.Equals(action, "check", StringComparison.Ordinal) || target is null || hasExtra)
            throw CliFlagParser.UsageError("Name list, check <id | file.toml>, or init <id>.");

        var files = (await LoadUserThemesAsync(store, cancellationToken).ConfigureAwait(false)).ToList();
        var isFile = target.EndsWith(".toml", StringComparison.OrdinalIgnoreCase);
        var id = target;
        if (isFile)
        {
            var fullPath = Path.GetFullPath(target);
            if (!File.Exists(fullPath))
                throw CliFlagParser.UsageError($"Theme file not found: \"{target}\".");
            id = Path.GetFileNameWithoutExtension(fullPath);
            var text = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            files.RemoveAll(f => string.Equals(f.Id, id, StringComparison.Ordinal));
            files.Add(new UserThemeFile(id, text, fullPath));
        }

        var resolved = UserThemeCodec.ResolveThemeCatalog(files);
        // Check a TOML file as the user theme it is, even when it reuses a built-in id.
        var found = resolved.FirstOrDefault(e =>
            string.Equals(e.Id, id, StringComparison.Ordinal) && (!isFile || e.Source == ThemeSource.User));
        if (found is null)
            throw CliFlagParser.UsageError($"No Theme \"{id}\"; icicle theme list lists them.");

        if (asJson)
        {
            await stdout.WriteLineAsync(JsonUtil.ToCompactJson(ThemeInfoJson(found))).ConfigureAwait(false);
        }
        else
        {
            var where = found.Path is null ? string.Empty : $" · {found.Path}";
            await stdout.WriteLineAsync($"{found.Id}: {StatusWire(found.Status)}{where}").ConfigureAwait(false);
            foreach (var d in found.Diagnostics)
            {
                var sev = d.Severity == ThemeDiagnosticSeverity.Error ? "error" : "warning";
                var prefix = d.Path.Length == 0 ? string.Empty : $"{d.Path}: ";
                await stdout.WriteLineAsync($"{sev} {prefix}{d.Message}").ConfigureAwait(false);
            }
            if (found.Definition is { } def)
            {
                var derived = ColorTokenDerivation.Derive(def.Seeds, def.Overrides);
                foreach (var c in derived.Contrast.OrderBy(static x => x.Pass ? 1 : 0))
                {
                    var cmp = c.Pass ? "≥" : "<";
                    var measure = string.Create(CultureInfo.InvariantCulture, $"{c.Ratio:F2}:1 {cmp} {c.Floor:0.##}:1");
                    var tag = c.Pass ? "pass" : "FAIL";
                    await stdout.WriteLineAsync($"{tag}  {measure.PadRight(16)}{c.Fg.ToDotPath()} on {c.Bg.ToDotPath()}").ConfigureAwait(false);
                }
            }
        }

        return found.Status == ThemeEntryStatus.Broken ? 1 : 0;
    }

    private static async Task<int> RunInitAsync(
        string id,
        ParsedFlagBag bag,
        UserPreferenceStore store,
        TextWriter stdout,
        bool asJson,
        CancellationToken ct)
    {
        if (!UserThemeCodec.IsValidThemeId(id))
            throw CliFlagParser.UsageError($"Invalid theme id \"{id}\". Use lowercase letters, digits, and hyphens starting with a letter or digit.");
        if (UiThemes.BuiltinTheme(id) is not null)
            throw CliFlagParser.UsageError($"\"{id}\" is a built-in theme id; choose another id.");

        var parentId = bag.GetString("extends");
        var modeArg = CliFlagParser.OneOf("mode", bag.GetString("mode"), ["dark", "light"]);
        var displayName = bag.GetString("name") ?? id;
        var outFile = bag.GetString("out");

        string toml;
        if (parentId is not null)
        {
            var userFiles = await LoadUserThemesAsync(store, ct).ConfigureAwait(false);
            var catalog = UserThemeCodec.ResolveThemeCatalog(userFiles);
            var parent = catalog.FirstOrDefault(e => string.Equals(e.Id, parentId, StringComparison.Ordinal));
            if (parent is null)
                throw CliFlagParser.UsageError($"Unknown parent theme \"{parentId}\"; icicle theme list lists them.");
            var doc = new JsonObject
            {
                ["name"] = displayName,
                ["extends"] = parentId,
            };
            if (modeArg is not null)
                doc["mode"] = modeArg;
            toml = TomlCodec.Emit(doc);
        }
        else
        {
            var baseTheme = UiThemes.BuiltinTheme(modeArg == "light" ? "glacier-light" : UiThemes.DefaultThemeId)!;
            var def = new ThemeDefinition(id, displayName, ThemeSource.User, baseTheme.Seeds, baseTheme.Overrides);
            toml = UserThemeCodec.ThemeFileText(def);
        }

        string writtenPath;
        if (outFile is not null)
        {
            writtenPath = Path.GetFullPath(outFile);
            if (File.Exists(writtenPath))
                throw CliFlagParser.UsageError($"Theme file \"{outFile}\" already exists.");
            await AtomicFile.WriteWholeAsync(writtenPath, Encoding.UTF8.GetBytes(toml), ct).ConfigureAwait(false);
        }
        else
        {
            var targetPath = Path.Combine(store.ThemesDir, $"{id}.toml");
            if (File.Exists(targetPath))
                throw CliFlagParser.UsageError($"Theme \"{id}\" already exists at \"{targetPath}\".");
            writtenPath = await store.WriteThemeAsync(id, toml, ct).ConfigureAwait(false);
        }

        if (asJson)
        {
            var obj = new JsonObject
            {
                ["ok"] = true,
                ["id"] = id,
                ["path"] = writtenPath,
            };
            await stdout.WriteLineAsync(JsonUtil.ToCompactJson(obj)).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Created theme \"{id}\" at {writtenPath}.").ConfigureAwait(false);
        }
        return 0;
    }

    public static JsonObject AvailableThemeJson(ThemeEntry entry)
    {
        var obj = new JsonObject
        {
            ["id"] = entry.Id,
            ["name"] = entry.Name,
        };
        if (entry.Definition is not null)
            obj["mode"] = entry.Definition.Seeds.Mode == ThemeMode.Dark ? "dark" : "light";
        obj["source"] = SourceWire(entry.Source);
        if (entry.Path is not null)
            obj["path"] = entry.Path;
        obj["status"] = StatusWire(entry.Status);
        obj["diagnostics"] = DiagnosticsJson(entry.Diagnostics);
        return obj;
    }

    public static JsonObject ThemeInfoJson(ThemeEntry entry)
    {
        var obj = new JsonObject
        {
            ["id"] = entry.Id,
            ["name"] = entry.Name,
            ["source"] = SourceWire(entry.Source),
        };
        if (entry.Path is not null)
            obj["path"] = entry.Path;
        obj["status"] = StatusWire(entry.Status);
        obj["diagnostics"] = DiagnosticsJson(entry.Diagnostics);

        if (entry.Definition is not { } def)
            return obj;

        var seeds = def.Seeds;
        obj["seeds"] = new JsonObject
        {
            ["mode"] = seeds.Mode == ThemeMode.Dark ? "dark" : "light",
            ["base"] = new JsonObject
            {
                ["hue"] = seeds.Base.Hue,
                ["chroma"] = seeds.Base.Chroma,
            },
            ["accent"] = ColorMath.OklchText(seeds.Accent),
            ["highlight"] = ColorMath.OklchText(seeds.Highlight),
            ["contrast"] = seeds.Contrast,
        };

        var overrides = new JsonObject();
        foreach (var (token, color) in def.Overrides)
            overrides[token.ToDotPath()] = ColorMath.ColorText(color);
        obj["overrides"] = overrides;

        var derived = ColorTokenDerivation.Derive(seeds, def.Overrides);
        var tokens = new JsonObject();
        foreach (var token in ColorTokenNames.All)
            tokens[token.ToDotPath()] = ColorMath.ColorText(derived.Color.Get(token));
        obj["tokens"] = tokens;

        var contrast = new JsonArray();
        foreach (var c in derived.Contrast)
        {
            contrast.Add((JsonNode?)new JsonObject
            {
                ["fg"] = c.Fg.ToDotPath(),
                ["bg"] = c.Bg.ToDotPath(),
                ["ratio"] = c.Ratio,
                ["floor"] = c.Floor,
                ["pass"] = c.Pass,
            });
        }
        obj["contrast"] = contrast;
        return obj;
    }

    private static JsonArray DiagnosticsJson(IEnumerable<ThemeDiagnostic> diagnostics)
    {
        var arr = new JsonArray();
        foreach (var d in diagnostics)
        {
            var pObj = new JsonObject();
            foreach (var (k, v) in d.Params)
            {
                pObj[k] = v switch
                {
                    null => null,
                    string s => JsonValue.Create(s),
                    bool b => JsonValue.Create(b),
                    int i => JsonValue.Create(i),
                    long l => JsonValue.Create(l),
                    double dbl => JsonValue.Create(dbl),
                    float f => JsonValue.Create(f),
                    IFormattable fmt => JsonValue.Create(fmt.ToString(null, CultureInfo.InvariantCulture)),
                    _ => JsonValue.Create(v.ToString()),
                };
            }
            arr.Add((JsonNode?)new JsonObject
            {
                ["severity"] = d.Severity == ThemeDiagnosticSeverity.Error ? "error" : "warning",
                ["code"] = d.Code.ToCodeString(),
                ["path"] = d.Path,
                ["params"] = pObj,
                ["message"] = d.Message,
            });
        }
        return arr;
    }

    private static async Task<IReadOnlyList<UserThemeFile>> LoadUserThemesAsync(
        UserPreferenceStore store,
        CancellationToken ct)
    {
        var raw = await store.ListThemesAsync(ct).ConfigureAwait(false);
        var result = new UserThemeFile[raw.Count];
        for (var i = 0; i < raw.Count; i++)
            result[i] = new UserThemeFile(raw[i].Id, raw[i].Text, raw[i].Path);
        return result;
    }

    private static string StatusWire(ThemeEntryStatus status) => status switch
    {
        ThemeEntryStatus.Ok => "ok",
        ThemeEntryStatus.Warnings => "warnings",
        ThemeEntryStatus.Broken => "broken",
        _ => "broken",
    };

    private static string SourceWire(ThemeSource source) => source switch
    {
        ThemeSource.Builtin => "builtin",
        ThemeSource.User => "user",
        _ => "user",
    };
}
