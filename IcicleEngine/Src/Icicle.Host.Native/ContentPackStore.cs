using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.IO;
using Microsoft.Win32.SafeHandles;

namespace Icicle.Host.Native;

/// <summary>An opened, header- and TOC-verified immutable <c>.icpak</c> content pack backed by <see cref="RandomAccess"/>.</summary>
public sealed class OpenedContentPack : IDisposable
{
    public const long MaxSignatureFileBytes = 4096;
    private readonly SafeFileHandle _handle;
    private int _disposed;

    private OpenedContentPack(string filePath, SafeFileHandle handle, ContentPackHeader header, ContentPackToc toc)
    {
        FilePath = filePath;
        _handle = handle;
        Header = header;
        Toc = toc;
        Layer = new ContentPackLayer(toc, ReadVerifiedSliceAsync);
    }

    public string FilePath { get; }
    public ContentPackHeader Header { get; }
    public ContentPackToc Toc { get; }
    public ContentPackLayer Layer { get; }

    /// <summary>
    /// Opens an <c>.icpak</c> file, rejecting symlinks, verifying its 64-byte header, optional ECDSA NIST P-256 signature,
    /// TOC SHA-256, slice bounds, build timestamp consistency, and optional engine version range.
    /// </summary>
    public static OpenedContentPack Open(
        string filePath,
        string? publicKeyPem = null,
        string? trustedHeaderSha256Hex = null,
        string? engineVersion = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        var full = Path.GetFullPath(filePath);
        var info = new FileInfo(full);
        if (!info.Exists)
            throw new FileNotFoundException($"Content pack \"{filePath}\" does not exist.", full);
        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Content pack \"{info.Name}\" must not be a symbolic link.");
        if (!ContentPack.IsSafePackFileName(info.Name))
            throw new InvalidDataException($"Unsafe content pack file name \"{info.Name}\".");

