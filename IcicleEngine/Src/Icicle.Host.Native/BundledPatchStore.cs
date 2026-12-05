using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.IO;

namespace Icicle.Host.Native;

/// <summary>Options for opening a split-mode published bundle with optional signed patch overlay and crash rollback.</summary>
public sealed record SplitBundleOptions
{
    public required string BundleDir { get; init; }
    /// <summary>Writable directory containing installed patches (<c>active.json</c>, <c>state.json</c>, <c>&lt;ver&gt;/</c>). Defaults to <c>&lt;BundleDir&gt;/patches</c>.</summary>
    public string? PatchDir { get; init; }
    public required string EngineVersion { get; init; }
    /// <summary>Optional ECDSA NIST P-256 public key PEM. When supplied, all external patches require a valid <c>patch.json.sig</c>.</summary>
    public string? PublicKeyPem { get; init; }
    /// <summary>Enforces the no-JIT guard (always enforced on iOS, tvOS, and MacCatalyst).</summary>
    public bool NoJit { get; init; }
    /// <summary>Optional override for testing dynamic-code detection.</summary>
    public Func<bool>? IsDynamicCodeCompiled { get; init; }
}

/// <summary>Opened split-mode bundle with overlaid baked asset plugin, loaded pure-IL game plugin, and boot-health commitment.</summary>
public sealed class OpenedSplitBundle : IDisposable
{
    private readonly LoadedSplitGame _loadedGame;
    private readonly Func<CancellationToken, Task> _markHealthy;

    internal OpenedSplitBundle(
        OpenedProject project,
        LoadedSplitGame loadedGame,
        OverlayAssetSource primarySource,
        IReadOnlyList<OverlayAssetSource> sources,
        string? startSceneFile,
        string? startSceneAssetPath,
        string? activePatchVersion,
        string? rolledBackFrom,
        Func<CancellationToken, Task> markHealthy)
    {
        Project = project;
        _loadedGame = loadedGame;
        PrimarySource = primarySource;
        Sources = sources;
        AssetPlugin = new PluginDefinition(ContentDirectoryPlugin.PluginName, register: [.. sources]);
        StartSceneFile = startSceneFile;
        StartSceneAssetPath = startSceneAssetPath;
        ActivePatchVersion = activePatchVersion;
        RolledBackFrom = rolledBackFrom;
        _markHealthy = markHealthy;
    }

    public OpenedProject Project { get; }
    public IPlugin Game => _loadedGame.Plugin;
    public OverlayAssetSource PrimarySource { get; }
    public IReadOnlyList<OverlayAssetSource> Sources { get; }
    public IPlugin AssetPlugin { get; }
    public string? StartSceneFile { get; }
    public string? StartSceneAssetPath { get; }
    public string? ActivePatchVersion { get; }
    public string? RolledBackFrom { get; }

    /// <summary>Reads and parses a Scene document directly through the SHA-256 verified overlay sources (patch-first, works with external patch directories).</summary>
    public async Task<JsonObject?> ReadSceneAsync(string? sceneAssetPath = null, CancellationToken cancellationToken = default)
    {
        var target = string.IsNullOrEmpty(sceneAssetPath) ? StartSceneAssetPath : sceneAssetPath;
        if (string.IsNullOrEmpty(target))
            return null;
        var norm = AssetPath.Normalize(target);
        OverlayAssetSource? matched = null;
        foreach (var src in Sources)
        {
            if (norm.StartsWith(src.Prefix, StringComparison.Ordinal) &&
                (matched is null || src.Prefix.Length > matched.Prefix.Length))
            {
                matched = src;
            }
        }
        if (matched is null)
            throw new NotFoundError($"No scene \"{target}\".");
        var rel = norm[matched.Prefix.Length..];
        return await ProjectManifestCodec.ReadSceneRawAsync(
            norm,
            async () => Encoding.UTF8.GetString(await matched.ReadAsync(rel, cancellationToken).ConfigureAwait(false))).ConfigureAwait(false);
    }

    /// <summary>Resets the startup crash counter for the active patch once the host reaches a healthy state.</summary>
    public Task MarkBootHealthyAsync(CancellationToken cancellationToken = default) =>
        _markHealthy(cancellationToken);

    public void Dispose() => _loadedGame.Dispose();
}

