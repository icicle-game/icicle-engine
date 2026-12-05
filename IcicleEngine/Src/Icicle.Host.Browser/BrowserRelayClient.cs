using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Host.Browser;

public sealed record RelayRpcRequest(long Id, string? AppId, string Message, bool ReadOnly);

/// <summary>
/// WebSocket Relay client for dev/preview servers: announces <c>icicle:apps</c>,
/// answers <c>icicle:rpc</c>, and raises <c>icicle:files-changed</c> / <c>icicle:game-changed</c>.
/// </summary>
public sealed class BrowserRelayClient : IDisposable
{
    private readonly IBrowserBridge _bridge;
    private readonly bool _readOnly;
    private int _relayId;
    private bool _connected;
    private bool _disposed;

    public BrowserRelayClient(IBrowserBridge bridge, bool readOnly = false)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
        _readOnly = readOnly;
    }

    public bool IsConnected => _connected && !_disposed;
    public bool IsReadOnly => _readOnly;

    public event Action? Connected;
    public event Action? Disconnected;
    public event Action<string>? Error;
    public event Func<RelayRpcRequest, Task<string?>>? RpcRequested;
    public event Action<IReadOnlyList<string>>? FilesChanged;
    public event Action? GameChanged;

    public void Connect(string url)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Disconnect();
        _relayId = _bridge.RelayConnect(url, HandleIncomingMessage, HandleState);
    }

    public void Disconnect()
    {
        var id = Interlocked.Exchange(ref _relayId, 0);
        _connected = false;
        if (id != 0) _bridge.RelayClose(id);
    }

    public bool AnnounceApps(IEnumerable<(string AppId, string Instance)> apps, bool hasHost)
    {
        var arr = new JsonArray();
        foreach (var (appId, instance) in apps)
        {
            arr.Add((JsonNode)new JsonObject
            {
                ["appId"] = appId,
                ["instance"] = instance,
            });
        }
        return SendCustomEvent("icicle:apps", new JsonObject
        {
            ["apps"] = arr,
            ["host"] = hasHost,
        });
    }

    public bool SendRpcReply(long id, string? response)
    {
        var payload = new JsonObject { ["id"] = id };
        if (response is not null) payload["response"] = response;
        return SendCustomEvent("icicle:rpc", payload);
    }

    public bool SendRpcError(long id, string error) =>
        SendCustomEvent("icicle:rpc", new JsonObject
        {
            ["id"] = id,
            ["error"] = error,
        });

    public bool SendCustomEvent(string eventName, JsonObject data)
    {
        var id = _relayId;
        if (id == 0 || _disposed) return false;
        var envelope = new JsonObject
        {
            ["type"] = "custom",
            ["event"] = eventName,
            ["data"] = data,
        };
        return _bridge.RelaySend(id, JsonUtil.ToCompactJson(envelope));
    }

    /// <summary>Processes a raw incoming Relay WebSocket frame (supports Vite custom envelope or direct <c>{ event, data }</c>).</summary>
    public void HandleIncomingMessage(string json)
    {
        if (_disposed || string.IsNullOrWhiteSpace(json)) return;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch { return; }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("event", out var evProp) || evProp.ValueKind != JsonValueKind.String)
                return;
            var eventName = evProp.GetString();
            var hasData = root.TryGetProperty("data", out var data);

            switch (eventName)
            {
                case "icicle:rpc" when hasData && data.ValueKind == JsonValueKind.Object:
                    DispatchRpc(data);
                    break;
                case "icicle:files-changed" when hasData && data.ValueKind == JsonValueKind.Object:
                    DispatchFilesChanged(data);
                    break;
                case "icicle:game-changed":
                    GameChanged?.Invoke();
                    break;
            }
        }
    }

    private void DispatchRpc(JsonElement data)
    {
        var id = data.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out var idv) ? idv : 0L;
        var appId = data.TryGetProperty("appId", out var appProp) && appProp.ValueKind == JsonValueKind.String
            ? appProp.GetString()
            : null;
        var message = data.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String
            ? msgProp.GetString() ?? string.Empty
            : string.Empty;
        var frameReadOnly = data.TryGetProperty("readOnly", out var roProp) && roProp.ValueKind == JsonValueKind.True;
        var readOnly = _readOnly || frameReadOnly;

        var handler = RpcRequested;
        if (handler is null)
        {
            SendRpcError(id, "No RPC handler is attached to the browser Relay client.");
            return;
        }
        _ = AnswerRpcAsync(handler, new RelayRpcRequest(id, appId, message, readOnly));
    }

    private async Task AnswerRpcAsync(Func<RelayRpcRequest, Task<string?>> handler, RelayRpcRequest request)
    {
        try
        {
            var response = await handler(request).ConfigureAwait(false);
            SendRpcReply(request.Id, response);
        }
        catch (Exception ex)
        {
            SendRpcError(request.Id, ex.Message);
        }
    }

    private void DispatchFilesChanged(JsonElement data)
    {
        if (!data.TryGetProperty("paths", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        var paths = new List<string>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } p)
                paths.Add(p);
        }
        if (paths.Count > 0) FilesChanged?.Invoke(paths);
    }

    private void HandleState(string state)
    {
        if (_disposed) return;
        switch (state)
        {
            case "open":
                _connected = true;
                Connected?.Invoke();
                break;
            case "close":
                _connected = false;
                Disconnected?.Invoke();
                break;
            case "error":
                Error?.Invoke("Relay WebSocket encountered an error.");
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect();
    }
}
