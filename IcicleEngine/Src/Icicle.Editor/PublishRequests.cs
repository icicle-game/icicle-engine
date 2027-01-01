using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Editor;

/// <summary>One setting of a request: an argument of a command of the Editor, and a flag of <c>icicle</c>.</summary>
/// <param name="Name">The name of the argument.</param>
/// <param name="Flag">The name of the flag. That of a switch which is on by default turns it off.</param>
/// <param name="Value">What the flag takes, as its help shows it; null for a switch.</param>
/// <param name="Help">What the flag does.</param>
/// <param name="Schema">What the argument may be.</param>
/// <param name="Get">The argument of a request, null for one that is not given.</param>
/// <param name="With">The request with the argument that the fields hold.</param>
public sealed record RequestSetting<T>(
    string Name, string Flag, string? Value, string Help, JsonObject Schema, Func<T, JsonNode?> Get, Func<T, JsonFields, T> With);

/// <summary>The settings of a request, each told once. The flags of <c>icicle</c>, the arguments of the command and their Schema come from here.</summary>
/// <param name="unset">The request without any, which has the defaults.</param>
public sealed class RequestSettings<T>(T unset)
{
    private readonly List<RequestSetting<T>> _all = [];

    public IReadOnlyList<RequestSetting<T>> All => _all;

    public JsonObject Schema => JsonSchemaValidator.ObjectSchema(_all.ToDictionary(static setting => setting.Name, static setting => setting.Schema));

    /// <summary>The request that arguments ask for which the <see cref="Schema"/> has let through.</summary>
    public T Of(JsonObject? args)
    {
        var fields = new JsonFields(args ?? []);
        return _all.Where(setting => fields.Has(setting.Name)).Aggregate(unset, (request, setting) => setting.With(request, fields));
    }

    /// <summary>The arguments that ask for <paramref name="request"/>.</summary>
    public JsonObject ArgsOf(T request) =>
        new(_all.Select(setting => KeyValuePair.Create(setting.Name, setting.Get(request))).Where(static argument => argument.Value is not null));

    internal RequestSettings<T> Switch(string name, string help, Func<T, bool> get, Func<T, bool, T> with)
    {
        var flag = string.Concat(name.Select(static letter => char.IsUpper(letter) ? $"-{char.ToLowerInvariant(letter)}" : $"{letter}"));
        return Add(new(name, get(unset) ? $"no-{flag}" : flag, null, help, JsonSchemaValidator.BoolSchema(), r => get(r), (r, fields) => with(r, fields.Bool(name))));
    }

    internal RequestSettings<T> Text(string name, string flag, string value, string help, Func<T, string?> get, Func<T, string, T> with) =>
        Add(new(name, flag, value, help, new JsonObject { ["type"] = "string", ["minLength"] = 1 }, r => get(r), (r, fields) => with(r, fields.String(name))));

    internal RequestSettings<T> Texts(string name, string flag, string value, string help, Func<T, IReadOnlyList<string>?> get, Func<T, string[], T> with) =>
        Add(new(name, flag, value, help, JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()), r => get(r) is { } all ? JsonUtil.StringArray(all) : null, (r, fields) => with(r, fields.Strings(name))));

    internal RequestSettings<T> Choice<TChoice>(string name, string help, Func<T, TChoice> get, Func<T, TChoice, T> with) where TChoice : struct, Enum
    {
        var names = Enum.GetNames<TChoice>().Select(static choice => choice.ToLowerInvariant()).ToArray();
        return Add(new(name, name, $"<{string.Join('|', names)}>", help, JsonSchemaValidator.EnumSchema(names),
            r => get(r).ToString().ToLowerInvariant(), (r, fields) => with(r, fields.Parsed(name, static text => Enum.Parse<TChoice>(text, ignoreCase: true)))));
    }

    /// <summary>The time that a Content Pack is stamped with.</summary>
    internal RequestSettings<T> Timestamp(string help, Func<T, long?> get, Func<T, long, T> with) =>
        Add(new("timestamp", "timestamp", "<int64>", help, JsonSchemaValidator.IntegerSchema(min: 1), r => get(r), (r, fields) => with(r, fields.Long("timestamp"))));

    private RequestSettings<T> Add(RequestSetting<T> setting)
    {
        _all.Add(setting);
        return this;
    }
}

/// <summary>What a Game is published for.</summary>
public enum PublishTarget
{
    Desktop,
    Web,
    Android,
    Ios,
}

/// <summary>Where the code of a published Game is.</summary>
public enum PublishProfile
{
    /// <summary>Compiled into the program.</summary>
    Aot,
    /// <summary>In the Content Pack beside the program, where a patch reaches it.</summary>
    Split,
}