/// <summary>
/// Manages root-confined, SHA-256 and ECDSA P-256 verified incremental patches (assets + pure-IL customer assemblies)
/// with atomic activation and automatic crash rollback.
/// </summary>
public static class BundledPatchStore
{
    /// <summary>Maximum consecutive unconfirmed boots before a patch automatically rolls back.</summary>
    public const int MaxBootAttempts = 2;

    private const string ActiveFileName = "active.json";
    private const string StateFileName = "state.json";
    private const int MaxCopyDepth = 32;

    private sealed record ActiveSlot(string? Version, string? Previous);
    private sealed record BootState(string? Version, int BootAttempts);
    private sealed record VerifiedPatch(PatchManifest Meta, AssetManifest Manifest, RootFs ContentFs);

    /// <summary>
    /// Stages, fully verifies (signature, engine version, manifest hash, all asset hashes, all pure-IL assembly hashes),
    /// installs, and atomically activates a patch directory.
    /// </summary>
    public static async Task<PatchManifest> ApplyPatchAsync(
        string sourcePatchDir,
        string patchRootDir,
        string baseContentDir,
        string engineVersion,
        string? publicKeyPem = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePatchDir);
        ArgumentException.ThrowIfNullOrEmpty(patchRootDir);
        ArgumentException.ThrowIfNullOrEmpty(baseContentDir);

