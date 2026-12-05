using System.Text.Json.Nodes;

namespace Icicle.Core.Protocol;

/// <summary>Serialized <c>.icicle/endpoint.json</c> written by running Hosts for auto-discovery.</summary>
public sealed record EndpointFile(
    string Format,
    string Url,
    IReadOnlyList<string> Apps)
{
    public const string CurrentFormat = "icicle.endpoint@1";
    public const string EndpointFileName = ".icicle/endpoint.json";

    public JsonObject ToJson() => new()
    {
        ["format"] = Format,
        ["url"] = Url,
        ["apps"] = JsonUtil.StringArray(Apps),
    };

    public string ToJsonString() => JsonUtil.ToCompactJson(ToJson());

    public static EndpointFile Parse(string text)
    {
        var obj = JsonNode.Parse(text) as JsonObject
            ?? throw new FormatException($"Endpoint file must be \"{CurrentFormat}\".");
        if (!JsonSchemaValidator.TryGetString(obj["format"], out var fmt) || fmt != CurrentFormat ||
            !JsonSchemaValidator.TryGetString(obj["url"], out var url) ||
            obj["apps"] is not JsonArray arr)
        {
            throw new FormatException($"Endpoint file must be \"{CurrentFormat}\".");
        }
        var apps = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (JsonSchemaValidator.TryGetString(item, out var s)) apps.Add(s);
        }
        return new EndpointFile(fmt, url, apps);
    }
}

/// <summary>Typed lightweight JSON-RPC 2.0 client over any <see cref="ProtocolSend"/> transport.</summary>
public class ProtocolClient
{
    public const string EndpointFileName = EndpointFile.EndpointFileName;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly ProtocolSend? _send;
    private readonly IInProcessRpcTransport? _direct;
    private readonly Func<string, TimeSpan?> _timeoutFor;
    private long _nextId;

    public bool IsDirectInProcess => _direct is not null;

    /// <summary>Current monotonic change version when backed by an <see cref="IVersionedRpcTransport"/>, else <see langword="null"/>.</summary>
    public long? ChangeVersion => (_direct as IVersionedRpcTransport)?.ChangeVersion;

    public ProtocolClient(ProtocolSend send, TimeSpan? timeout = null)
        : this(send, _ => timeout ?? DefaultTimeout)
    {
    }

    public ProtocolClient(ProtocolSend send, Func<string, TimeSpan?> timeoutFor)
    {
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(timeoutFor);
        _send = send;
        _direct = send.Target as IInProcessRpcTransport;
        _timeoutFor = timeoutFor;
    }

    public ProtocolClient(IInProcessRpcTransport transport, TimeSpan? timeout = null)
        : this(transport, _ => timeout ?? DefaultTimeout)
    {
    }

