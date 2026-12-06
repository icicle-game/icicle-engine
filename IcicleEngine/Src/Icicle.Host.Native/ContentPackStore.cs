using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.IO;
using Microsoft.Win32.SafeHandles;

namespace Icicle.Host.Native;

/// <summary>An opened, header- and TOC-verified immutable <c>.icpak</c> content pack backed by <see cref="RandomAccess"/>.</summary>
public sealed class OpenedContentPack : IDisposable
{
    private readonly SafeFileHandle _handle;
    private int _disposed;

    private OpenedContentPack(string filePath, SafeFileHandle handle, ContentPackHeader header, ContentPackToc toc)
    {
        FilePath = filePath;
        _handle = handle;
        Header = header;
        Toc = toc;
        Layer = new ContentPackLayer(toc, ReadSliceAsync);
    }

    public string FilePath { get; }
    public ContentPackHeader Header { get; }
    public ContentPackToc Toc { get; }
    public ContentPackLayer Layer { get; }

    /// <summary>Opens an <c>.icpak</c> file, validating its 64-byte header, TOC SHA-256, slice bounds, and build timestamp consistency.</summary>
    public static OpenedContentPack Open(string filePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        var full = Path.GetFullPath(filePath);
        var info = new FileInfo(full);
        if (!info.Exists)
            throw new FileNotFoundException($"Content pack \"{filePath}\" does not exist.", full);
        if (!ContentPack.IsSafePackFileName(info.Name))
            throw new InvalidDataException($"Unsafe content pack file name \"{info.Name}\".");

        var handle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        try
        {
            var fileLength = RandomAccess.GetLength(handle);
            var headerBuf = new byte[ContentPack.HeaderSize];
            ReadExactSync(handle, 0, headerBuf);
            var header = ContentPack.ParseHeader(headerBuf, fileLength);

            var tocBytes = new byte[header.TocLength];
            ReadExactSync(handle, header.TocOffset, tocBytes);
            var toc = ContentPack.VerifyAndParseToc(header, tocBytes);

            return new OpenedContentPack(full, handle, header, toc);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Reads a single bounds-checked payload slice via thread-safe <see cref="RandomAccess.ReadAsync"/>.</summary>
    public async Task<byte[]> ReadSliceAsync(ContentPackSlice slice, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (slice.Offset < ContentPack.HeaderSize || slice.Length < 0)
            throw new InvalidDataException($"Invalid content pack slice ({slice.Offset}, {slice.Length}).");
        long sliceEnd;
        try { sliceEnd = checked(slice.Offset + slice.Length); }
        catch (OverflowException ex) { throw new InvalidDataException("Content pack slice offset/length overflow.", ex); }
        if (sliceEnd > Header.TocOffset)
            throw new InvalidDataException($"Content pack slice extends past payload end ({sliceEnd} > {Header.TocOffset}).");

        if (slice.Length == 0)
            return [];

        var len = checked((int)slice.Length);
        var buffer = new byte[len];
        var total = 0;
        while (total < len)
        {
            var n = await RandomAccess.ReadAsync(_handle, buffer.AsMemory(total), slice.Offset + total, cancellationToken).ConfigureAwait(false);
            if (n == 0)
                throw new InvalidDataException($"Unexpected end of content pack \"{Path.GetFileName(FilePath)}\".");
            total += n;
        }

        return buffer;
    }

    private static void ReadExactSync(SafeFileHandle handle, long offset, Span<byte> dest)
    {
        var total = 0;
        while (total < dest.Length)
        {
            var n = RandomAccess.Read(handle, dest[total..], offset + total);
            if (n == 0)
                throw new InvalidDataException("Unexpected end of content pack file.");
            total += n;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _handle.Dispose();
    }
}

/// <summary>
/// A validated collection of mounted <see cref="OpenedContentPack"/> archives ordered by 64-bit build timestamp.
/// Newer packs override older packs; duplicate timestamps fail closed.
/// </summary>
public sealed class ContentPackSet : IDisposable
{
    private readonly OpenedContentPack[] _ascending;
    private readonly OpenedContentPack[] _descending;
    private readonly ContentPackLayer[] _layersAscending;
    private int _disposed;

    private ContentPackSet(OpenedContentPack[] ascending, AssetManifest mergedManifest)
    {
        _ascending = ascending;
        _descending = new OpenedContentPack[ascending.Length];
        _layersAscending = new ContentPackLayer[ascending.Length];
        for (var i = 0; i < ascending.Length; i++)
        {
            _descending[i] = ascending[ascending.Length - 1 - i];
            _layersAscending[i] = ascending[i].Layer;
        }
        MergedManifest = mergedManifest;
    }

    public IReadOnlyList<OpenedContentPack> PacksAscending => _ascending;
    public IReadOnlyList<OpenedContentPack> PacksDescending => _descending;
    public long HighestBuildTimestamp => _descending[0].Toc.BuildTimestamp;
    public IReadOnlyList<long> BuildTimestamps => _ascending.Select(static p => p.Toc.BuildTimestamp).ToArray();
    public AssetManifest MergedManifest { get; }

    /// <summary>Opens all top-level <c>*.icpak</c> files inside <paramref name="directory"/> (rejecting duplicate build timestamps).</summary>
    public static ContentPackSet OpenDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidDataException("Content pack directory path must not be empty.");
        var fullDir = Path.GetFullPath(directory);
        var dirInfo = new DirectoryInfo(fullDir);
        if (!dirInfo.Exists)
            throw new DirectoryNotFoundException($"Content pack directory \"{directory}\" does not exist.");

        var opened = new List<OpenedContentPack>();
        try
        {
            var files = dirInfo.EnumerateFiles($"*{ContentPack.FileExtension}", SearchOption.TopDirectoryOnly)
                .OrderBy(static f => f.Name, StringComparer.Ordinal);
            foreach (var file in files)
                opened.Add(OpenedContentPack.Open(file.FullName));
            return BuildValidated(opened);
        }
        catch
        {
            foreach (var p in opened)
                p.Dispose();
            throw;
        }
    }

    /// <summary>Opens a single <c>.icpak</c> file, a directory of <c>*.icpak</c> files, or a bundle root containing <c>content/*.icpak</c>.</summary>
    public static ContentPackSet OpenPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (File.Exists(full))
        {
            var pack = OpenedContentPack.Open(full);
            try { return BuildValidated([pack]); }
            catch { pack.Dispose(); throw; }
        }
        var rootInfo = new DirectoryInfo(full);
        if (rootInfo.Exists)
        {
            if (rootInfo.EnumerateFiles($"*{ContentPack.FileExtension}", SearchOption.TopDirectoryOnly).Any())
                return OpenDirectory(full);
            var nestedContent = new DirectoryInfo(Path.Combine(full, AssetManifest.ContentDirName));
            if (nestedContent.Exists &&
                nestedContent.EnumerateFiles($"*{ContentPack.FileExtension}", SearchOption.TopDirectoryOnly).Any())
            {
                return OpenDirectory(nestedContent.FullName);
            }
            throw new InvalidDataException($"No \"{ContentPack.FileExtension}\" content packs found in \"{path}\".");
        }
        throw new FileNotFoundException($"Content pack path \"{path}\" does not exist.", full);
    }

    /// <summary>Creates immutable <see cref="LayeredPackAssetSource"/> mounts backed by this pack set.</summary>
    public LayeredPackAssetSource[] CreateSources(IReadOnlyList<AssetMount> mounts)
    {
        ArgumentNullException.ThrowIfNull(mounts);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var sources = new LayeredPackAssetSource[mounts.Count];
        for (var i = 0; i < mounts.Count; i++)
            sources[i] = new LayeredPackAssetSource(mounts[i].Id, mounts[i].Prefix, _layersAscending);
        return sources;
    }

    /// <summary>Reads the active version of every non-deleted customer assembly across mounted packs.</summary>
    public async Task<Dictionary<string, byte[]>> ReadMergedAssembliesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var merged = MergedManifest.Assemblies;
        if (merged is null || merged.Count == 0)
            throw new InvalidDataException("Mounted content packs contain no customer assemblies.");

        var result = new Dictionary<string, byte[]>(merged.Count, StringComparer.Ordinal);
        foreach (var (asmName, entry) in merged)
        {
            OpenedContentPack? owner = null;
            foreach (var pack in _descending)
            {
                if (pack.Toc.Assemblies is { } asms && asms.TryGetValue(asmName, out var sha) &&
                    string.Equals(sha, entry.Sha256, StringComparison.Ordinal))
                {
                    owner = pack;
                    break;
                }
            }
            if (owner is null)
                throw new InvalidDataException($"Assembly \"{asmName}\" was not found in any mounted content pack.");
            var bytes = await owner.Layer.ReadEntryAsync(entry.Sha256, cancellationToken).ConfigureAwait(false);
            if (bytes.LongLength != entry.Bytes)
                throw new InvalidDataException($"Assembly \"{asmName}\" size mismatch.");
            result[asmName] = bytes;
        }
        return result;
    }

