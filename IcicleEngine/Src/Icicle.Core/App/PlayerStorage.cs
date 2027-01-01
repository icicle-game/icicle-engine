using System.Text;

namespace Icicle.Core;

/// <summary>
/// What the game keeps for one player: the progress apart from the preferences, and each profile apart from the others. Both are parts
/// of the storage they are made from, so what is saved there takes its turn with all else.
/// </summary>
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

    private sealed class Scope(HostStorage whole, string scope) : HostStorage(whole)
    {
        private readonly HostStorage _whole = whole;

        public override string Backend => _whole.Backend;

        protected internal override ValueTask<string?> ReadAsync(string key, CancellationToken cancellationToken) =>
            _whole.ReadAsync(scope + key, cancellationToken);

        protected internal override ValueTask PutAsync(string key, string value, CancellationToken cancellationToken) =>
            _whole.PutAsync(scope + key, value, cancellationToken);

        protected internal override ValueTask<bool> ReplaceAsync(string key, string? expected, string value, string? backupKey,
            CancellationToken cancellationToken) =>
            _whole.ReplaceAsync(scope + key, expected, value, backupKey is null ? null : scope + backupKey, cancellationToken);

        protected internal override ValueTask DeleteAsync(string key, CancellationToken cancellationToken) =>
            _whole.DeleteAsync(scope + key, cancellationToken);

        protected internal override async ValueTask<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken)
        {
            var keys = await _whole.ListAsync(scope + prefix, cancellationToken).ConfigureAwait(false);
            return keys.Select(key => key[scope.Length..]).ToArray();
        }
    }
}
