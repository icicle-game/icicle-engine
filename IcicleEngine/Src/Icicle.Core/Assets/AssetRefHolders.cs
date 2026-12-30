using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Core;

/// <summary>
/// A document that holds references: an authored Asset, Import Settings or the Project Manifest. One that cannot be read
/// or parsed holds none and says so in <see cref="Problem"/>.
/// </summary>
internal sealed class RefHolder
{
    private readonly Lazy<(JsonObject? Document, IReadOnlyList<string> Refs, string? Problem)> _found;

    private RefHolder(string file, string text, string? unreadable = null)
    {
        File = file;
        Text = text;
        Unreadable = unreadable;
        _found = new(() =>
        {
            if (unreadable is not null) return (null, [], unreadable);
            JsonObject document;
            try { document = TomlParser.Parse(text); }
            catch (TomlSyntaxError ex) { return (null, [], $"is not TOML: {ex.Message}"); }
            var strings = new HashSet<string>(StringComparer.Ordinal);
            AssetReference.CollectStrings(document, strings);
            return (document, [.. strings.Where(static s => AssetReference.TryParseParts(s) is not null)], null);
        });
    }

    public string File { get; }
    public string Text { get; }

    /// <summary>Its content; null when it has a <see cref="Problem"/>.</summary>
    public JsonObject? Document => _found.Value.Document;
    public IReadOnlyList<string> Refs => _found.Value.Refs;
    public string? Problem => _found.Value.Problem;

    /// <summary>Why its text could not be had, when it could not.</summary>
    public string? Unreadable { get; }

    /// <summary>All of them in the mounted Asset Sources, and the Project Manifest where the Host has one.</summary>
    public static async Task<IReadOnlyList<RefHolder>> ReadAllAsync(AssetStore store)
    {
        static async Task<RefHolder?> ReadAsync(string file, Func<Task<byte[]>> read)
        {
            try { return new RefHolder(file, Encoding.UTF8.GetString(await read().ConfigureAwait(false))); }
            catch (NotFoundError) { return null; }
            catch (Exception ex) { return new RefHolder(file, string.Empty, $"cannot be read: {ex.Message}"); }
        }

        var holders = new List<RefHolder?>();
        foreach (var file in await store.ListFilesAsync().ConfigureAwait(false))
        {
            if (AssetId.MayHoldAssetId(file, store.AuthoredEndings) && !AssetId.EndsIn(file, AssetSuffixes.Uid))
                holders.Add(await ReadAsync(file, () => store.ReadFileAsync(file)).ConfigureAwait(false));
        }
        if (store.HostFiles is { } files)
            holders.Add(await ReadAsync(ProjectManifestCodec.FileName, () => files.ReadAsync(ProjectManifestCodec.FileName)).ConfigureAwait(false));
        return [.. holders.OfType<RefHolder>()];
    }

    /// <summary>
    /// <paramref name="text"/>, by default the document's own, with each reference <paramref name="to"/> maps replaced in
    /// place; null when none changes.
    /// </summary>
    public string? Rewritten(Func<AssetRefParts, string?> to, string? text = null)
    {
        try
        {
            if (Unreadable is not null) throw new InvalidOperationException(Unreadable);
            return AssetReference.RewriteStrings(text ?? Text, s => AssetReference.TryParseParts(s) is { } parts ? to(parts) : null);
        }
        catch (Exception ex) when (ex is TomlSyntaxError or InvalidOperationException)
        {
            throw new IcicleError(IcicleErrorCodes.BadState, $"Cannot rewrite the references in \"{File}\": {ex.Message}");
        }
    }
}

/// <summary>A line of the Game's code.</summary>
public sealed record CodeLine(string File, int Line);

/// <summary>A document or code whose references are not known, and why.</summary>
public sealed record UnreadableFile(string File, string Problem);

/// <summary>
/// A reference that names no Asset, or a file that shares its Asset Id or cannot be read (no <see cref="Ref"/>).
/// <see cref="Path"/> is the file named, or where its id was last; <see cref="Fix"/> the reference to write instead.
/// </summary>
public sealed record BrokenAssetRef(
    string File,
    string? Ref,
    string Reason,
    int? Line = null,
    string? Path = null,
    string? Fix = null,
    IReadOnlyList<string>? Candidates = null,
    string? Problem = null);

/// <summary>Finds broken references, and code that names files.</summary>
internal static partial class AssetRefScan
{
    // A reference by Asset Id that is a whole string in code, up to the quotes that opened it. One the Game puts together
    // at run time is left out: with "{", with "+", or ending where a name goes on. After a plain quote, a further one is
    // what a verbatim string escapes, in the middle of a name; after escaped ones, it ends the string around them. Before
    // escaped ones, a further quote begins that string, which only the "@" of a verbatim one tells from a raw one.
    [GeneratedRegex("""(?<quotes>\\"|(?<=@\$?")""|(?<!")"+)(?<ref>[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)+:[a-z0-9]{10}(?:\#[^"\\{}\r\n]*[^"\\{}\r\n/#])?)\k<quotes>(?:(?<=[\\"]")|(?!"))(?!\s*\+)""")]
    private static partial Regex CodeRefRegex();

    /// <summary>The Asset Path of the file a reference's target names; null for an Asset Id that names none or several.</summary>
    public static string? FileOf(AssetStore store, string target) =>
        AssetId.IsValid(target) ? store.Index.PathOf(target) : target;