/// <summary>How a Project is published.</summary>
public record PublishProjectRequest
{
    public PublishTarget Target { get; init; }
    public PublishProfile Profile { get; init; }
    /// <summary>The directory that the release gets one of its own in; <c>release</c> in the Project without it.</summary>
    public string? OutDir { get; init; }
    /// <summary>The name of the Project's directory without it.</summary>
    public string? Name { get; init; }
    /// <summary>What the base Content Pack is stamped with: a positive number, the milliseconds of now without it.</summary>
    public long? BuildTimestamp { get; init; }
    public string? RuntimeIdentifier { get; init; }
    public bool Bake { get; init; } = true;
    public bool WasmThreads { get; init; }
    /// <summary>Links the built-in fonts also where the Game is not seen to draw text.</summary>
    public bool IncludeFonts { get; init; }
    /// <summary>Whether <c>`</c> opens the Dev Console in the published Game.</summary>
    public bool DevConsole { get; init; }
    /// <summary>Whether the published Game shows the logo and the name of the engine while it starts.</summary>
    public bool Splash { get; init; } = true;
    /// <summary>Whether the published desktop Game keeps a recording on the computer of the player when it fails.</summary>
    public bool CrashRecordings { get; init; } = true;

    public static RequestSettings<PublishProjectRequest> Settings { get; } = new RequestSettings<PublishProjectRequest>(new())
        .Choice("target", "desktop (default) or web bundle, android or ios project", static r => r.Target, static (r, v) => r with { Target = v })
        .Choice("profile", "aot (full AOT, default) or split (desktop only: R2R engine + game DLL in content/*.icpak)", static r => r.Profile, static (r, v) => r with { Profile = v })
        .Text("outDir", "out", "<dir>", "Where to write the published bundle; <projectDir>/release by default", static r => r.OutDir, static (r, v) => r with { OutDir = v })
        .Text("name", "name", "<name>", "Name of the published bundle; the Project folder name by default", static r => r.Name, static (r, v) => r with { Name = v })
        .Timestamp("Positive 64-bit base content pack build timestamp (Int64); current UTC Unix ms by default", static r => r.BuildTimestamp, static (r, v) => r with { BuildTimestamp = v })
        .Text("rid", "rid", "<rid>", "Target runtime identifier for desktop bundles (e.g. linux-x64, win-x64, osx-arm64)", static r => r.RuntimeIdentifier, static (r, v) => r with { RuntimeIdentifier = v })
        .Switch("bake", "Skip baking Assets before publishing (desktop aot only)", static r => r.Bake, static (r, v) => r with { Bake = v })
        .Switch("wasmThreads", "Enable WebAssembly multithreading (WasmEnableThreads); web bundles only", static r => r.WasmThreads, static (r, v) => r with { WasmThreads = v })
        .Switch("includeFonts", "Always link built-in embedded fonts even without detected UI/text usage", static r => r.IncludeFonts, static (r, v) => r with { IncludeFonts = v })
        .Switch("devConsole", "Let players open the Dev Console with ` and change settings of the running game; links the built-in fonts", static r => r.DevConsole, static (r, v) => r with { DevConsole = v })
        .Switch("splash", "Do not show the logo and the name of the engine while the game starts", static r => r.Splash, static (r, v) => r with { Splash = v })
        .Switch("crashRecordings", "Keep no recording on the computer of the player when the game fails (desktop only)", static r => r.CrashRecordings, static (r, v) => r with { CrashRecordings = v });

    /// <summary>The setting that does not go with the others, and why; null when all do.</summary>
    public (string Setting, string Why)? Conflict() => this switch
    {
        { Name: { } name } when !ContentPackPatch.IsSafeBundleName(name) => ("name", ProjectController.NotAName),
        { Target: not PublishTarget.Desktop, Profile: PublishProfile.Split } => ("profile", "split is only for desktop bundles"),
        { Target: not PublishTarget.Desktop, RuntimeIdentifier: not null } => ("rid", "is only for desktop bundles"),
        { Target: not PublishTarget.Desktop, CrashRecordings: false } => ("crashRecordings", "is only for desktop bundles"),
        { Bake: false } when Target != PublishTarget.Desktop || Profile != PublishProfile.Aot => ("bake", "is only for desktop bundles with the profile aot"),
        { Target: not PublishTarget.Web, WasmThreads: true } => ("wasmThreads", "is only for web bundles"),
        _ => null,
    };
}

/// <summary>What a publish has written.</summary>
/// <param name="Profile"><c>aot</c> or <c>split</c>; <c>project</c> for a native project that has still to be built.</param>
public sealed record PublishProjectResult(
    PublishTarget Target,
    string OutputDir,
    string Entry,
    int BakedAssets,
    string Profile = "aot",
    long? BuildTimestamp = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["target"] = Target.ToString().ToLowerInvariant(),
            ["profile"] = Profile,
            ["outputDir"] = OutputDir,
            ["entry"] = Entry,
            ["bakedAssets"] = BakedAssets,
        };
        if (BuildTimestamp is { } ts) obj["buildTimestamp"] = ts;
        return obj;
    }
}

