using System.Security.Cryptography;
using System.Text;
using Icicle.Core;
using Icicle.IO;

namespace Icicle.Host.Native;

/// <summary>Copies a packaged Project from non-seekable application resources into an isolated private directory.</summary>
public static class MobileContent
{
    public static async Task<string> InstallAsync(string cache, string pack, Func<string, Stream> open,
        CancellationToken ct = default, string? expectedDigest = null)
    {
        var name = Path.GetFileName(pack);
        if (pack != "content/" + name || !ContentPack.IsSafePackFileName(name))
            throw new ArgumentException("Expected content/<name>.icpak.", nameof(pack));
        ct.ThrowIfCancellationRequested();
        if (expectedDigest is not null)
        {
            if (expectedDigest.Length != 64 || expectedDigest.Any(c => !char.IsAsciiHexDigitLower(c)))
                throw new ArgumentException("Expected a lowercase SHA-256 digest.", nameof(expectedDigest));
            string cached = Path.Combine(cache, "content-" + expectedDigest);
            if (await MatchesAsync(cached, pack, expectedDigest, ct).ConfigureAwait(false)) return cached;
        }
        var staging = Path.Combine(cache, "install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(staging, "content"));
        try
        {
            foreach (var path in new[] { ProjectManifestCodec.FileName, pack })
            {
                await using var source = open(path);
                await using var target = File.Create(Path.Combine(staging, path));
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
            }
            if (await GameLoader.OpenProjectWithPacksAsync(staging, baked: true, ct).ConfigureAwait(false) is not ({ } project, { } packs))
                throw new InvalidDataException("Installed mobile content has no Content Packs.");
            using (packs)
            {
                await packs.VerifyAllFilesCrc32Async(ct).ConfigureAwait(false);
                if (await project.GetStartScenePathAsync().ConfigureAwait(false) is { } scene)
                {
                    var path = AssetPath.Normalize(scene);
                    await ProjectManifestCodec.ReadSceneRawAsync(path, async () =>
                        Encoding.UTF8.GetString(await packs.Index.ReadAssetAsync(path, ct).ConfigureAwait(false))).ConfigureAwait(false);
                }
            }
            var digest = await DigestAsync(staging, pack, ct).ConfigureAwait(false);
            if (expectedDigest is not null && digest != expectedDigest)
                throw new InvalidDataException("Installed mobile content differs from the exported Project.");
            string ready = Path.Combine(cache, "content-" + digest);
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(ready))
            {
                if (await MatchesAsync(ready, pack, digest, ct).ConfigureAwait(false))
                {
                    Directory.Delete(staging, recursive: true);
                    return ready;
                }
                Directory.Delete(ready, recursive: true);
            }
            Directory.Move(staging, ready);
            return ready;
        }
        catch
        {
            Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    private static async Task<bool> MatchesAsync(string root, string pack, string digest, CancellationToken ct) =>
        File.Exists(Path.Combine(root, pack)) && File.Exists(Path.Combine(root, ProjectManifestCodec.FileName)) &&
        await DigestAsync(root, pack, ct).ConfigureAwait(false) == digest;

    public static async Task<string> DigestAsync(string root, string pack, CancellationToken ct)
    {
        await using var project = File.OpenRead(Path.Combine(root, ProjectManifestCodec.FileName));
        await using var content = File.OpenRead(Path.Combine(root, pack));
        var manifestHash = await SHA256.HashDataAsync(project, ct).ConfigureAwait(false);
        var contentHash = await SHA256.HashDataAsync(content, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(SHA256.HashData([.. manifestHash, .. contentHash]));
    }
}
