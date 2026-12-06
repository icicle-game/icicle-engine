using System.Text;
using Icicle.Core;
using Icicle.IO;

namespace Icicle.Host.Native;

/// <summary>A directory mounted as an <see cref="IAssetSource"/>.</summary>
public sealed record AssetMount(string Id, string Prefix, string Root);

/// <summary>Helpers for constructing Project and Baked asset source mounts.</summary>
public static class AssetMounts
{
    public static AssetMount RootMount(string root) => new("icicle.files", string.Empty, root);

    public static IReadOnlyList<string> ProjectDirs(ProjectManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return [manifest.AssetsDir, manifest.CodeDir];
    }

    public static IReadOnlyList<AssetMount> ProjectMounts(
        string root,
        ProjectManifest manifest,
        string? assetsOverride = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentNullException.ThrowIfNull(manifest);
        return
        [
            new AssetMount("icicle.files", $"{manifest.AssetsDir}/", assetsOverride ?? Path.Combine(root, manifest.AssetsDir)),
            new AssetMount("icicle.code", $"{manifest.CodeDir}/", Path.Combine(root, manifest.CodeDir)),
        ];
    }

    public static IReadOnlyList<AssetMount> ContentMounts(string root, ProjectManifest manifest)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentNullException.ThrowIfNull(manifest);
        var contentRoot = Path.Combine(root, AssetManifest.ContentDirName);
        return ProjectMounts(root, manifest)
            .Select(m => new AssetMount(m.Id == "icicle.files" ? ContentDirectoryPlugin.PluginName : m.Id, m.Prefix, contentRoot))
            .ToArray();
    }

    /// <summary>Whether <paramref name="assetPath"/> belongs to the Project's own directories or manifest.</summary>
    public static Func<string, bool> OwnFile(ProjectManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var assetsPrefix = $"{manifest.AssetsDir}/";
        var codePrefix = $"{manifest.CodeDir}/";
        return path =>
            string.Equals(path, ProjectManifestCodec.FileName, StringComparison.Ordinal) ||
            path.StartsWith(assetsPrefix, StringComparison.Ordinal) ||
            path.StartsWith(codePrefix, StringComparison.Ordinal);
    }

    /// <summary>Root-confined read/write/list <see cref="IHostFiles"/> over <paramref name="root"/>.</summary>
    public static IHostFiles CreateNativeFiles(string root) => new ReadWriteListHostFiles(root);

    private sealed class ReadWriteListHostFiles(string root) : IHostFiles
    {
        private readonly RootFs _fs = new(root, new RootFsOptions(Label: "Project root"));

        public Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            _fs.ReadAsync(path, cancellationToken);

        public Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
            _fs.WriteAsync(path, bytes, cancellationToken);

        public Task<IReadOnlyList<string>> ListAsync(string directory, CancellationToken cancellationToken = default) =>
            _fs.ListAsync(directory, cancellationToken);
    }
}

/// <summary>Sandboxed filesystem <see cref="IAssetSource"/> backed by <see cref="RootFs"/> and <see cref="AssetIdScanner"/>.</summary>
public sealed class FileAssetSource : IAssetSource
{
    private readonly RootFs _files;
    private readonly AssetIdScanner _scanner;

    public FileAssetSource(AssetMount mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        Id = mount.Id;
        Prefix = mount.Prefix;
        Root = mount.Root;
        _files = new RootFs(mount.Root, new RootFsOptions(Label: "Asset Source root"));
        _scanner = new AssetIdScanner(mount.Root);
    }

    public FileAssetSource(string id, string prefix, string root)
        : this(new AssetMount(id, prefix, root))
    {
    }

    public string Id { get; }
    public string Prefix { get; }
    public string Root { get; }
    public bool CanWrite => true;
    public bool CanMove => true;
    public bool CanRemove => true;

    public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default) =>
        _files.ReadAsync(relativePath, cancellationToken);

    public Task WriteAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        _files.WriteAsync(relativePath, bytes, cancellationToken);

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) =>
        _files.ListAsync(string.Empty, cancellationToken);

    public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings) =>
        _scanner.Scan(authoredEndings);

    public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) =>
        _files.MoveAsync(from, to, cancellationToken);

    public Task RemoveAsync(string relativePath, CancellationToken cancellationToken = default) =>
        _files.RemoveAsync(relativePath, cancellationToken);
}

/// <summary>Plugin (<c>icicle.files</c>) registering filesystem <see cref="FileAssetSource"/> mounts.</summary>
public static class AssetDirectoryPlugin
{
    public const string PluginName = "icicle.files";

    public static PluginDefinition Create(IReadOnlyList<AssetMount> mounts)
    {
        ArgumentNullException.ThrowIfNull(mounts);
        var copy = mounts.ToArray();
        return new PluginDefinition(
            PluginName,
            register: copy.Select(static m => (IRegistrable)new FileAssetSource(m)).ToArray());
    }
}

/// <summary>Plugin (<c>icicle.content</c>) mounting all <c>*.icpak</c> packs under each mount root via a single merged <see cref="ContentPackIndex"/>.</summary>
public static class ContentDirectoryPlugin
{
    public const string PluginName = "icicle.content";

    public static PluginDefinition Create(ContentPackSet packSet, IReadOnlyList<AssetMount> mounts, bool ownsPackSet = true)
    {
        ArgumentNullException.ThrowIfNull(packSet);
        ArgumentNullException.ThrowIfNull(mounts);
        var sources = packSet.CreateSources(mounts).Select(static s => (IRegistrable)s).ToArray();
        return new PluginDefinition(
            PluginName,
            register: sources,
            disposeSync: ownsPackSet ? (_, _) => packSet.Dispose() : null);
    }

    public static PluginDefinition Create(IReadOnlyList<AssetMount> mounts)
    {
        ArgumentNullException.ThrowIfNull(mounts);
        var byRoot = new Dictionary<string, ContentPackSet>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var sources = new IRegistrable[mounts.Count];
        try
        {
            for (var i = 0; i < mounts.Count; i++)
            {
                var mount = mounts[i];
                var fullRoot = Path.GetFullPath(mount.Root);
                if (!byRoot.TryGetValue(fullRoot, out var packSet))
                {
                    packSet = ContentPackSet.OpenDirectory(fullRoot);
                    byRoot[fullRoot] = packSet;
                }
                sources[i] = packSet.CreateSources([mount])[0];
            }
        }
        catch
        {
            foreach (var s in byRoot.Values)
                s.Dispose();
            throw;
        }

        var owned = byRoot.Values.ToArray();
        return new PluginDefinition(
            PluginName,
            register: sources,
            disposeSync: (_, _) =>
            {
                foreach (var s in owned)
                    s.Dispose();
            });
    }
}