    private static ContentPackSet BuildValidated(List<OpenedContentPack> opened)
    {
        if (opened.Count == 0)
            throw new InvalidDataException($"No \"{ContentPack.FileExtension}\" content packs found.");

        var ordered = opened.OrderBy(static p => p.Toc.BuildTimestamp).ToArray();
        var tocs = new ContentPackToc[ordered.Length];
        for (var i = 0; i < ordered.Length; i++)
            tocs[i] = ordered[i].Toc;

        var merged = ContentPackToc.MergeToManifest(tocs);
        return new ContentPackSet(ordered, merged);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            foreach (var pack in _ascending)
                pack.Dispose();
        }
    }
}

/// <summary>Opened published bundle backed by <c>.icpak</c> content packs and either a static or split-loaded <see cref="IPlugin"/>.</summary>
public sealed class OpenedContentBundle : IDisposable
{
    private readonly ContentPackSet _packSet;
    private readonly LoadedSplitGame? _loadedGame;
    private int _disposed;

    internal OpenedContentBundle(
        OpenedProject project,
        ContentPackSet packSet,
        IPlugin game,
        LoadedSplitGame? loadedGame,
        LayeredPackAssetSource primarySource,
        IReadOnlyList<LayeredPackAssetSource> sources,
        string? startSceneAssetPath)
    {
        Project = project;
        _packSet = packSet;
        Game = game;
        _loadedGame = loadedGame;
        PrimarySource = primarySource;
        Sources = sources;
        AssetPlugin = new PluginDefinition(ContentDirectoryPlugin.PluginName, register: [.. sources]);
        StartSceneAssetPath = startSceneAssetPath;
    }