    /// <summary>The lines of the Game's code that <paramref name="match"/> takes, and the code that cannot be read.</summary>
    public static async Task<(IReadOnlyList<CodeLine> Lines, IReadOnlyList<UnreadableFile> Unreadable)> CodeLinesAsync(
        AssetStore store, IEnumerable<string> files, Func<string, bool> match)
    {
        var unreadable = new List<UnreadableFile>();
        var code = await CodeAsync(store, files, unreadable).ConfigureAwait(false);
        return (
            [
                .. code.SelectMany(code => code.Text.Split('\n')
                    .Select((line, i) => (Line: line, At: new CodeLine(code.File, i + 1)))
                    .Where(l => match(l.Line)).Select(static l => l.At)),
            ],
            unreadable);
    }

    private static async Task<IReadOnlyList<(string File, string Text)>> CodeAsync(AssetStore store, IEnumerable<string> files, List<UnreadableFile> unreadable)
    {
        var code = new List<(string, string)>();
        foreach (var file in files)
        {
            if (!CodeAssetKinds.ScriptExtensions.Any(ending => AssetId.EndsIn(file, ending))) continue;
            try { code.Add((file, await store.ReadTextOrEmptyAsync(file).ConfigureAwait(false))); }
            catch (Exception ex) { unreadable.Add(new UnreadableFile(file, $"cannot be read: {ex.Message}")); }
        }
        return code;
    }

    public static async Task<IReadOnlyList<BrokenAssetRef>> FindBrokenAsync(AssetStore store)
    {
        store.RefreshIds();
        var files = new SortedSet<string>(await store.ListFilesAsync().ConfigureAwait(false), StringComparer.Ordinal);
        // The kind of each Asset a source file makes, by name; null for a file whose import fails, which says so itself.
        var made = new Dictionary<string, Dictionary<string, string>?>(StringComparer.Ordinal);

        async Task<Dictionary<string, string>?> MadeOfAsync(string file, ImporterDefinition importer)
        {
            if (made.TryGetValue(file, out var known)) return known;
            var result = (await store.ImportFileAsync(file).ConfigureAwait(false))?.Result;
            return made[file] = result?.Assets.Keys.ToDictionary(static n => n, importer.ResolveKind, StringComparer.Ordinal);
        }

        async Task<BrokenAssetRef?> CheckAsync(string file, int? line, string reference)
        {
            var (kind, target, name) = AssetReference.TryParseParts(reference)!;
            BrokenAssetRef Broken(string reason, string? path = null, IReadOnlyList<string>? candidates = null) =>
                new(file, reference, reason, line, path, Candidates: candidates);

            // An Image that a camera draws into has a number and no file.
            if (kind == "icicle.image" && uint.TryParse(target, out _)) return null;
            if (store.FindKind(kind) is null) return Broken("unknown_kind");
            if (FileOf(store, target) is not { } path)
            {
                var holders = store.Index.HoldersOf(target);
                return holders.Count > 1 ? Broken("duplicate_id", candidates: holders) : Broken("unknown_id", store.Index.LastPathOf(target));
            }
            if (!files.Contains(path)) return Broken("missing_file", path);
            if (name.Length == 0 && store.FindKindForFile(path) is { } owner)
            {
                if (owner.Id != kind) return Broken("wrong_kind", path);
            }
            else if (store.FindImporterForFile(path) is not { } importer)
            {
                return Broken("missing_asset", path);
            }
            // Code may add the name to a reference without one.
            else if ((line is not null && name.Length == 0) || await MadeOfAsync(path, importer).ConfigureAwait(false) is not { } assets)
            {
                if (!importer.Produces.Contains(kind, StringComparer.Ordinal)) return Broken("wrong_kind", path);
            }
            else if (!assets.TryGetValue(name.Length > 0 ? name[1..] : string.Empty, out var makes))
            {
                return Broken("missing_asset", path, [.. assets.Keys.Where(static n => n.Length > 0).Select(static n => $"#{n}").Order(StringComparer.Ordinal)]);
            }
            else if (makes != kind)
            {
                return Broken("wrong_kind", path);
            }
            if (path != target || store.IdHolderOf(path) is null) return null;
            var fix = store.CanonicalRef(reference);
            return Broken("path_ref", path) with { Fix = fix == reference ? null : fix };
        }

        var broken = new List<BrokenAssetRef>();
        foreach (var id in store.Index.Duplicates())
        {
            var holders = store.Index.HoldersOf(id);
            broken.AddRange(holders.Select(file => new BrokenAssetRef(file, id, "duplicate_id", Candidates: holders)));
        }
        foreach (var holder in await RefHolder.ReadAllAsync(store).ConfigureAwait(false))
        {
            foreach (var reference in holder.Refs)
                if (await CheckAsync(holder.File, null, reference).ConfigureAwait(false) is { } bad) broken.Add(bad);
            if (holder.Problem is { } problem) broken.Add(new BrokenAssetRef(holder.File, null, "unreadable", Problem: problem));
        }
        var unreadable = new List<UnreadableFile>();
        foreach (var (file, text) in await CodeAsync(store, files, unreadable).ConfigureAwait(false))
        {
            foreach (Match match in CodeRefRegex().Matches(text))
            {
                var reference = match.Groups["ref"];
                if (AssetReference.TryParseParts(reference.Value) is { } parts && store.FindKind(parts.Kind) is not null && AssetId.IsValid(parts.Target) &&
                    await CheckAsync(file, text.AsSpan(0, reference.Index).Count('\n') + 1, reference.Value).ConfigureAwait(false) is { } bad)
                {
                    broken.Add(bad);
                }
            }
        }
        broken.AddRange(unreadable.Select(static u => new BrokenAssetRef(u.File, null, "unreadable", Problem: u.Problem)));
        return broken;
    }
}
