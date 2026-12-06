using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Native;
using Icicle.IO;

namespace Icicle.Cli;

public sealed record BuildPatchOptions
{
    public required string ProjectDir { get; init; }
    /// <summary>Base published bundle directory (containing <c>content/*.icpak</c>), directory of <c>*.icpak</c> files, or single <c>.icpak</c> file.</summary>
    public required string BasePath { get; init; }
    /// <summary>Output directory (writes <c>patch-&lt;timestamp&gt;.icpak</c>) or explicit destination <c>.icpak</c> file path.</summary>
    public required string OutPath { get; init; }
    /// <summary>Optional positive 64-bit build timestamp (defaults to current UTC Unix ms); must be strictly greater than the base highest build timestamp.</summary>
    public long? BuildTimestamp { get; init; }
    public string? Name { get; init; }
    public string? MinEngineVersion { get; init; }
    public string? MaxEngineVersion { get; init; }
    public string? PrivateKeyPem { get; init; }
    public bool AssetsOnly { get; init; }
    public bool IncludeFonts { get; init; }
    public string? RepoRoot { get; init; }
    public IPlugin? GamePlugin { get; init; }
    public IReadOnlyList<PluginRef>? ExtraPlugins { get; init; }
    public PublishProcessRunner? RunProcess { get; init; }
}

public sealed record BuildPatchResult(
    long BuildTimestamp,
    string PackPath,
    string? SignaturePath,
    string HeaderSha256,
    int AddedAssets,
    int ChangedAssets,
    int DeletedEntries,
    int UpdatedAssemblies,
    int UnchangedSkipped,
    bool Signed)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["ok"] = true,
            ["buildTimestamp"] = BuildTimestamp,
            ["packPath"] = PackPath,
            ["headerSha256"] = HeaderSha256,
            ["addedAssets"] = AddedAssets,
            ["changedAssets"] = ChangedAssets,
            ["deletedEntries"] = DeletedEntries,
            ["updatedAssemblies"] = UpdatedAssemblies,
            ["unchangedSkipped"] = UnchangedSkipped,
            ["signed"] = Signed,
        };
        if (SignaturePath is not null)
            obj["signaturePath"] = SignaturePath;
        return obj;
    }
}