    public OpenedProject Project { get; }
    public IPlugin Game { get; }
    public LayeredPackAssetSource PrimarySource { get; }
    public IReadOnlyList<LayeredPackAssetSource> Sources { get; }
    public IPlugin AssetPlugin { get; }
    public string? StartSceneAssetPath { get; }
    public IReadOnlyList<long> LoadedBuildTimestamps => _packSet.BuildTimestamps;
    public long HighestBuildTimestamp => _packSet.HighestBuildTimestamp;

    /// <summary>Reads and parses a Scene document directly from the newest pack containing it.</summary>
    public Task<JsonObject?> ReadSceneAsync(string? sceneAssetPath = null, CancellationToken cancellationToken = default) =>
        ContentPackStore.ReadSceneFromSourcesAsync(Sources, string.IsNullOrEmpty(sceneAssetPath) ? StartSceneAssetPath : sceneAssetPath, cancellationToken);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _loadedGame?.Dispose();
            _packSet.Dispose();
        }
    }
}

/// <summary>Atomic writer and fail-closed loader for immutable <c>.icpak</c> content packs.</summary>
public static class ContentPackStore
{
    public static bool HasPacks(string directory) =>
        !string.IsNullOrEmpty(directory) &&
        Directory.Exists(directory) &&
        new DirectoryInfo(directory).EnumerateFiles($"*{ContentPack.FileExtension}", SearchOption.TopDirectoryOnly).Any();

    /// <summary>Atomically writes an <c>.icpak</c> archive.</summary>
    public static async Task<(ContentPackHeader Header, ContentPackToc Toc)> WritePackAtomicAsync(
        string destFilePath,
        ContentPackWriteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destFilePath);
        ArgumentNullException.ThrowIfNull(request);

