using System.Text;

namespace Icicle.Core;

/// <summary>What the game keeps for one player: the progress apart from the preferences, and each profile apart from the others.</summary>
public sealed class PlayerStorage
{
    public PlayerStorage(HostStorage project, string profile = "default")
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        var id = Convert.ToHexStringLower(new UTF8Encoding(false, true).GetBytes(profile));
        Saves = new Scope(project, $"player/{id}/saves/");
        Settings = new Scope(project, $"player/{id}/settings/");
    }

    /// <summary>Where the progress of this player goes, for <see cref="SaveStore{T}"/>.</summary>
    public HostStorage Saves { get; }
    /// <summary>Where the preferences of this player go, such as volume, language and controls.</summary>
    public HostStorage Settings { get; }

    /// <summary>
    /// The storage a Project's Game sees on a host that keeps one store for every Project (mobile, Web): its keys under
    /// <c>project/&lt;storage ID&gt;/</c>.
    /// </summary>
    public static HostStorage ForProject(HostStorage backend, string storageId)
    {
        ArgumentNullException.ThrowIfNull(backend);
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

    private sealed class Scope(HostStorage backend, string scope) : HostStorage
    {
        public override string Backend => backend.Backend;

        public override ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            backend.GetAsync(scope + key, cancellationToken);

        public override ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default) =>
            backend.SetAsync(scope + key, value, cancellationToken);

        public override ValueTask<bool> TryReplaceAsync(string key, string? expected, string value, string? backupKey = null,
            CancellationToken cancellationToken = default) =>
            backend.TryReplaceAsync(scope + key, expected, value, backupKey is null ? null : scope + backupKey, cancellationToken);

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            backend.RemoveAsync(scope + key, cancellationToken);

        public override async ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
        {
            var keys = await backend.KeysAsync(scope + prefix, cancellationToken).ConfigureAwait(false);
            return keys.Select(key => key[scope.Length..]).ToArray();
        }
    }
}
