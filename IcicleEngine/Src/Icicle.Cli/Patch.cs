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
    /// <summary>Base published bundle directory (containing <c>content/manifest.json</c>) or a direct path to a base <c>manifest.json</c>.</summary>
    public required string BasePath { get; init; }
    public required string OutDir { get; init; }
    public required string PatchVersion { get; init; }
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
    string PatchVersion,
    string OutDir,
    int AddedAssets,
    int ChangedAssets,
    int DeletedEntries,
    int UpdatedAssemblies,
    int UnchangedSkipped,
    bool Signed,
    string ManifestSha256)
{
    public JsonObject ToJson() =>
        new()
        {
            ["ok"] = true,
            ["patchVersion"] = PatchVersion,
            ["outDir"] = OutDir,
            ["addedAssets"] = AddedAssets,
            ["changedAssets"] = ChangedAssets,
            ["deletedEntries"] = DeletedEntries,
            ["updatedAssemblies"] = UpdatedAssemblies,
            ["unchangedSkipped"] = UnchangedSkipped,
            ["signed"] = Signed,
            ["manifestSha256"] = ManifestSha256,
        };
}

/// <summary>Generates ECDSA NIST P-256 signing keys and incremental joint asset + pure-IL assembly patches.</summary>
public static class Patch
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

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
        UnixFileMode? privMode = OperatingSystem.IsWindows()
            ? null
            : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await AtomicFile.WriteWholeAsync(fullPriv, Utf8NoBom.GetBytes(privPem), cancellationToken, unixCreateMode: privMode).ConfigureAwait(false);
        await AtomicFile.WriteWholeAsync(fullPub, Utf8NoBom.GetBytes(pubPem), cancellationToken).ConfigureAwait(false);
        return (fullPriv, fullPub);
    }

    /// <summary>Builds an incremental patch directory containing changed/added assets, pure-IL customer assemblies, tombstones, and optional ECDSA P-256 signature.</summary>
    public static async Task<BuildPatchResult> BuildPatchAsync(
        BuildPatchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!PatchManifest.IsSafeVersion(options.PatchVersion))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid patch version \"{options.PatchVersion}\".");

        (int Major, int Minor, int Patch)? minVer = null;
        if (!string.IsNullOrWhiteSpace(options.MinEngineVersion))
        {
            if (!PatchManifest.TryParseCoreSemVer(options.MinEngineVersion, out var parsed))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid --min-engine version \"{options.MinEngineVersion}\".");
            minVer = parsed;
        }
        if (!string.IsNullOrWhiteSpace(options.MaxEngineVersion))
        {
            if (!PatchManifest.TryParseCoreSemVer(options.MaxEngineVersion, out var parsed))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid --max-engine version \"{options.MaxEngineVersion}\".");
            if (minVer is { } mn && mn.CompareTo(parsed) > 0)
                throw new IcicleError(IcicleErrorCodes.InvalidInput, "--min-engine must not be greater than --max-engine.");
        }

        if (!string.IsNullOrWhiteSpace(options.PrivateKeyPem))
            ValidatePrivateKeyPem(options.PrivateKeyPem);

        var projectDir = Path.GetFullPath(options.ProjectDir);
        var outDir = Path.GetFullPath(options.OutDir);
        var baseManifestPath = ResolveBaseManifestPath(options.BasePath);
        EnsureNotSymlinkIfExists(baseManifestPath, "base manifest");

        var outInfo = new DirectoryInfo(outDir);
        if (outInfo.LinkTarget is not null || (outInfo.Exists && (outInfo.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output directory \"{options.OutDir}\" must not be a symbolic link.");

        if (PublishStage.ContainsPath(outDir, projectDir) || PublishStage.ContainsPath(outDir, Path.GetDirectoryName(baseManifestPath)!))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "Patch output directory must not contain the Project or base manifest directory.");

        AssetManifest baseManifest;
        try
        {
            var baseText = await File.ReadAllTextAsync(baseManifestPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            baseManifest = AssetManifest.Parse(baseText);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
        {
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid base Asset Manifest \"{baseManifestPath}\": {ex.Message}");
        }

        var opened = await GameLoader.OpenProjectAsync(projectDir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(IcicleErrorCodes.InvalidInput, $"\"{options.ProjectDir}\" is not a Project directory.");

        var bundleName = ResolveBundleName(options.Name, baseManifest, projectDir);
        Publish.ValidateBundleName(bundleName);

        var tempDir = Path.Combine(Path.GetTempPath(), $"icicle-patch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var stageRoot = Path.Combine(tempDir, "stage");
            var stageContentDir = Path.Combine(stageRoot, AssetManifest.ContentDirName);
            var extraPlugins = options.ExtraPlugins ?? CliEnginePlugins.OfflineAssets;
            var bakeRes = await ProjectBaker.BakeAsync(projectDir, stageRoot, extraPlugins, options.GamePlugin, cancellationToken).ConfigureAwait(false);
            if (bakeRes.Problems.Count > 0)
                throw new IcicleError(IcicleErrorCodes.InvalidInput, string.Join(Environment.NewLine, bakeRes.Problems));

            var curManifestPath = Path.Combine(stageContentDir, "manifest.json");
            var curManifest = AssetManifest.Parse(await File.ReadAllTextAsync(curManifestPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false));

            Dictionary<string, ContentAssemblyEntry>? curAssemblies = null;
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
                    stageContentDir,
                    runner,
                    cancellationToken).ConfigureAwait(false);
            }

            var patchAssets = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var patchIds = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var patchChunks = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var patchAssemblies = new SortedDictionary<string, ContentAssemblyEntry>(StringComparer.Ordinal);
            var deleted = new SortedSet<string>(StringComparer.Ordinal);
            var neededAssetBlobs = new SortedSet<string>(StringComparer.Ordinal);
            var neededAllBlobs = new SortedSet<string>(StringComparer.Ordinal);

            int addedAssets = 0, changedAssets = 0, updatedAssemblies = 0, unchangedSkipped = 0;

            foreach (var (key, file) in curManifest.Assets)
            {
                if (!baseManifest.Assets.TryGetValue(key, out var baseFile))
                {
                    addedAssets++;
                    patchAssets[key] = file;
                    neededAssetBlobs.Add(file);
                    neededAllBlobs.Add(file);
                }
                else if (!SameBlob(file, curManifest.AssetHashes, baseFile, baseManifest.AssetHashes))
                {
                    changedAssets++;
                    patchAssets[key] = file;
                    neededAssetBlobs.Add(file);
                    neededAllBlobs.Add(file);
                }
                else
                {
                    unchangedSkipped++;
                }
            }
            foreach (var key in baseManifest.Assets.Keys)
            {
                if (!curManifest.Assets.ContainsKey(key))
                    deleted.Add(key);
            }

            if (curManifest.Chunks is not null)
            {
                foreach (var (key, file) in curManifest.Chunks)
                {
                    if (baseManifest.Chunks is null ||
                        !baseManifest.Chunks.TryGetValue(key, out var baseFile) ||
                        !SameBlob(file, curManifest.AssetHashes, baseFile, baseManifest.AssetHashes))
                    {
                        patchChunks[key] = file;
                        neededAssetBlobs.Add(file);
                        neededAllBlobs.Add(file);
                    }
                    else
                    {
                        unchangedSkipped++;
                    }
                }
            }
            if (baseManifest.Chunks is not null)
            {
                foreach (var key in baseManifest.Chunks.Keys)
                {
                    if (curManifest.Chunks is null || !curManifest.Chunks.ContainsKey(key))
                        deleted.Add(key);
                }
            }

            foreach (var (key, id) in curManifest.Ids)
            {
                if (!baseManifest.Ids.TryGetValue(key, out var baseId) || !string.Equals(id, baseId, StringComparison.Ordinal))
                    patchIds[key] = id;
            }
            foreach (var key in baseManifest.Ids.Keys)
            {
                if (!curManifest.Ids.ContainsKey(key) && !curManifest.Assets.ContainsKey(key))
                    deleted.Add(key);
            }

            ContentGameEntry? patchGameEntry = null;
            if (curAssemblies is not null)
            {
                foreach (var (asmName, entry) in curAssemblies)
                {
                    if (baseManifest.Assemblies is not null &&
                        baseManifest.Assemblies.TryGetValue(asmName, out var baseEntry) &&
                        string.Equals(entry.Sha256, baseEntry.Sha256, StringComparison.OrdinalIgnoreCase) &&
                        entry.Bytes == baseEntry.Bytes &&
                        string.Equals(entry.File, baseEntry.File, StringComparison.Ordinal))
                    {
                        unchangedSkipped++;
                    }
                    else
                    {
                        updatedAssemblies++;
                        patchAssemblies[asmName] = entry;
                        neededAllBlobs.Add(entry.File);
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

            var patchAssetHashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var blobFile in neededAssetBlobs)
            {
                if (curManifest.AssetHashes is not null && curManifest.AssetHashes.TryGetValue(blobFile, out var hash))
                {
                    patchAssetHashes[blobFile] = hash;
                }
                else
                {
                    var blobBytes = await File.ReadAllBytesAsync(Path.Combine(stageContentDir, blobFile), cancellationToken).ConfigureAwait(false);
                    patchAssetHashes[blobFile] = Convert.ToHexStringLower(SHA256.HashData(blobBytes));
                }
            }

            var patchManifest = new AssetManifest(
                AssetManifest.CurrentFormat,
                patchAssets,
                patchIds,
                Game: string.Equals(curManifest.Game, baseManifest.Game, StringComparison.Ordinal) ? null : curManifest.Game,
                Chunks: patchChunks.Count > 0 ? patchChunks : null,
                Assemblies: patchAssemblies.Count > 0 ? patchAssemblies : null,
                GameEntry: patchGameEntry,
                Deleted: deleted.Count > 0 ? deleted.ToArray() : null,
                AssetHashes: patchAssetHashes.Count > 0 ? patchAssetHashes : null);

            var manifestBytes = Utf8NoBom.GetBytes(patchManifest.ToJsonString());
            var manifestSha = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
            var meta = new PatchManifest(
                PatchManifest.CurrentFormat,
                options.PatchVersion,
                "manifest.json",
                manifestSha,
                string.IsNullOrWhiteSpace(options.MinEngineVersion) ? null : options.MinEngineVersion.Trim(),
                string.IsNullOrWhiteSpace(options.MaxEngineVersion) ? null : options.MaxEngineVersion.Trim(),
                DateTimeOffset.UtcNow.ToString("O"));
            var patchBytes = Utf8NoBom.GetBytes(meta.ToJsonString());
            string? signature = null;
            if (!string.IsNullOrWhiteSpace(options.PrivateKeyPem))
                signature = PatchSignature.Sign(patchBytes, options.PrivateKeyPem);

            // Stage output in a sibling directory and swap atomically so an existing patch directory is preserved on failure.
            var parentDir = Path.GetDirectoryName(outDir)
                ?? throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output directory \"{options.OutDir}\" cannot be a filesystem root.");
            Directory.CreateDirectory(parentDir);
            var outStaging = Path.Combine(parentDir, $".icicle-patch-stage-{Guid.NewGuid():N}");
            var outBackup = Path.Combine(parentDir, $".icicle-patch-bak-{Guid.NewGuid():N}");
            try
            {
                var outContentDir = Path.Combine(outStaging, AssetManifest.ContentDirName);
                Directory.CreateDirectory(outContentDir);

                foreach (var blobFile in neededAllBlobs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Copy(Path.Combine(stageContentDir, blobFile), Path.Combine(outContentDir, blobFile), overwrite: true);
                }

                await AtomicFile.WriteWholeAsync(Path.Combine(outStaging, "manifest.json"), manifestBytes, cancellationToken).ConfigureAwait(false);
                await AtomicFile.WriteWholeAsync(Path.Combine(outStaging, PatchManifest.FileName), patchBytes, cancellationToken).ConfigureAwait(false);
                if (signature is not null)
                    await AtomicFile.WriteWholeAsync(Path.Combine(outStaging, PatchManifest.SignatureFileName), Utf8NoBom.GetBytes(signature), cancellationToken).ConfigureAwait(false);

                var hadOut = Directory.Exists(outDir);
                if (hadOut)
                    Directory.Move(outDir, outBackup);
                try
                {
                    Directory.Move(outStaging, outDir);
                }
                catch
                {
                    if (hadOut && Directory.Exists(outBackup) && !Directory.Exists(outDir))
                    {
                        try { Directory.Move(outBackup, outDir); }
                        catch { /* Preserve original move failure. */ }
                    }
                    throw;
                }
                if (hadOut && Directory.Exists(outBackup))
                {
                    try { Directory.Delete(outBackup, recursive: true); }
                    catch { /* Best-effort cleanup of replaced backup directory. */ }
                }
            }
            finally
            {
                if (Directory.Exists(outStaging))
                {
                    try { Directory.Delete(outStaging, recursive: true); }
                    catch { /* Best-effort cleanup of staging directory. */ }
                }
            }

            return new BuildPatchResult(
                options.PatchVersion,
                outDir,
                addedAssets,
                changedAssets,
                deleted.Count,
                updatedAssemblies,
                unchangedSkipped,
                Signed: signature is not null,
                ManifestSha256: manifestSha);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp staging directory.
            }
        }
    }

    private static bool SameBlob(
        string curFile,
        IReadOnlyDictionary<string, string>? curHashes,
        string baseFile,
        IReadOnlyDictionary<string, string>? baseHashes)
    {
        if (!string.Equals(curFile, baseFile, StringComparison.Ordinal))
            return false;
        if (curHashes is not null && baseHashes is not null &&
            curHashes.TryGetValue(curFile, out var ch) &&
            baseHashes.TryGetValue(baseFile, out var bh))
        {
            return string.Equals(ch, bh, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private static string ResolveBaseManifestPath(string basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "--base is required.");
        var full = Path.GetFullPath(basePath);
        if (Directory.Exists(full))
        {
            var candidate = Path.Combine(full, AssetManifest.ContentDirName, "manifest.json");
            if (!File.Exists(candidate))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Base bundle \"{basePath}\" is missing {AssetManifest.ManifestRelativePath}.");
            return candidate;
        }
        if (File.Exists(full))
            return full;
        throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Base path \"{basePath}\" does not exist.");
    }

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