        var full = Path.GetFullPath(destFilePath);
        var fileName = Path.GetFileName(full);
        if (!ContentPack.IsSafePackFileName(fileName))
            throw new InvalidDataException($"Invalid content pack file name \"{fileName}\".");

        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var temp = $"{full}.{Guid.NewGuid():D}.tmp";
        try
        {
            ContentPackHeader header;
            ContentPackToc toc;
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 65536, useAsync: true))
            {
                (header, toc) = await ContentPack.WriteAsync(fs, request, cancellationToken).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            File.Move(temp, full, overwrite: true);
            return (header, toc);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // Preserve original failure.
            }
            throw;
        }
    }

    /// <summary>Opens a static/AOT published bundle backed by <c>.icpak</c> packs in <c>content/</c>.</summary>
    public static Task<OpenedContentBundle> OpenPackBundleAsync(
        string bundleDir,
        IPlugin game,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        return OpenBundleCoreAsync(bundleDir, (_, _) => Task.FromResult<(IPlugin, LoadedSplitGame?)>((game, null)), cancellationToken);
    }

    /// <summary>Opens a desktop split-mode bundle, mounting <c>content/*.icpak</c> and loading customer assemblies from memory.</summary>
    public static Task<OpenedContentBundle> OpenSplitBundleAsync(
        string bundleDir,
        CancellationToken cancellationToken = default) =>
        OpenBundleCoreAsync(
            bundleDir,
            async (packSet, ct) =>
            {
                var entry = packSet.MergedManifest.GameEntry
                    ?? throw new InvalidDataException("Mounted content packs are missing gameEntry.");
                var asmBytes = await packSet.ReadMergedAssembliesAsync(ct).ConfigureAwait(false);
                var loaded = SplitGameLoader.Load(asmBytes, entry);
                return (loaded.Plugin, loaded);
            },
            cancellationToken);

    private static async Task<OpenedContentBundle> OpenBundleCoreAsync(
        string bundleDir,
        Func<ContentPackSet, CancellationToken, Task<(IPlugin Game, LoadedSplitGame? Loaded)>> resolveGame,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(bundleDir);
        var fullBundle = Path.GetFullPath(bundleDir);
        var bundleFs = new RootFs(fullBundle, new RootFsOptions("bundle"));
        var projectText = Encoding.UTF8.GetString(await bundleFs.ReadAsync(ProjectManifestCodec.FileName, cancellationToken).ConfigureAwait(false));
        var projectManifest = ProjectManifestCodec.FromToml(projectText);

        var packSet = ContentPackSet.OpenDirectory(bundleFs.Inside(AssetManifest.ContentDirName));
        LoadedSplitGame? loadedGame = null;
        try
        {
            var (game, loaded) = await resolveGame(packSet, cancellationToken).ConfigureAwait(false);
            loadedGame = loaded;

            var mounts = AssetMounts.ContentMounts(fullBundle, projectManifest);
            var sources = packSet.CreateSources(mounts);
            var primarySource = sources.FirstOrDefault(static s => s.Id == ContentDirectoryPlugin.PluginName) ?? sources[0];
            var opened = await ProjectManifestCodec.OpenProjectAsync(
                fullBundle,
                async path => Encoding.UTF8.GetString(await bundleFs.ReadAsync(path, cancellationToken).ConfigureAwait(false)),
                baked: true,
                readPackedManifest: () => Task.FromResult<AssetManifest?>(packSet.MergedManifest)).ConfigureAwait(false);
            var startScene = await opened.GetStartScenePathAsync().ConfigureAwait(false);
            return new OpenedContentBundle(opened, packSet, game, loadedGame, primarySource, sources, startScene);
        }
        catch
        {
            loadedGame?.Dispose();
            packSet.Dispose();
            throw;
        }
    }

    internal static async Task<JsonObject?> ReadSceneFromSourcesAsync(
        IReadOnlyList<LayeredPackAssetSource> sources,
        string? sceneAssetPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(sceneAssetPath))
            return null;
        var norm = AssetPath.Normalize(sceneAssetPath);
        LayeredPackAssetSource? matched = null;
        foreach (var src in sources)
        {
            if (norm.StartsWith(src.Prefix, StringComparison.Ordinal) &&
                (matched is null || src.Prefix.Length > matched.Prefix.Length))
            {
                matched = src;
            }
        }
        if (matched is null)
            throw new NotFoundError($"No scene \"{sceneAssetPath}\".");
        var rel = norm[matched.Prefix.Length..];
        return await ProjectManifestCodec.ReadSceneRawAsync(
            norm,
            async () => Encoding.UTF8.GetString(await matched.ReadAsync(rel, cancellationToken).ConfigureAwait(false))).ConfigureAwait(false);
    }
}
