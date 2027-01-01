using System.Text.Json;
using Icicle.Core;

namespace Icicle.Host.Browser;

/// <summary>
/// <see cref="HostStorage"/> backed by browser <c>localStorage</c> (<c>icicle.save:</c> prefix); a Dedicated Worker
/// reaches the page's <c>localStorage</c> through the page. Any storage failure (blocked, unavailable, quota
/// exceeded) surfaces as an <see cref="IOException"/>.
/// </summary>
public sealed class BrowserStorage : HostStorage
{
    public const string KeyPrefix = "icicle.save:";

    private readonly IBrowserBridge _bridge;

    public BrowserStorage(IBrowserBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
    }

    public override string Backend => "localStorage";

    protected internal override async ValueTask<string?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _bridge.StorageGetAsync(key).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new IOException($"Browser storage read failed for key '{key}': {ex.Message}", ex);
        }
    }

    protected internal override async ValueTask<bool> ReplaceAsync(string key, string? expected, string value,
        string? backupKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _bridge.StorageTryReplaceAsync(key, expected, value, backupKey).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException($"Browser storage write failed for key '{key}': {ex.Message}", ex);
        }
    }

    protected internal override async ValueTask PutAsync(string key, string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await _bridge.StorageSetAsync(key, value).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new IOException($"Browser storage write failed for key '{key}': {ex.Message}", ex);
        }
    }

    protected internal override async ValueTask DeleteAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await _bridge.StorageRemoveAsync(key).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new IOException($"Browser storage remove failed for key '{key}': {ex.Message}", ex);
        }
    }

    protected internal override async ValueTask<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string json;
        try
        {
            json = await _bridge.StorageKeysJsonAsync(prefix).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new IOException($"Browser storage key listing failed for prefix '{prefix}': {ex.Message}", ex);
        }

        var keys = new SortedSet<string>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        foreach (var item in doc.RootElement.EnumerateArray())
            keys.Add(item.GetString()!);
        return [.. keys];
    }
}
