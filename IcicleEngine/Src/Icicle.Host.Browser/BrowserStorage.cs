using System.Text.Json;
using Icicle.Core;

namespace Icicle.Host.Browser;

/// <summary>
/// <see cref="IHostStorage"/> backed by browser <c>localStorage</c> (<c>icicle.save:</c> prefix),
/// transparently falling back to an in-memory map if storage access throws.
/// </summary>
public sealed class BrowserStorage : IHostStorage
{
    public const string KeyPrefix = "icicle.save:";

    private readonly IBrowserBridge _bridge;
    private readonly Dictionary<string, string> _fallback = new(StringComparer.Ordinal);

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
            var value = _bridge.StorageGet(key);
            if (value is not null)
                return ValueTask.FromResult<string?>(value);
        }
        catch
        {
            // Fall through to in-memory map when localStorage is blocked.
        }
        return ValueTask.FromResult(_fallback.TryGetValue(key, out var mem) ? mem : null);
    }

    public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        try
        {
            _bridge.StorageSet(key, value);
            _fallback.Remove(key);
        }
        catch
        {
            _fallback[key] = value;
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            _bridge.StorageRemove(key);
        }
        catch
        {
            // Ignore blocked storage on delete.
        }
        _fallback.Remove(key);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            var json = _bridge.StorageKeysJson(prefix);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                        keys.Add(s);
                }
            }
        }
        catch
        {
            // Fall back to in-memory keys only.
        }

        foreach (var k in _fallback.Keys)
        {
            if (k.StartsWith(prefix, StringComparison.Ordinal))
                keys.Add(k);
        }
        return ValueTask.FromResult<IReadOnlyList<string>>([.. keys]);
    }
}