/// <summary>Generates ECDSA NIST P-256 signing keys and incremental <c>.icpak</c> delta packs stamped with 64-bit build timestamps.</summary>
public static class Patch
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly StringComparison PathCmp =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Generates a new ECDSA NIST P-256 key pair, writing the private key atomically with <c>0600</c> Unix permissions.</summary>
    public static async Task<(string PrivateKeyPath, string PublicKeyPath)> GenerateKeyPairAsync(
        string privateKeyPath,
        string publicKeyPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPath);

        var fullPriv = Path.GetFullPath(privateKeyPath);
        var fullPub = Path.GetFullPath(publicKeyPath);
        EnsureNotSymlinkIfExists(fullPriv, "private key");
        EnsureNotSymlinkIfExists(fullPub, "public key");

        var (privPem, pubPem) = PatchSignature.GenerateKeyPairPem();
        var privBytes = Utf8NoBom.GetBytes(privPem);
        var privParent = Path.GetDirectoryName(fullPriv);
        if (!string.IsNullOrEmpty(privParent))
            Directory.CreateDirectory(privParent);
        if (OperatingSystem.IsWindows())
        {
            await AtomicFile.WriteWholeAsync(fullPriv, privBytes, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var tempPriv = $"{fullPriv}.{Guid.NewGuid():D}.tmp";
            try
            {
                await using (var fs = new FileStream(tempPriv, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                }))
                {
                    await fs.WriteAsync(privBytes, cancellationToken).ConfigureAwait(false);
                }
                File.Move(tempPriv, fullPriv, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempPriv)) File.Delete(tempPriv); }
                catch { }
                throw;
            }
        }
        await AtomicFile.WriteWholeAsync(fullPub, Utf8NoBom.GetBytes(pubPem), cancellationToken).ConfigureAwait(false);
        return (fullPriv, fullPub);
    }

    /// <summary>Builds a single immutable delta <c>.icpak</c> archive (and optional <c>.icpak.sig</c>) against the merged state of <see cref="BuildPatchOptions.BasePath"/>.</summary>
    public static async Task<BuildPatchResult> BuildPatchAsync(
        BuildPatchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var buildTimestamp = options.BuildTimestamp ?? ContentPack.CurrentBuildTimestamp();
        if (buildTimestamp <= 0)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Invalid 64-bit build timestamp {buildTimestamp}; expected a positive Int64 integer.");
        }

        string? minEngine = null;
        (int Major, int Minor, int Patch)? minVer = null;
        if (!string.IsNullOrWhiteSpace(options.MinEngineVersion))
        {
            minEngine = options.MinEngineVersion.Trim();
            if (!PatchManifest.TryParseCoreSemVer(minEngine, out var parsed))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid --min-engine version \"{options.MinEngineVersion}\".");
            minVer = parsed;
        }
        string? maxEngine = null;
        if (!string.IsNullOrWhiteSpace(options.MaxEngineVersion))
        {
            maxEngine = options.MaxEngineVersion.Trim();
            if (!PatchManifest.TryParseCoreSemVer(maxEngine, out var parsed))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid --max-engine version \"{options.MaxEngineVersion}\".");
            if (minVer is { } mn && mn.CompareTo(parsed) > 0)
                throw new IcicleError(IcicleErrorCodes.InvalidInput, "--min-engine must not be greater than --max-engine.");
        }

        var privateKeyPem = string.IsNullOrWhiteSpace(options.PrivateKeyPem) ? null : options.PrivateKeyPem;
        if (privateKeyPem is not null)
            ValidatePrivateKeyPem(privateKeyPem);

        if (string.IsNullOrWhiteSpace(options.BasePath))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "--base is required.");
        if (string.IsNullOrWhiteSpace(options.OutPath))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "--out is required.");

        AssetManifest baseManifest;
        long baseHighest;
        string[] basePackPaths;
        try
        {
            using var baseSet = ContentPackSet.OpenPath(options.BasePath);
            baseManifest = baseSet.MergedManifest;
            baseHighest = baseSet.HighestBuildTimestamp;
            basePackPaths = baseSet.PacksAscending.Select(static p => p.FilePath).ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or FormatException or System.Text.Json.JsonException)
        {
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid base content packs \"{options.BasePath}\": {ex.Message}");
        }

        if (buildTimestamp <= baseHighest)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Patch build timestamp {buildTimestamp} must be strictly greater than base highest build timestamp {baseHighest}.");
        }

        var outPackPath = ResolveOutputPackPath(options.OutPath, buildTimestamp, basePackPaths);

        var projectDir = Path.GetFullPath(options.ProjectDir);
        var opened = await GameLoader.OpenProjectAsync(projectDir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(IcicleErrorCodes.InvalidInput, $"\"{options.ProjectDir}\" is not a Project directory.");

        var bundleName = ResolveBundleName(options.Name, baseManifest, projectDir);
        Publish.ValidateBundleName(bundleName);

        var extraPlugins = options.ExtraPlugins ?? CliEnginePlugins.OfflineAssets;
        var collected = await ProjectBaker.CollectContentAsync(projectDir, extraPlugins, options.GamePlugin, cancellationToken).ConfigureAwait(false);
        if (collected.Problems.Count > 0)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, string.Join(Environment.NewLine, collected.Problems));

        Dictionary<string, byte[]>? curAssemblies = null;
        ContentGameEntry? curGameEntry = null;
        if (!options.AssetsOnly)
        {
            var repoRoot = options.RepoRoot ?? Publish.FindRepoRoot()
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate the Icicle engine source root (IcicleEngine.slnx).");
            var codeDir = Path.Combine(projectDir, opened.Manifest.CodeDir);
            var entryRel = await opened.GetGamePathAsync().ConfigureAwait(false);
            var entryFull = Path.GetFullPath(Path.Combine(projectDir, entryRel));
            if (!File.Exists(entryFull))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Game entry \"{entryRel}\" does not exist.");

            var sources = Publish.CollectCSharpSources(codeDir);
            var userRefs = Publish.DiscoverUserProjectReferences(projectDir, repoRoot);
            var allScanSources = Publish.CollectScanSources(sources, userRefs);
            var assetsDir = Path.Combine(projectDir, opened.Manifest.AssetsDir);
            var features = Publish.DetectFeatures(allScanSources, assetsDir, includeImporters: false, includeFonts: options.IncludeFonts);
            var runner = options.RunProcess ?? Publish.DefaultProcessRunner;

            (curAssemblies, curGameEntry) = await Publish.BuildCustomerAssembliesAsync(
                bundleName,
                projectDir,
                repoRoot,
                codeDir,
                sources,
                entryFull,
                features,
                userRefs,
                runner,
                cancellationToken).ConfigureAwait(false);
        }

        var patchAssets = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var patchIds = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var patchChunks = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var patchAssemblies = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var deleted = new SortedSet<string>(StringComparer.Ordinal);

        int addedAssets = 0, changedAssets = 0, updatedAssemblies = 0, unchangedSkipped = 0;

        foreach (var (key, bytes) in collected.Assets)
        {
            var sha = Sha256Hex(bytes);
            if (!baseManifest.Assets.TryGetValue(key, out var baseSha))
            {
                addedAssets++;
                patchAssets[key] = bytes;
            }
            else if (!string.Equals(sha, baseSha, StringComparison.Ordinal))
            {
                changedAssets++;
                patchAssets[key] = bytes;
            }
            else
            {
                unchangedSkipped++;
            }
        }
        foreach (var key in baseManifest.Assets.Keys)
        {
            if (!collected.Assets.ContainsKey(key))
                deleted.Add(key);
        }

        foreach (var (key, bytes) in collected.Chunks)
        {
            var sha = Sha256Hex(bytes);
            if (baseManifest.Chunks is null ||
                !baseManifest.Chunks.TryGetValue(key, out var baseSha) ||
                !string.Equals(sha, baseSha, StringComparison.Ordinal))
            {
                patchChunks[key] = bytes;
            }
            else
            {
                unchangedSkipped++;
            }
        }
        if (baseManifest.Chunks is not null)
        {
            foreach (var key in baseManifest.Chunks.Keys)
            {
                if (!collected.Chunks.ContainsKey(key) && !collected.Assets.ContainsKey(key))
                    deleted.Add(key);
            }
        }

        foreach (var (key, id) in collected.Ids)
        {
            if (!baseManifest.Ids.TryGetValue(key, out var baseId) || !string.Equals(id, baseId, StringComparison.Ordinal))
                patchIds[key] = id;
        }
        foreach (var key in baseManifest.Ids.Keys)
        {
            if (!collected.Ids.ContainsKey(key) && !collected.Assets.ContainsKey(key))
                deleted.Add(key);
        }

        // Preserve any surviving sub-key (`file#sub`) whose parent key was tombstoned in the same pack.
        if (deleted.Count > 0)
        {
            foreach (var (key, bytes) in collected.Assets)
            {
                if (!patchAssets.ContainsKey(key) && AssetManifest.IsDeletedKey(deleted, key))
                    patchAssets[key] = bytes;
            }
            foreach (var (key, bytes) in collected.Chunks)
            {
                if (!patchChunks.ContainsKey(key) && AssetManifest.IsDeletedKey(deleted, key))
                    patchChunks[key] = bytes;
            }
            foreach (var (key, id) in collected.Ids)
            {
                if (!patchIds.ContainsKey(key) && AssetManifest.IsDeletedKey(deleted, key))
                    patchIds[key] = id;
            }
        }

        ContentGameEntry? patchGameEntry = null;
        if (curAssemblies is not null)
        {
            foreach (var (asmName, bytes) in curAssemblies)
            {
                var sha = Sha256Hex(bytes);
                if (baseManifest.Assemblies is not null &&
                    baseManifest.Assemblies.TryGetValue(asmName, out var baseEntry) &&
                    string.Equals(sha, baseEntry.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    bytes.LongLength == baseEntry.Bytes)
                {
                    unchangedSkipped++;
                }
                else
                {
                    updatedAssemblies++;
                    patchAssemblies[asmName] = bytes;
                }
            }
            if (baseManifest.Assemblies is not null)
            {
                foreach (var asmName in baseManifest.Assemblies.Keys)
                {
                    if (!curAssemblies.ContainsKey(asmName))
                        deleted.Add(asmName);
                }
            }
            if (curGameEntry is not null && curGameEntry != baseManifest.GameEntry)
                patchGameEntry = curGameEntry;
        }

        var (header, _) = await ContentPackStore.WritePackAtomicAsync(
            outPackPath,
            new ContentPackWriteRequest
            {
                BuildTimestamp = buildTimestamp,
                Assets = patchAssets,
                Ids = patchIds.Count > 0 ? patchIds : null,
                Chunks = patchChunks.Count > 0 ? patchChunks : null,
                Assemblies = patchAssemblies.Count > 0 ? patchAssemblies : null,
                GameEntry = patchGameEntry,
                Deleted = deleted.Count > 0 ? deleted.ToArray() : null,
                MinEngineVersion = minEngine,
                MaxEngineVersion = maxEngine,
            },
            privateKeyPem,
            cancellationToken).ConfigureAwait(false);

        var sigPath = privateKeyPem is not null ? outPackPath + ContentPack.SignatureExtension : null;
        return new BuildPatchResult(
            buildTimestamp,
            outPackPath,
            sigPath,
            header.HeaderSha256Hex,
            addedAssets,
            changedAssets,
            deleted.Count,
            updatedAssemblies,
            unchangedSkipped,
            Signed: privateKeyPem is not null);
    }

    private static string ResolveOutputPackPath(string rawOutPath, long buildTimestamp, string[] basePackPaths)
    {
        var fullOut = Path.GetFullPath(rawOutPath);
        string outFile;
        string parentDir;
        if (fullOut.EndsWith(ContentPack.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(fullOut))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output path \"{rawOutPath}\" is a directory.");
            outFile = fullOut;
            var fileName = Path.GetFileName(outFile);
            if (!ContentPack.IsSafePackFileName(fileName))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid content pack file name \"{fileName}\".");
            parentDir = Path.GetDirectoryName(outFile)
                ?? throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output path \"{rawOutPath}\" has no parent directory.");
        }
        else
        {
            if (File.Exists(fullOut))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output directory \"{rawOutPath}\" is an existing file; use a directory or a *{ContentPack.FileExtension} file path.");
            parentDir = fullOut;
            outFile = Path.Combine(fullOut, $"patch-{buildTimestamp.ToString(System.Globalization.CultureInfo.InvariantCulture)}{ContentPack.FileExtension}");
        }

        var dirInfo = new DirectoryInfo(parentDir);
        if (dirInfo.LinkTarget is not null || (dirInfo.Exists && (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output directory \"{parentDir}\" must not be a symbolic link.");

        EnsureNotSymlinkIfExists(outFile, "content pack");
        EnsureNotSymlinkIfExists(outFile + ContentPack.SignatureExtension, "content pack signature");

        foreach (var baseFile in basePackPaths)
        {
            if (string.Equals(outFile, baseFile, PathCmp))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output file \"{outFile}\" must not overwrite a base content pack.");
        }

        return outFile;
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string ResolveBundleName(string? explicitName, AssetManifest baseManifest, string projectDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
            return explicitName.Trim();
        var asm = baseManifest.GameEntry?.Assembly;
        if (!string.IsNullOrEmpty(asm) && asm.EndsWith(".Game.dll", StringComparison.OrdinalIgnoreCase) && asm.Length > 9)
            return asm[..^9];
        return Path.GetFileName(projectDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    private static void ValidatePrivateKeyPem(string pem)
    {
        try
        {
            _ = PatchSignature.Sign([], pem);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid ECDSA NIST P-256 private key PEM: {ex.Message}");
        }
    }

    internal static void EnsureNotSymlinkIfExists(string fullPath, string label)
    {
        var info = new FileInfo(fullPath);
        if (info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"The {label} file \"{fullPath}\" must not be a symbolic link.");
    }
}