/// <summary>What a patch for a published Game holds. Code goes into it by whole assemblies.</summary>
public record PatchProjectRequest
{
    /// <summary>The release to compare with: its directory, one of Content Packs, or a single pack. Without it the patch holds what is named.</summary>
    public string? BasePath { get; init; }
    /// <summary>A directory for <c>patch-&lt;timestamp&gt;.icpak</c>, or the <c>.icpak</c> file itself; <c>patches</c> in the Project without it.</summary>
    public string? OutPath { get; init; }
    /// <summary>The files and directories of Assets to take.</summary>
    public IReadOnlyList<string>? IncludeAssets { get; init; }
    /// <summary>The file names of the assemblies to take.</summary>
    public IReadOnlyList<string>? IncludeAssemblies { get; init; }
    /// <summary>The Assets and assemblies that the release has and is to lose.</summary>
    public IReadOnlyList<string>? DeleteEntries { get; init; }
    /// <summary>What the pack is stamped with: a number above every one of the release, the milliseconds of now without it.</summary>
    public long? BuildTimestamp { get; init; }
    /// <summary>The name of the release without it.</summary>
    public string? Name { get; init; }
    /// <summary>Leaves the code as it is. A release with its code compiled into the program takes nothing else.</summary>
    public bool AssetsOnly { get; init; }

    public static RequestSettings<PatchProjectRequest> Settings { get; } = new RequestSettings<PatchProjectRequest>(new())
        .Text("basePath", "base", "<path>", "Base bundle directory (containing content/*.icpak), directory of *.icpak files, or single .icpak path (may be left out with --asset/--assembly/--delete; then nothing checks that the release can take the patch)", static r => r.BasePath, static (r, v) => r with { BasePath = v })
        .Text("outPath", "out", "<path>", "Output directory (writes patch-<timestamp>.icpak) or explicit *.icpak file path; <projectDir>/patches by default", static r => r.OutPath, static (r, v) => r with { OutPath = v })
        .Texts("assets", "asset", "<path|dir/>", "Asset file path or directory prefix to include selectively (repeatable; rejects .cs source files)", static r => r.IncludeAssets, static (r, v) => r with { IncludeAssets = v })
        .Texts("assemblies", "assembly", "<Name.dll>", "Compiled customer assembly (*.dll) to include selectively at assembly granularity (repeatable)", static r => r.IncludeAssemblies, static (r, v) => r with { IncludeAssemblies = v })
        .Texts("delete", "delete", "<path|Name.dll>", "Explicit deleted tombstone (asset path or *.dll assembly name; repeatable)", static r => r.DeleteEntries, static (r, v) => r with { DeleteEntries = v })
        .Timestamp("Positive 64-bit build timestamp (Int64; strictly greater than base highest when --base is set; current UTC Unix ms by default)", static r => r.BuildTimestamp, static (r, v) => r with { BuildTimestamp = v })
        .Text("name", "name", "<name>", "Bundle name override (defaults to base gameEntry assembly stem or Project folder name)", static r => r.Name, static (r, v) => r with { Name = v })
        .Switch("assetsOnly", "Diff and package Assets only without rebuilding customer assemblies; a release published with --profile aot or for the web takes nothing else", static r => r.AssetsOnly, static (r, v) => r with { AssetsOnly = v });

    /// <summary>The setting that cannot be, and why; null when all can.</summary>
    /// <param name="codeDir">Where the Project has its code, which no patch takes file by file.</param>
    public (string Setting, string Why)? Conflict(string? codeDir)
    {
        if (Name is not null && !ContentPackPatch.IsSafeBundleName(Name)) return ("name", ProjectController.NotAName);
        if (BasePath is null && IncludeAssets is not { Count: > 0 } && IncludeAssemblies is not { Count: > 0 } && DeleteEntries is not { Count: > 0 })
            return ("basePath", "is needed where no asset, assembly or entry to delete is named");
        if (AssetsOnly && IncludeAssemblies is { Count: > 0 }) return ("assetsOnly", "does not go with assemblies");
        foreach (var asset in IncludeAssets ?? [])
            if (!ContentPackPatch.TryParseAssetSelector(asset, codeDir, out _, out var why)) return ("assets", why!);
        foreach (var assembly in IncludeAssemblies ?? [])
            if (!ContentPackPatch.TryParseAssemblySelector(assembly, out _, out var why)) return ("assemblies", why!);
        foreach (var entry in DeleteEntries ?? [])
            if (!ContentPackPatch.TryParseDeleteSelector(entry, codeDir, out _, out var why)) return ("delete", why!);
        return null;
    }
}

/// <summary>What a patch has written.</summary>
/// <param name="IndexPath">The new <c>packs.json</c> of a Web release, which goes into its <c>content/</c> with the pack; null for any other.</param>
public sealed record PatchProjectResult(
    long BuildTimestamp,
    string PackPath,
    string? IndexPath,
    int AddedAssets,
    int ChangedAssets,
    int DeletedEntries,
    int UpdatedAssemblies,
    int UnchangedSkipped)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["buildTimestamp"] = BuildTimestamp,
            ["packPath"] = PackPath,
            ["addedAssets"] = AddedAssets,
            ["changedAssets"] = ChangedAssets,
            ["deletedEntries"] = DeletedEntries,
            ["updatedAssemblies"] = UpdatedAssemblies,
            ["unchangedSkipped"] = UnchangedSkipped,
        };
        if (IndexPath is not null) obj["indexPath"] = IndexPath;
        return obj;
    }
}