        var handle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        try
        {
            var fileLength = RandomAccess.GetLength(handle);
            var headerBuf = new byte[ContentPack.HeaderSize];
            ReadExactSync(handle, 0, headerBuf);
            var header = ContentPack.ParseHeader(headerBuf, fileLength);

            if (string.IsNullOrWhiteSpace(publicKeyPem) && !string.IsNullOrWhiteSpace(trustedHeaderSha256Hex))
                throw new InvalidDataException("trustedHeaderSha256Hex requires publicKeyPem to be set.");

            if (!string.IsNullOrWhiteSpace(publicKeyPem))
            {
                var isPinnedBase = !string.IsNullOrWhiteSpace(trustedHeaderSha256Hex) &&
                                   ContentPack.VerifyPayloadHash(header.RawBytes, trustedHeaderSha256Hex);
                if (!isPinnedBase)
                {
                    var sigPath = full + ContentPack.SignatureExtension;
                    var sigInfo = new FileInfo(sigPath);
                    if (!sigInfo.Exists)
                        throw new InvalidDataException($"Missing signature file \"{sigInfo.Name}\" for content pack \"{info.Name}\".");
                    if (sigInfo.LinkTarget is not null || (sigInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"Signature file \"{sigInfo.Name}\" must not be a symbolic link.");
                    if (sigInfo.Length == 0 || sigInfo.Length > MaxSignatureFileBytes)
                        throw new InvalidDataException($"Signature file \"{sigInfo.Name}\" exceeds allowed size ({MaxSignatureFileBytes} bytes).");
                    var sigBuf = new byte[(int)sigInfo.Length];
                    using (var sigHandle = File.OpenHandle(sigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        var actualLen = RandomAccess.GetLength(sigHandle);
                        if (actualLen != sigBuf.Length)
                            throw new InvalidDataException($"Signature file \"{sigInfo.Name}\" changed size during read.");
                        ReadExactSync(sigHandle, 0, sigBuf);
                    }
                    var sigText = Encoding.UTF8.GetString(sigBuf);
                    if (!PatchSignature.Verify(header.RawBytes, sigText, publicKeyPem))
                        throw new InvalidDataException($"Content pack \"{info.Name}\" signature verification failed.");
                }
            }

            var tocBytes = new byte[header.TocLength];
            ReadExactSync(handle, header.TocOffset, tocBytes);
            var toc = ContentPack.VerifyAndParseToc(header, tocBytes);

            if (!string.IsNullOrWhiteSpace(engineVersion) && !toc.IsEngineCompatible(engineVersion))
                throw new InvalidDataException($"Content pack \"{info.Name}\" (ts={toc.BuildTimestamp}) is incompatible with engine version \"{engineVersion}\".");

            return new OpenedContentPack(full, handle, header, toc);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Reads a single verified payload slice via thread-safe <see cref="RandomAccess.ReadAsync"/> and checks its full SHA-256.</summary>
    public async Task<byte[]> ReadVerifiedSliceAsync(
        ContentPackSlice slice,
        string expectedSha256Hex,
        CancellationToken cancellationToken = default)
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
        {
            if (!ContentPack.VerifyPayloadHash([], expectedSha256Hex))
                throw new InvalidDataException($"Empty content pack slice SHA-256 mismatch for \"{expectedSha256Hex}\".");
            return [];
        }

        var len = checked((int)slice.Length);
        var buffer = new byte[len];
        var total = 0;
        while (total < len)
        {
            var n = await RandomAccess.ReadAsync(_handle, buffer.AsMemory(total), slice.Offset + total, cancellationToken).ConfigureAwait(false);
            if (n == 0)
                throw new InvalidDataException($"Unexpected end of content pack \"{Path.GetFileName(FilePath)}\" reading \"{expectedSha256Hex}\".");
            total += n;
        }

        if (!ContentPack.VerifyPayloadHash(buffer, expectedSha256Hex))
            throw new InvalidDataException($"Content pack \"{Path.GetFileName(FilePath)}\" payload SHA-256 mismatch for \"{expectedSha256Hex}\".");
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

    /// <summary>Opens all top-level <c>*.icpak</c> files across <paramref name="directories"/> (rejecting symlinks and duplicate build timestamps).</summary>
    public static ContentPackSet OpenFromDirectories(
        IReadOnlyList<string> directories,
        string? publicKeyPem = null,
        string? trustedBaseHeaderSha256 = null,
        string? engineVersion = null)
    {
        ArgumentNullException.ThrowIfNull(directories);
        var requirePinnedBase = !string.IsNullOrWhiteSpace(trustedBaseHeaderSha256);
        if (requirePinnedBase && string.IsNullOrWhiteSpace(publicKeyPem))
            throw new InvalidDataException("trustedBaseHeaderSha256 requires publicKeyPem to be set.");

        var opened = new List<OpenedContentPack>();
        try
        {
            var seenDirs = new HashSet<string>(
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var sawPinnedBase = false;
            var dirIndex = 0;
            foreach (var rawDir in directories)
            {
                if (string.IsNullOrWhiteSpace(rawDir))
                    throw new InvalidDataException("Content pack directory path must not be empty.");
                var fullDir = Path.GetFullPath(rawDir);
                if (!seenDirs.Add(fullDir))
                    continue;
                var dirInfo = new DirectoryInfo(fullDir);
                if (!dirInfo.Exists)
                    throw new DirectoryNotFoundException($"Content pack directory \"{rawDir}\" does not exist.");
                ContentPackStore.RejectDirectorySymlink(dirInfo, rawDir);

                // Only the primary base directory (index 0, content/) may satisfy BasePackHeaderSha256 without a .sig file.
                var pinnedForDir = dirIndex == 0 ? trustedBaseHeaderSha256 : null;
                var files = dirInfo.EnumerateFiles($"*{ContentPack.FileExtension}", SearchOption.TopDirectoryOnly)
                    .OrderBy(static f => f.Name, StringComparer.Ordinal);
                foreach (var file in files)
                {
                    var pack = OpenedContentPack.Open(file.FullName, publicKeyPem, pinnedForDir, engineVersion);
                    opened.Add(pack);
                    if (dirIndex == 0 && requirePinnedBase &&
                        ContentPack.VerifyPayloadHash(pack.Header.RawBytes, trustedBaseHeaderSha256!))
                    {
                        sawPinnedBase = true;
                    }
                }
                dirIndex++;
            }

            if (requirePinnedBase && !sawPinnedBase)
                throw new InvalidDataException("Pinned base content pack matching BasePackHeaderSha256 was not found in the primary content directory.");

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
    public static ContentPackSet OpenPath(
        string path,
        string? publicKeyPem = null,
        string? trustedBaseHeaderSha256 = null,
        string? engineVersion = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (File.Exists(full))
        {
            var pack = OpenedContentPack.Open(full, publicKeyPem, trustedBaseHeaderSha256, engineVersion);
            try { return BuildValidated([pack]); }
            catch { pack.Dispose(); throw; }
        }
        var rootInfo = new DirectoryInfo(full);
        if (rootInfo.Exists)
        {
            ContentPackStore.RejectDirectorySymlink(rootInfo, path);
            if (rootInfo.EnumerateFiles($"*{ContentPack.FileExtension}", SearchOption.TopDirectoryOnly).Any())
                return OpenFromDirectories([full], publicKeyPem, trustedBaseHeaderSha256, engineVersion);
            var nestedContent = new DirectoryInfo(Path.Combine(full, AssetManifest.ContentDirName));
            if (nestedContent.Exists)
            {
                ContentPackStore.RejectDirectorySymlink(nestedContent, nestedContent.FullName);
                if (nestedContent.EnumerateFiles($"*{ContentPack.FileExtension}", SearchOption.TopDirectoryOnly).Any())
                    return OpenFromDirectories([nestedContent.FullName], publicKeyPem, trustedBaseHeaderSha256, engineVersion);
            }
            throw new InvalidDataException($"No \"{ContentPack.FileExtension}\" content packs found in \"{path}\".");
        }
        if (rootInfo.LinkTarget is not null || (rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Content pack path \"{path}\" must not be a symbolic link.");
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

    /// <summary>Reads and SHA-256 verifies the active version of every non-deleted customer assembly across mounted packs.</summary>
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

        // Validates strictly unique 64-bit build timestamps and computes effective merged manifest.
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

/// <summary>Options for opening a desktop split-mode bundle backed by <c>.icpak</c> content packs.</summary>
public sealed record SplitBundleOptions
{
    public required string BundleDir { get; init; }
    /// <summary>Optional extra directory containing additional <c>*.icpak</c> packs (e.g. writable update folder). Must exist when supplied.</summary>
    public string? PatchDir { get; init; }
    public required string EngineVersion { get; init; }
    /// <summary>Optional ECDSA NIST P-256 SPKI public key PEM. When supplied, every pack other than the pinned base pack must pass <c>.icpak.sig</c> verification.</summary>
    public string? PublicKeyPem { get; init; }
    /// <summary>Optional 64-char SHA-256 of the base pack's 64-byte header embedded during <c>icicle publish --pub-key</c>.</summary>
    public string? BasePackHeaderSha256 { get; init; }
    /// <summary>Enforces the no-JIT guard (always enforced on iOS, tvOS, and MacCatalyst).</summary>
    public bool NoJit { get; init; }
    /// <summary>Optional override for testing dynamic-code detection.</summary>
    public Func<bool>? IsDynamicCodeCompiled { get; init; }
}

/// <summary>Opened split-mode bundle owning its mounted <see cref="ContentPackSet"/> and collectible pure-IL <see cref="LoadedSplitGame"/>.</summary>
public sealed class OpenedSplitBundle : IDisposable
{
    private readonly ContentPackSet _packSet;
    private readonly LoadedSplitGame _loadedGame;
    private int _disposed;

    internal OpenedSplitBundle(
        OpenedProject project,
        ContentPackSet packSet,
        LoadedSplitGame loadedGame,
        LayeredPackAssetSource primarySource,
        IReadOnlyList<LayeredPackAssetSource> sources,
        string? startSceneAssetPath)
    {
        Project = project;
        _packSet = packSet;
        _loadedGame = loadedGame;
        PrimarySource = primarySource;
        Sources = sources;
        AssetPlugin = new PluginDefinition(ContentDirectoryPlugin.PluginName, register: [.. sources]);
        StartSceneAssetPath = startSceneAssetPath;
    }

    public OpenedProject Project { get; }
    public IPlugin Game => _loadedGame.Plugin;
    public LayeredPackAssetSource PrimarySource { get; }
    public IReadOnlyList<LayeredPackAssetSource> Sources { get; }
    public IPlugin AssetPlugin { get; }
    public string? StartSceneAssetPath { get; }
    public IReadOnlyList<long> LoadedBuildTimestamps => _packSet.BuildTimestamps;
    public long HighestBuildTimestamp => _packSet.HighestBuildTimestamp;

    /// <summary>Reads and parses a Scene document directly from the newest pack containing it (SHA-256 verified).</summary>
    public Task<JsonObject?> ReadSceneAsync(string? sceneAssetPath = null, CancellationToken cancellationToken = default) =>
        ContentPackStore.ReadSceneFromSourcesAsync(Sources, string.IsNullOrEmpty(sceneAssetPath) ? StartSceneAssetPath : sceneAssetPath, cancellationToken);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _loadedGame.Dispose();
            _packSet.Dispose();
        }
    }
}

/// <summary>Opened static/AOT bundle backed by one or more versioned <c>.icpak</c> content packs.</summary>
public sealed class OpenedPackBundle : IDisposable
{
    private readonly ContentPackSet _packSet;
    private int _disposed;

    internal OpenedPackBundle(
        OpenedProject project,
        ContentPackSet packSet,
        IPlugin game,
        IReadOnlyList<LayeredPackAssetSource> sources,
        string? startSceneAssetPath)
    {
        Project = project;
        _packSet = packSet;
        Game = game;
        Sources = sources;
        AssetPlugin = new PluginDefinition(ContentDirectoryPlugin.PluginName, register: [.. sources]);
        StartSceneAssetPath = startSceneAssetPath;
    }

    public OpenedProject Project { get; }
    public IPlugin Game { get; }
    public IReadOnlyList<LayeredPackAssetSource> Sources { get; }
    public IPlugin AssetPlugin { get; }
    public string? StartSceneAssetPath { get; }
    public IReadOnlyList<long> LoadedBuildTimestamps => _packSet.BuildTimestamps;
    public long HighestBuildTimestamp => _packSet.HighestBuildTimestamp;

    public Task<JsonObject?> ReadSceneAsync(string? sceneAssetPath = null, CancellationToken cancellationToken = default) =>
        ContentPackStore.ReadSceneFromSourcesAsync(Sources, string.IsNullOrEmpty(sceneAssetPath) ? StartSceneAssetPath : sceneAssetPath, cancellationToken);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _packSet.Dispose();
    }
}

/// <summary>Atomic writer and fail-closed loader for immutable versioned <c>.icpak</c> content packs.</summary>
public static class ContentPackStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static bool HasPacks(string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return false;
        var info = new DirectoryInfo(directory);
        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            return false;
        return info.EnumerateFiles($"*{ContentPack.FileExtension}", SearchOption.TopDirectoryOnly).Any();
    }

    /// <summary>Atomically writes an <c>.icpak</c> archive (and optional <c>.icpak.sig</c> over its 64-byte header).</summary>
    public static async Task<(ContentPackHeader Header, ContentPackToc Toc)> WritePackAtomicAsync(
        string destFilePath,
        ContentPackWriteRequest request,
        string? privateKeyPem = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destFilePath);
        ArgumentNullException.ThrowIfNull(request);

        var full = Path.GetFullPath(destFilePath);
        var fileName = Path.GetFileName(full);
        if (!ContentPack.IsSafePackFileName(fileName))
            throw new InvalidDataException($"Invalid content pack file name \"{fileName}\".");
        RejectSymlink(full, "content pack");
        var sigPath = full + ContentPack.SignatureExtension;
        if (!string.IsNullOrWhiteSpace(privateKeyPem))
            RejectSymlink(sigPath, "content pack signature");

        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
        {
            RejectDirectorySymlink(new DirectoryInfo(parent), parent);
            Directory.CreateDirectory(parent);
        }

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

            if (!string.IsNullOrWhiteSpace(privateKeyPem))
            {
                var signature = PatchSignature.Sign(header.RawBytes, privateKeyPem);
                await AtomicFile.WriteWholeAsync(sigPath, Utf8NoBom.GetBytes(signature), cancellationToken).ConfigureAwait(false);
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

    /// <summary>Opens a static/AOT published bundle backed by versioned <c>.icpak</c> packs in <c>content/</c> (and optional <paramref name="patchDir"/>).</summary>
    public static async Task<OpenedPackBundle> OpenPackBundleAsync(
        string bundleDir,
        IPlugin game,
        string? patchDir = null,
        string? engineVersion = null,
        string? publicKeyPem = null,
        string? basePackHeaderSha256 = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(bundleDir);
        ArgumentNullException.ThrowIfNull(game);

        var fullBundle = Path.GetFullPath(bundleDir);
        var bundleFs = new RootFs(fullBundle, new RootFsOptions("bundle"));
        var projectText = Encoding.UTF8.GetString(await bundleFs.ReadAsync(ProjectManifestCodec.FileName, cancellationToken).ConfigureAwait(false));
        var projectManifest = ProjectManifestCodec.FromToml(projectText);

        var dirs = BuildPackDirectories(bundleFs, patchDir);
        var packSet = ContentPackSet.OpenFromDirectories(dirs, publicKeyPem, basePackHeaderSha256, engineVersion);
        try
        {
            var mounts = AssetMounts.ContentMounts(fullBundle, projectManifest);
            var sources = packSet.CreateSources(mounts);
            var opened = await OpenMergedProjectAsync(fullBundle, bundleFs, packSet.MergedManifest).ConfigureAwait(false);
            var startScene = await opened.GetStartScenePathAsync().ConfigureAwait(false);
            return new OpenedPackBundle(opened, packSet, game, sources, startScene);
        }
        catch
        {
            packSet.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens a desktop split-mode bundle, mounting all <c>*.icpak</c> archives in <c>content/</c> (and optional <see cref="SplitBundleOptions.PatchDir"/>)
    /// sorted by 64-bit build timestamp with newest-pack-wins override, strictly verifying signatures, hashes, and pure-IL assemblies.
    /// </summary>
    public static async Task<OpenedSplitBundle> OpenSplitBundleAsync(
        SplitBundleOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var fullBundle = Path.GetFullPath(options.BundleDir);
        var bundleFs = new RootFs(fullBundle, new RootFsOptions("bundle"));
        var projectText = Encoding.UTF8.GetString(await bundleFs.ReadAsync(ProjectManifestCodec.FileName, cancellationToken).ConfigureAwait(false));
        var projectManifest = ProjectManifestCodec.FromToml(projectText);

        var dirs = BuildPackDirectories(bundleFs, options.PatchDir);
        var packSet = ContentPackSet.OpenFromDirectories(
            dirs,
            options.PublicKeyPem,
            options.BasePackHeaderSha256,
            options.EngineVersion);
        LoadedSplitGame? loadedGame = null;
        try
        {
            var entry = packSet.MergedManifest.GameEntry
                ?? throw new InvalidDataException("Mounted content packs are missing gameEntry.");
            var asmBytes = await packSet.ReadMergedAssembliesAsync(cancellationToken).ConfigureAwait(false);
            loadedGame = SplitGameLoader.Load(asmBytes, entry, options.NoJit, options.IsDynamicCodeCompiled);

            var mounts = AssetMounts.ContentMounts(fullBundle, projectManifest);
            var sources = packSet.CreateSources(mounts);
            var primarySource = sources.FirstOrDefault(static s => s.Id == ContentDirectoryPlugin.PluginName) ?? sources[0];
            var opened = await OpenMergedProjectAsync(fullBundle, bundleFs, packSet.MergedManifest).ConfigureAwait(false);
            var startScene = await opened.GetStartScenePathAsync().ConfigureAwait(false);
            return new OpenedSplitBundle(opened, packSet, loadedGame, primarySource, sources, startScene);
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

    private static List<string> BuildPackDirectories(RootFs bundleFs, string? patchDir)
    {
        var dirs = new List<string>(2) { bundleFs.Inside(AssetManifest.ContentDirName) };
        if (!string.IsNullOrWhiteSpace(patchDir))
            dirs.Add(Path.GetFullPath(patchDir));
        return dirs;
    }

    private static Task<OpenedProject> OpenMergedProjectAsync(string bundleDir, RootFs bundleFs, AssetManifest merged)
    {
        var effectiveJson = merged.ToJsonString();
        return ProjectManifestCodec.OpenProjectAsync(
            bundleDir,
            async path => string.Equals(path, AssetManifest.ManifestRelativePath, StringComparison.Ordinal)
                ? effectiveJson
                : Encoding.UTF8.GetString(await bundleFs.ReadAsync(path).ConfigureAwait(false)),
            baked: true);
    }

    internal static void RejectDirectorySymlink(DirectoryInfo dirInfo, string displayPath)
    {
        if (dirInfo.LinkTarget is not null || (dirInfo.Exists && (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new InvalidDataException($"Content pack directory \"{displayPath}\" must not be a symbolic link.");
    }

    internal static void RejectSymlink(string fullPath, string label)
    {
        var info = new FileInfo(fullPath);
        if (info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new InvalidDataException($"The {label} file \"{info.Name}\" must not be a symbolic link.");
    }
}