        var fullSource = Path.GetFullPath(sourcePatchDir);
        var srcInfo = new DirectoryInfo(fullSource);
        if (!srcInfo.Exists)
            throw new DirectoryNotFoundException($"Patch source directory \"{sourcePatchDir}\" does not exist.");
        if (srcInfo.LinkTarget is not null || (srcInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Patch source directory \"{sourcePatchDir}\" must not be a symbolic link.");

        var baseFs = new RootFs(baseContentDir, new RootFsOptions("base-content"));
        var baseManifestText = Encoding.UTF8.GetString(await baseFs.ReadAsync("manifest.json", cancellationToken).ConfigureAwait(false));
        var baseManifest = AssetManifest.Parse(baseManifestText);

        Directory.CreateDirectory(patchRootDir);
        var patchFs = new RootFs(patchRootDir, new RootFsOptions("patches"));
        var stagingName = $"staging-{Guid.NewGuid():N}";
        var stagingDir = patchFs.Inside(stagingName);
        try
        {
            CopyDirectoryRejectingSymlinks(fullSource, stagingDir, cancellationToken, depth: 0);
            var verified = await VerifyPatchAsync(patchFs, stagingName, baseManifest, engineVersion, publicKeyPem, cancellationToken).ConfigureAwait(false);

            var targetName = verified.Meta.PatchVersion;
            var targetDir = patchFs.Inside(targetName);
            ReplaceDirectoryWithBackup(stagingDir, targetDir, patchFs.Inside($"backup-{Guid.NewGuid():N}"));

            var currentActive = await TryReadActiveAsync(patchFs, cancellationToken).ConfigureAwait(false);
            var prev = currentActive?.Version is { Length: > 0 } cur && !string.Equals(cur, targetName, StringComparison.Ordinal)
                ? cur
                : currentActive?.Previous;

            await WriteActiveAsync(patchFs, new ActiveSlot(targetName, prev), cancellationToken).ConfigureAwait(false);
            await WriteStateAsync(patchFs, new BootState(targetName, 0), cancellationToken).ConfigureAwait(false);
            return verified.Meta;
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try { Directory.Delete(stagingDir, recursive: true); }
                catch { }
            }
        }
    }

    /// <summary>
    /// Opens a split-mode bundle, verifying and overlaying the active patch (if any) and automatically rolling back
    /// to the previous patch or base bundle when verification/load fails or startup crash count reaches <see cref="MaxBootAttempts"/>.
    /// </summary>
    public static async Task<OpenedSplitBundle> OpenSplitBundleAsync(
        SplitBundleOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var bundleDir = Path.GetFullPath(options.BundleDir);
        var bundleFs = new RootFs(bundleDir, new RootFsOptions("bundle"));
        var projectText = Encoding.UTF8.GetString(await bundleFs.ReadAsync(ProjectManifestCodec.FileName, cancellationToken).ConfigureAwait(false));
        var projectManifest = ProjectManifestCodec.FromToml(projectText);

        var baseContentDir = bundleFs.Inside(AssetManifest.ContentDirName);
        var baseContentFs = new RootFs(baseContentDir, new RootFsOptions("base-content"));
        var baseManifestText = Encoding.UTF8.GetString(await baseContentFs.ReadAsync("manifest.json", cancellationToken).ConfigureAwait(false));
        var baseManifest = AssetManifest.Parse(baseManifestText);

        var patchDir = string.IsNullOrEmpty(options.PatchDir)
            ? Path.Combine(bundleDir, "patches")
            : Path.GetFullPath(options.PatchDir);
        RootFs? patchFs = Directory.Exists(patchDir) ? new RootFs(patchDir, new RootFsOptions("patches")) : null;

        string? rolledBackFrom = null;
        VerifiedPatch? activePatch = null;
        LoadedSplitGame? loadedGame = null;
        ActiveSlot? active = patchFs is not null ? await TryReadActiveAsync(patchFs, cancellationToken).ConfigureAwait(false) : null;
        BootState? state = patchFs is not null ? await TryReadStateAsync(patchFs, cancellationToken).ConfigureAwait(false) : null;

        var candidates = new List<string>(2);
        if (active?.Version is { Length: > 0 } primaryVer)
        {
            if (state is not null &&
                string.Equals(state.Version, primaryVer, StringComparison.Ordinal) &&
                state.BootAttempts >= MaxBootAttempts)
            {
                rolledBackFrom = primaryVer;
                if (active.Previous is { Length: > 0 } prevVer && !string.Equals(prevVer, primaryVer, StringComparison.Ordinal))
                {
                    candidates.Add(prevVer);
                    await WriteActiveAsync(patchFs!, new ActiveSlot(prevVer, null), cancellationToken).ConfigureAwait(false);
                    await WriteStateAsync(patchFs!, new BootState(prevVer, 0), cancellationToken).ConfigureAwait(false);
                    state = new BootState(prevVer, 0);
                }
                else
                {
                    await WriteActiveAsync(patchFs!, new ActiveSlot(null, null), cancellationToken).ConfigureAwait(false);
                    await WriteStateAsync(patchFs!, new BootState(null, 0), cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                candidates.Add(primaryVer);
                if (active.Previous is { Length: > 0 } prevVer && !string.Equals(prevVer, primaryVer, StringComparison.Ordinal))
                    candidates.Add(prevVer);
            }
        }

        if (patchFs is not null)
        {
            foreach (var ver in candidates)
            {
                try
                {
                    var verified = await VerifyPatchAsync(patchFs, ver, baseManifest, options.EngineVersion, options.PublicKeyPem, cancellationToken).ConfigureAwait(false);
                    var nextAttempts = state is not null && string.Equals(state.Version, ver, StringComparison.Ordinal)
                        ? state.BootAttempts + 1
                        : 1;
                    await WriteStateAsync(patchFs, new BootState(ver, nextAttempts), cancellationToken).ConfigureAwait(false);

                    var merged = AssetManifest.Merge(baseManifest, verified.Manifest);
                    var asmBytes = await ReadMergedAssembliesAsync(baseContentFs, verified.Manifest, verified.ContentFs, merged, cancellationToken).ConfigureAwait(false);
                    var entry = merged.GameEntry ?? throw new InvalidDataException("Split bundle manifest is missing gameEntry.");
                    loadedGame = SplitGameLoader.Load(asmBytes, entry, options.NoJit, options.IsDynamicCodeCompiled);
                    activePatch = verified;

                    if (rolledBackFrom is not null)
                    {
                        var remainingPrev = candidates.Count > 1 && !string.Equals(candidates[^1], ver, StringComparison.Ordinal) ? candidates[^1] : null;
                        await WriteActiveAsync(patchFs, new ActiveSlot(ver, remainingPrev), cancellationToken).ConfigureAwait(false);
                    }
                    break;
                }
                catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException or ArgumentOutOfRangeException or NotFoundError or IOException or CryptographicException)
                {
                    rolledBackFrom ??= ver;
                    loadedGame?.Dispose();
                    loadedGame = null;
                    activePatch = null;
                }
            }

            if (activePatch is null && rolledBackFrom is not null)
            {
                await WriteActiveAsync(patchFs, new ActiveSlot(null, null), cancellationToken).ConfigureAwait(false);
                await WriteStateAsync(patchFs, new BootState(null, 0), cancellationToken).ConfigureAwait(false);
            }
        }

        if (loadedGame is null)
        {
            var entry = baseManifest.GameEntry ?? throw new InvalidDataException("Split bundle base manifest is missing gameEntry.");
            var baseAsms = await ReadMergedAssembliesAsync(baseContentFs, null, null, baseManifest, cancellationToken).ConfigureAwait(false);
            loadedGame = SplitGameLoader.Load(baseAsms, entry, options.NoJit, options.IsDynamicCodeCompiled);
        }

        try
        {
            var effectiveManifest = AssetManifest.Merge(baseManifest, activePatch?.Manifest);
            var baseLayer = new ContentAssetLayer(baseManifest, file => ReadVerifiedBlobAsync(baseContentFs, file, baseManifest.AssetHashes, required: false));
            ContentAssetLayer? patchLayer = activePatch is null
                ? null
                : new ContentAssetLayer(activePatch.Manifest, file => ReadVerifiedBlobAsync(activePatch.ContentFs, file, activePatch.Manifest.AssetHashes, required: true));

            var mounts = AssetMounts.ContentMounts(bundleDir, projectManifest);
            var sources = new OverlayAssetSource[mounts.Count];
            for (var i = 0; i < mounts.Count; i++)
                sources[i] = new OverlayAssetSource(mounts[i].Id, mounts[i].Prefix, baseLayer, patchLayer);

            var primarySource = sources.FirstOrDefault(static s => s.Id == ContentDirectoryPlugin.PluginName) ?? sources[0];
            var effectiveJson = effectiveManifest.ToJsonString();
            var opened = await ProjectManifestCodec.OpenProjectAsync(
                bundleDir,
                path => string.Equals(path, AssetManifest.ManifestRelativePath, StringComparison.Ordinal)
                    ? Task.FromResult(effectiveJson)
                    : ReadTextAsync(bundleFs, path),
                baked: true).ConfigureAwait(false);
            var startScene = await opened.GetStartScenePathAsync().ConfigureAwait(false);
            var startSceneFile = startScene is null ? null : GameLoader.SceneFileOf(opened, startScene);
            var activeVersion = activePatch?.Meta.PatchVersion;

            async Task MarkHealthyAsync(CancellationToken ct)
            {
                if (patchFs is not null && activeVersion is not null)
                    await WriteStateAsync(patchFs, new BootState(activeVersion, 0), ct).ConfigureAwait(false);
            }

            return new OpenedSplitBundle(
                opened,
                loadedGame,
                primarySource,
                sources,
                startSceneFile,
                startScene,
                activeVersion,
                rolledBackFrom,
                MarkHealthyAsync);
        }
        catch
        {
            loadedGame.Dispose();
            throw;
        }
    }

    private static async Task<VerifiedPatch> VerifyPatchAsync(
        RootFs patchFs,
        string versionDir,
        AssetManifest baseManifest,
        string engineVersion,
        string? publicKeyPem,
        CancellationToken ct)
    {
        var patchBytes = await ReadRequiredAsync(patchFs, $"{versionDir}/{PatchManifest.FileName}", "patch manifest", ct).ConfigureAwait(false);
        PatchManifest meta;
        try
        {
            meta = PatchManifest.Parse(Encoding.UTF8.GetString(patchBytes));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new InvalidDataException($"Invalid {PatchManifest.FileName}: {ex.Message}", ex);
        }

        if (!string.IsNullOrWhiteSpace(publicKeyPem))
        {
            var sigBytes = await ReadRequiredAsync(patchFs, $"{versionDir}/{PatchManifest.SignatureFileName}", "patch signature", ct).ConfigureAwait(false);
            var sigText = Encoding.UTF8.GetString(sigBytes);
            if (!PatchSignature.Verify(patchBytes, sigText, publicKeyPem))
                throw new InvalidDataException($"Patch \"{meta.PatchVersion}\" signature verification failed.");
        }

        if (!meta.IsEngineCompatible(engineVersion))
            throw new InvalidDataException($"Patch \"{meta.PatchVersion}\" is incompatible with engine version \"{engineVersion}\".");

        var manifestBytes = await ReadRequiredAsync(patchFs, $"{versionDir}/{meta.ManifestFile}", "patch asset manifest", ct).ConfigureAwait(false);
        if (!HashEquals(manifestBytes, meta.ManifestSha256))
            throw new InvalidDataException($"Patch \"{meta.PatchVersion}\" asset manifest SHA-256 mismatch.");

        AssetManifest manifest;
        try
        {
            manifest = AssetManifest.Parse(Encoding.UTF8.GetString(manifestBytes));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new InvalidDataException($"Invalid patch asset manifest: {ex.Message}", ex);
        }

        var contentPath = patchFs.Inside($"{versionDir}/{AssetManifest.ContentDirName}");
        var contentFs = new RootFs(contentPath, new RootFsOptions("patch-content"));

        var checkedFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in manifest.Assets.Values)
        {
            if (checkedFiles.Add(file))
                _ = await ReadVerifiedBlobAsync(contentFs, file, manifest.AssetHashes, required: true, ct).ConfigureAwait(false);
        }
        if (manifest.Chunks is not null)
        {
            foreach (var file in manifest.Chunks.Values)
            {
                if (checkedFiles.Add(file))
                    _ = await ReadVerifiedBlobAsync(contentFs, file, manifest.AssetHashes, required: true, ct).ConfigureAwait(false);
            }
        }
        if (manifest.Assemblies is not null)
        {
            foreach (var (asmName, asmEntry) in manifest.Assemblies)
            {
                var bytes = await ReadRequiredAsync(contentFs, asmEntry.File, $"assembly \"{asmName}\"", ct).ConfigureAwait(false);
                if (bytes.LongLength != asmEntry.Bytes)
                    throw new InvalidDataException($"Patch assembly \"{asmName}\" size mismatch.");
                if (!HashEquals(bytes, asmEntry.Sha256))
                    throw new InvalidDataException($"Patch assembly \"{asmName}\" SHA-256 mismatch.");
                if (!PureIlInspector.IsPureIl(bytes, out var reason))
                    throw new InvalidDataException($"Patch assembly \"{asmName}\" failed pure-IL check: {reason}");
            }
        }

        var merged = AssetManifest.Merge(baseManifest, manifest);
        if (merged.GameEntry is { } ge && (merged.Assemblies is null || !merged.Assemblies.ContainsKey(ge.Assembly)))
            throw new InvalidDataException($"Patch \"{meta.PatchVersion}\" removes required entry assembly \"{ge.Assembly}\".");

        return new VerifiedPatch(meta, manifest, contentFs);
    }

    private static async Task<Dictionary<string, byte[]>> ReadMergedAssembliesAsync(
        RootFs baseContentFs,
        AssetManifest? patchManifest,
        RootFs? patchContentFs,
        AssetManifest merged,
        CancellationToken ct)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (merged.Assemblies is null || merged.Assemblies.Count == 0)
            throw new InvalidDataException("Split bundle manifest contains no customer assemblies.");

        foreach (var (asmName, entry) in merged.Assemblies)
        {
            var fromPatch = patchManifest?.Assemblies is not null &&
                            patchContentFs is not null &&
                            patchManifest.Assemblies.ContainsKey(asmName);
            var fs = fromPatch ? patchContentFs! : baseContentFs;
            var bytes = await ReadRequiredAsync(fs, entry.File, $"assembly \"{asmName}\"", ct).ConfigureAwait(false);
            if (bytes.LongLength != entry.Bytes)
                throw new InvalidDataException($"Assembly \"{asmName}\" size mismatch.");
            if (!HashEquals(bytes, entry.Sha256))
                throw new InvalidDataException($"Assembly \"{asmName}\" SHA-256 mismatch.");
            result[asmName] = bytes;
        }
        return result;
    }

    private static async Task<byte[]> ReadVerifiedBlobAsync(
        RootFs fs,
        string file,
        IReadOnlyDictionary<string, string>? hashes,
        bool required,
        CancellationToken ct = default)
    {
        var bytes = await ReadRequiredAsync(fs, file, $"content blob \"{file}\"", ct).ConfigureAwait(false);
        if (hashes is not null && hashes.TryGetValue(file, out var expected))
        {
            if (!HashEquals(bytes, expected))
                throw new InvalidDataException($"Content blob \"{file}\" SHA-256 mismatch.");
        }
        else if (required)
        {
            throw new InvalidDataException($"Patch manifest is missing SHA-256 entry for \"{file}\".");
        }
        return bytes;
    }

    private static async Task<byte[]> ReadRequiredAsync(RootFs fs, string relPath, string label, CancellationToken ct)
    {
        try
        {
            return await fs.ReadAsync(relPath, ct).ConfigureAwait(false);
        }
        catch (NotFoundError ex)
        {
            throw new InvalidDataException($"Missing {label} at \"{relPath}\".", ex);
        }
    }

    private static async Task<string> ReadTextAsync(RootFs fs, string path) =>
        Encoding.UTF8.GetString(await fs.ReadAsync(path).ConfigureAwait(false));

    private static bool HashEquals(ReadOnlySpan<byte> data, string expectedHex)
    {
        Span<byte> actual = stackalloc byte[32];
        SHA256.HashData(data, actual);
        Span<byte> expected = stackalloc byte[32];
        if (Convert.FromHexString(expectedHex, expected, out _, out var written) != System.Buffers.OperationStatus.Done || written != 32)
            return false;
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static async Task<ActiveSlot?> TryReadActiveAsync(RootFs patchFs, CancellationToken ct)
    {
        try
        {
            var raw = Encoding.UTF8.GetString(await patchFs.ReadAsync(ActiveFileName, ct).ConfigureAwait(false));
            if (JsonNode.Parse(raw) is not JsonObject obj) return null;
            string? ver = TryGetString(obj["version"], out var v) && PatchManifest.IsSafeVersion(v) ? v : null;
            string? prev = TryGetString(obj["previous"], out var p) && PatchManifest.IsSafeVersion(p) ? p : null;
            return new ActiveSlot(ver, prev);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static Task WriteActiveAsync(RootFs patchFs, ActiveSlot slot, CancellationToken ct)
    {
        var obj = new JsonObject();
        if (slot.Version is not null) obj["version"] = slot.Version;
        if (slot.Previous is not null) obj["previous"] = slot.Previous;
        return patchFs.WriteAsync(ActiveFileName, Encoding.UTF8.GetBytes(JsonUtil.ToCompactJson(obj)), ct);
    }

    private static async Task<BootState?> TryReadStateAsync(RootFs patchFs, CancellationToken ct)
    {
        try
        {
            var raw = Encoding.UTF8.GetString(await patchFs.ReadAsync(StateFileName, ct).ConfigureAwait(false));
            if (JsonNode.Parse(raw) is not JsonObject obj) return null;
            string? ver = TryGetString(obj["version"], out var v) && PatchManifest.IsSafeVersion(v) ? v : null;
            var attempts = obj["bootAttempts"] is JsonValue jv && jv.TryGetValue<int>(out var n) && n >= 0 ? n : 0;
            return new BootState(ver, attempts);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static Task WriteStateAsync(RootFs patchFs, BootState state, CancellationToken ct)
    {
        var obj = new JsonObject { ["bootAttempts"] = state.BootAttempts };
        if (state.Version is not null) obj["version"] = state.Version;
        return patchFs.WriteAsync(StateFileName, Encoding.UTF8.GetBytes(JsonUtil.ToCompactJson(obj)), ct);
    }

    private static bool TryGetString(JsonNode? node, out string value)
    {
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static void ReplaceDirectoryWithBackup(string stagingDir, string targetDir, string backupDir)
    {
        var hadTarget = Directory.Exists(targetDir);
        if (hadTarget)
            Directory.Move(targetDir, backupDir);
        try
        {
            Directory.Move(stagingDir, targetDir);
        }
        catch
        {
            if (hadTarget && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
            {
                try { Directory.Move(backupDir, targetDir); }
                catch { /* Preserve original move failure. */ }
            }
            throw;
        }
        if (hadTarget && Directory.Exists(backupDir))
        {
            try { Directory.Delete(backupDir, recursive: true); }
            catch { /* Best-effort cleanup of replaced backup directory. */ }
        }
    }

    private static void CopyDirectoryRejectingSymlinks(string sourceDir, string destDir, CancellationToken ct, int depth)
    {
        if (depth > MaxCopyDepth)
            throw new InvalidDataException($"Patch directory exceeds maximum nesting depth ({MaxCopyDepth}).");
        Directory.CreateDirectory(destDir);
        foreach (var entry in new DirectoryInfo(sourceDir).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Patch source must not contain symbolic link \"{entry.Name}\".");
            var target = Path.Combine(destDir, entry.Name);
            if (entry is DirectoryInfo sub)
                CopyDirectoryRejectingSymlinks(sub.FullName, target, ct, depth + 1);
            else if (entry is FileInfo file)
                file.CopyTo(target, overwrite: true);
        }
    }
}