    public ProtocolClient(IInProcessRpcTransport transport, Func<string, TimeSpan?> timeoutFor)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(timeoutFor);
        _direct = transport;
        _timeoutFor = timeoutFor;
    }

    /// <summary>Calls <paramref name="method"/> directly via <see cref="IInProcessRpcTransport"/> when available, avoiding string serialization.</summary>
    public Task<JsonNode?> CallNodeAsync(
        string method,
        JsonNode? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (_direct is not null)
            return CallDirectAsync(_direct, method, parameters, cancellationToken);
        if (parameters is not null && parameters is not JsonObject)
            return Task.FromException<JsonNode?>(IcicleError.InvalidParams("", "must be an object"));
        return CallAsync(method, parameters as JsonObject, cancellationToken);
    }

    public async Task<JsonNode?> CallAsync(
        string method,
        JsonObject? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (_direct is not null)
            return await CallDirectAsync(_direct, method, parameters, cancellationToken).ConfigureAwait(false);

        var id = Interlocked.Increment(ref _nextId);
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters?.DeepClone() ?? new JsonObject(),
        };

        var timeout = _timeoutFor(method);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout.HasValue && timeout.Value != Timeout.InfiniteTimeSpan)
            cts.CancelAfter(timeout.Value);

        string? raw;
        try
        {
            raw = await _send!(JsonUtil.ToCompactJson(req), cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeout.HasValue)
        {
            throw new IcicleError(
                IcicleErrorCodes.Timeout,
                $"Call to \"{method}\" timed out after {timeout.Value.TotalMilliseconds:0} ms.",
                innerException: ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new IcicleError(IcicleErrorCodes.Disconnected, "The request was canceled.", innerException: ex);
        }

        if (string.IsNullOrEmpty(raw))
            throw new IcicleError(IcicleErrorCodes.Disconnected, $"Transport returned no response for \"{method}\".");

        var resp = JsonNode.Parse(raw) as JsonObject
            ?? throw new IcicleError(IcicleErrorCodes.ParseError, "JSON-RPC response was not an object.");

        if (resp["error"] is JsonObject errObj)
            throw ParseErrorObject(errObj);

        return resp["result"];
    }

    private async Task<JsonNode?> CallDirectAsync(
        IInProcessRpcTransport direct,
        string method,
        JsonNode? parameters,
        CancellationToken cancellationToken)
    {
        var timeout = _timeoutFor(method);
        var hasTimeout = timeout.HasValue && timeout.Value != Timeout.InfiniteTimeSpan;
        CancellationTokenSource? cts = null;
        var token = cancellationToken;
        if (hasTimeout)
        {
            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout!.Value);
            token = cts.Token;
        }
        try
        {
            return await direct.CallNodeAsync(method, parameters, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && hasTimeout)
        {
            throw new IcicleError(
                IcicleErrorCodes.Timeout,
                $"Call to \"{method}\" timed out after {timeout!.Value.TotalMilliseconds:0} ms.",
                innerException: ex);
        }
        catch (IcicleError err) when (err.Code == IcicleErrorCodes.Disconnected && !cancellationToken.IsCancellationRequested && hasTimeout && cts!.IsCancellationRequested)
        {
            throw new IcicleError(
                IcicleErrorCodes.Timeout,
                $"Call to \"{method}\" timed out after {timeout!.Value.TotalMilliseconds:0} ms.",
                innerException: err);
        }
        catch (OperationCanceledException ex)
        {
            throw new IcicleError(IcicleErrorCodes.Disconnected, "The request was canceled.", innerException: ex);
        }
        finally
        {
            cts?.Dispose();
        }
    }

    public async Task NotifyAsync(string method, JsonObject? parameters = null, CancellationToken cancellationToken = default)
    {
        if (_direct is not null)
        {
            try { await _direct.CallNodeAsync(method, parameters, cancellationToken).ConfigureAwait(false); }
            catch (IcicleError) { /* JSON-RPC notifications suppress error responses */ }
            return;
        }
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters?.DeepClone() ?? new JsonObject(),
        };
        await _send!(JsonUtil.ToCompactJson(req), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<JsonNode?>> BatchAsync(
        IReadOnlyList<(string Method, JsonObject? Params)> calls,
        CancellationToken cancellationToken = default)
    {
        if (calls.Count == 0) return [];
        if (_direct is not null)
        {
            var directResults = new JsonNode?[calls.Count];
            for (var i = 0; i < calls.Count; i++)
            {
                directResults[i] = await _direct.CallNodeAsync(calls[i].Method, calls[i].Params, cancellationToken).ConfigureAwait(false);
            }
            return directResults;
        }
        var arr = new JsonArray();
        var ids = new long[calls.Count];
        for (var i = 0; i < calls.Count; i++)
        {
            ids[i] = Interlocked.Increment(ref _nextId);
            arr.Add((JsonNode?)new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = ids[i],
                ["method"] = calls[i].Method,
                ["params"] = calls[i].Params?.DeepClone() ?? new JsonObject(),
            });
        }
        var raw = await _send!(JsonUtil.ToCompactJson(arr), cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw)) return new JsonNode?[calls.Count];
        var respArr = JsonNode.Parse(raw) as JsonArray
            ?? throw new IcicleError(IcicleErrorCodes.ParseError, "JSON-RPC batch response was not an array.");

        var byId = new Dictionary<long, JsonObject>(respArr.Count);
        foreach (var item in respArr)
        {
            if (item is JsonObject ro && JsonSchemaValidator.TryGetInt64(ro["id"], out var rid))
                byId[rid] = ro;
        }
        var results = new JsonNode?[calls.Count];
        for (var i = 0; i < calls.Count; i++)
        {
            if (!byId.TryGetValue(ids[i], out var ro)) continue;
            if (ro["error"] is JsonObject eo) throw ParseErrorObject(eo);
            results[i] = ro["result"];
        }
        return results;
    }

    public Task<JsonNode?> DiscoverAsync(CancellationToken ct = default) => CallAsync("rpc.discover", null, ct);
    public Task<JsonNode?> AppInfoAsync(CancellationToken ct = default) => CallAsync("app.info", null, ct);
    public Task<JsonNode?> WorldHashAsync(bool detail = false, CancellationToken ct = default) =>
        CallAsync("world.hash", detail ? new JsonObject { ["detail"] = true } : null, ct);
    public Task<JsonNode?> SaveSceneAsync(string? path = null, CancellationToken ct = default) =>
        CallAsync("scene.save", path is null ? null : new JsonObject { ["path"] = path }, ct);
    public Task<JsonNode?> LoadSceneAsync(JsonObject scene, string mode = "replace", CancellationToken ct = default) =>
        CallAsync("scene.load", new JsonObject { ["scene"] = scene.DeepClone(), ["mode"] = mode }, ct);
    public Task<JsonNode?> ApplyWorldOpsAsync(JsonArray ops, CancellationToken ct = default) =>
        CallAsync("world.apply", new JsonObject { ["ops"] = ops.DeepClone() }, ct);

    internal static IcicleError ParseErrorObject(JsonObject errObj)
    {
        var rpcCode = JsonSchemaValidator.TryGetInt64(errObj["code"], out var c) ? (int)c : -32010;
        var msg = JsonSchemaValidator.TryGetString(errObj["message"], out var m) ? m : "RPC error";
        var data = errObj["data"] as JsonObject;
        var kind = data is not null && JsonSchemaValidator.TryGetString(data["kind"], out var k)
            ? k
            : IcicleErrorCodes.MethodFailed;
        var hint = data is not null && JsonSchemaValidator.TryGetString(data["hint"], out var h) ? h : null;
        var path = data is not null && JsonSchemaValidator.TryGetString(data["path"], out var p) ? p : null;
        string[]? cands = null;
        if (data?["candidates"] is JsonArray ca)
            cands = ca.Select(static x => JsonSchemaValidator.TryGetString(x, out var s) ? s : string.Empty).ToArray();
        return new IcicleError(kind, msg, data is null ? null : (JsonObject)data.DeepClone(), hint, path, cands, rpcCode);
    }
}

/// <summary>Read-only inspection client wrapper refusing non-read invocations locally via discovered metadata or server enforcement.</summary>
public sealed class ReadOnlyClient(App app, TimeSpan? timeout = null)
    : ProtocolClient((app.Inspection ?? new InspectionServer(app)).CreateHandler(new InspectionServeOptions(ReadOnly: true)), timeout);
