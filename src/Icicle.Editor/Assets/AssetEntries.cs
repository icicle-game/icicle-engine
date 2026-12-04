using Icicle.Editor.I18n;

namespace Icicle.Editor.Assets;

/// <summary>A folder or file displayed by the Assets panel.</summary>
public sealed record AssetEntry(string Path, string Name, bool Folder, string Kind);

/// <summary>Primary sort key for files inside the Assets panel.</summary>
public enum AssetOrder
{
    Name,
    Type,
}

/// <summary>Filter and sort options passed to <see cref="AssetEntries.In"/>.</summary>
public sealed record AssetEntriesOptions(
    string Text = "",
    IReadOnlySet<string>? Types = null,
    AssetOrder By = AssetOrder.Name,
    IReadOnlyList<string>? Made = null);

/// <summary>Read-only subset of <see cref="AssetCatalogue"/> required for folder listing and filtering.</summary>
public interface IAssetFileSource
{
    IReadOnlyList<string> Paths { get; }
    string KindOf(string path);
    string NameOf(string path);
    KindLook KindLookOf(string kind);
    bool Matches(string path, string text);
}

/// <summary>Pure folder listing, recursive text/<c>t:</c> type filtering, and sorting for the Assets panel.</summary>
public static class AssetEntries
{
    private static readonly char[] Whitespace = [' ', '\t', '\r', '\n'];

    public static IReadOnlyList<AssetEntry> In(
        IAssetFileSource assets,
        MessageCatalog msg,
        string folder,
        AssetEntriesOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(msg);
        ArgumentNullException.ThrowIfNull(folder);

        var opts = options ?? new AssetEntriesOptions();
        var files = Within(assets.Paths, folder)
            .Select(path => (Path: path, Kind: assets.KindOf(path)))
            .ToList();

        var looks = new Dictionary<string, KindLook>(StringComparer.Ordinal);
        foreach (var (_, kind) in files)
        {
            if (!looks.ContainsKey(kind))
                looks[kind] = assets.KindLookOf(kind);
        }

        AssetEntry ToFileEntry((string Path, string Kind) f) =>
            new(f.Path, assets.NameOf(f.Path), Folder: false, f.Kind);

        int ByName(AssetEntry a, AssetEntry b) => Compare(a.Name, b.Name);
        int ByType(AssetEntry a, AssetEntry b) =>
            Compare(
                looks.TryGetValue(a.Kind, out var la) ? la.Label(msg) : string.Empty,
                looks.TryGetValue(b.Kind, out var lb) ? lb.Label(msg) : string.Empty);
        int InOrder(AssetEntry a, AssetEntry b)
        {
            var primary = opts.By == AssetOrder.Type
                ? (ByType(a, b) is var t && t != 0 ? t : ByName(a, b))
                : (ByName(a, b) is var n && n != 0 ? n : ByType(a, b));
            return primary != 0 ? primary : string.Compare(a.Path, b.Path, StringComparison.Ordinal);
        }

        var words = (opts.Text ?? string.Empty)
            .ToLowerInvariant()
            .Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
        var hasTypes = opts.Types is { Count: > 0 };
        if (words.Length > 0 || hasTypes)
        {
            var typed = words.Where(static w => w.StartsWith("t:", StringComparison.Ordinal))
                .Select(static w => w[2..])
                .ToArray();
            var named = words.Where(static w => !w.StartsWith("t:", StringComparison.Ordinal)).ToArray();

            var filtered = new List<AssetEntry>();
            foreach (var f in files)
            {
                if (hasTypes && !opts.Types!.Contains(f.Kind)) continue;
                var baseLower = Paths.BaseName(f.Path).ToLowerInvariant();
                if (!named.All(w => baseLower.Contains(w, StringComparison.Ordinal) || assets.Matches(f.Path, w)))
                    continue;
                if (!typed.All(w => looks[f.Kind].Matches(w, msg)))
                    continue;
                filtered.Add(ToFileEntry(f));
            }
            filtered.Sort(InOrder);
            return filtered;
        }

        var under = folder.Length == 0 ? 0 : folder.Length + 1;
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, _) in files)
        {
            var slash = path.IndexOf('/', under);
            if (slash >= 0) folders.Add(path[..slash]);
        }
        if (opts.Made is not null)
        {
            foreach (var m in Within(opts.Made, folder))
            {
                var withSlash = m + "/";
                var slash = withSlash.IndexOf('/', under);
                if (slash >= 0) folders.Add(withSlash[..slash]);
            }
        }

        var dirs = folders
            .Select(static p => new AssetEntry(p, Paths.BaseName(p), Folder: true, Kind: string.Empty))
            .ToList();
        dirs.Sort(ByName);

        var here = files
            .Where(f => string.Equals(Paths.FolderOf(f.Path), folder, StringComparison.Ordinal))
            .Select(ToFileEntry)
            .ToList();
        here.Sort(InOrder);

        var result = new List<AssetEntry>(dirs.Count + here.Count);
        result.AddRange(dirs);
        result.AddRange(here);
        return result;
    }

    /// <summary>Distinct asset kinds appearing under <paramref name="folder"/>, ordered by localized label.</summary>
    public static IReadOnlyList<string> TypesIn(IAssetFileSource assets, MessageCatalog msg, string folder)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(msg);
        ArgumentNullException.ThrowIfNull(folder);

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Within(assets.Paths, folder))
            set.Add(assets.KindOf(path));
        var list = set.ToList();
        list.Sort((a, b) => Compare(assets.KindLookOf(a).Label(msg), assets.KindLookOf(b).Label(msg)));
        return list;
    }

    private static IEnumerable<string> Within(IReadOnlyList<string> paths, string folder)
    {
        if (folder.Length == 0) return paths;
        var prefix = folder + "/";
        return paths.Where(p => p.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static int Compare(string a, string b)
    {
        var ci = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        return ci != 0 ? ci : string.Compare(a, b, StringComparison.Ordinal);
    }
}
