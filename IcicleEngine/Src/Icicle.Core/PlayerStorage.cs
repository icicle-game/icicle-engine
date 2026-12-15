using System.Text;

namespace Icicle.Core;

/// <summary>Separate a player's progress and preferences on the project's existing storage backend.</summary>
public sealed class PlayerStorage
{
    public PlayerStorage(IHostStorage project, string profile = "default")
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        var id = Convert.ToHexStringLower(new UTF8Encoding(false, true).GetBytes(profile));
        Saves = new Scope(project, $"player/{id}/saves/");
        Settings = new Scope(project, $"player/{id}/settings/");
    }

    public IHostStorage Saves { get; }
    public IHostStorage Settings { get; }

    /// <summary>
    /// The storage a Project's Game sees on a host that keeps one store for every Project (mobile, Web): its keys under
    /// <c>project/&lt;storage ID&gt;/</c>. A Project without a storage ID keeps the original key space.
    /// </summary>
    public static IHostStorage ForProject(IHostStorage backend, string? storageId)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (storageId is null) return backend;
        return new Scope(backend, $"project/{Checked(storageId)}/");
    }

    /// <summary>The name of a Project's own store on a host that keeps one store per Project (desktop): <c>project-&lt;storage ID&gt;</c>.</summary>
    public static string StoreName(string storageId) => "project-" + Checked(storageId);

    private static string Checked(string storageId)
    {
        if (!Guid.TryParseExact(storageId, "N", out var id) || id == Guid.Empty || id.ToString("N") != storageId)
            throw new ArgumentException("Invalid project storage ID.", nameof(storageId));
        return storageId;
    }

    private sealed class Scope(IHostStorage backend, string scope) : IHostStorage
    {
        public string Backend => backend.Backend;

        public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            backend.GetAsync(scope + key, cancellationToken);

        public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default) =>
            backend.SetAsync(scope + key, value, cancellationToken);

        public ValueTask<bool> TryReplaceAsync(string key, string? expected, string value, string? backupKey = null,
            CancellationToken cancellationToken = default) =>
            backend.TryReplaceAsync(scope + key, expected, value, backupKey is null ? null : scope + backupKey, cancellationToken);

        public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            backend.RemoveAsync(scope + key, cancellationToken);

        public async ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
        {
            var keys = await backend.KeysAsync(scope + prefix, cancellationToken).ConfigureAwait(false);
            return keys.Select(key => key[scope.Length..]).ToArray();
        }
    }
}
