using System.Text.Json;
using Icicle.Core;

namespace Icicle.Host.Browser;

/// <summary>
/// <see cref="IHostStorage"/> backed by browser <c>localStorage</c> (<c>icicle.save:</c> prefix).
/// Any storage failure (blocked, unavailable, quota exceeded) surfaces as an <see cref="IOException"/>.
/// </summary>
public sealed class BrowserStorage : IHostStorage
{
    public const string KeyPrefix = "icicle.save:";

    private readonly IBrowserBridge _bridge;

    public BrowserStorage(IBrowserBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
    }

    public string Backend => "localStorage";

    public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            return ValueTask.FromResult(_bridge.StorageGet(key));
        }
        catch (Exception ex)
        {
            throw new IOException($"Browser storage read failed for key '{key}': {ex.Message}", ex);
        }
    }

    public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        try
        {
            _bridge.StorageSet(key, value);
        }
        catch (Exception ex)
        {
            throw new IOException($"Browser storage write failed for key '{key}': {ex.Message}", ex);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            _bridge.StorageRemove(key);
        }
        catch (Exception ex)
        {
            throw new IOException($"Browser storage remove failed for key '{key}': {ex.Message}", ex);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        string json;
        try
        {
            json = _bridge.StorageKeysJson(prefix);
        }
        catch (Exception ex)
        {
            throw new IOException($"Browser storage key listing failed for prefix '{prefix}': {ex.Message}", ex);
        }

        var keys = new SortedSet<string>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        foreach (var item in doc.RootElement.EnumerateArray())
            keys.Add(item.GetString()!);
        return ValueTask.FromResult<IReadOnlyList<string>>([.. keys]);
    }
}
