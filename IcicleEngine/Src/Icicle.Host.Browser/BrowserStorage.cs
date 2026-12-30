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

    public override async ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default)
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

    public override async ValueTask<bool> TryReplaceAsync(string key, string? expected, string value,
        string? backupKey = null, CancellationToken cancellationToken = default)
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

    public override async ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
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

    public override async ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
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

    public override async ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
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
