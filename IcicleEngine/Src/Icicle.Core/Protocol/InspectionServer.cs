using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Icicle.Core.Protocol;

/// <summary>Transport delegate carrying raw JSON-RPC 2.0 request/response strings (<see langword="null"/> for notifications).</summary>
public delegate Task<string?> ProtocolSend(string message, CancellationToken cancellationToken = default);

/// <summary>Direct in-process JSON-RPC transport bypassing string serialization and parsing round-trips.</summary>
public interface IInProcessRpcTransport
{
    /// <summary>Invokes <paramref name="method"/> directly with <paramref name="parameters"/> and returns the result node.</summary>
    Task<JsonNode?> CallNodeAsync(string method, JsonNode? parameters = null, CancellationToken cancellationToken = default);
}

/// <summary>In-process JSON-RPC transport exposing a monotonic change version so local callers skip redundant idle polls.</summary>
public interface IVersionedRpcTransport : IInProcessRpcTransport
{
    /// <summary>Monotonic stamp advancing when the target App steps, mutates via RPC or World changes, writes logs, or is replaced.</summary>
    long ChangeVersion { get; }
}

public sealed record InspectionServeOptions(
    bool ReadOnly = false,
    Action<string>? Notify = null,
    CancellationToken CancellationToken = default);

/// <summary>
/// JSON-RPC 2.0 Inspection Server supporting single, sequential batch, and notification messages,
/// OpenRPC 1.3.2 <c>rpc.discover</c>, synchronous <c>since</c> subscriptions (<c>rpc.subscribe</c> /
/// <c>rpc.unsubscribe</c> -> <c>rpc.notify</c>), and <c>readOnly</c> enforcement.
/// </summary>
public sealed class InspectionServer
{
    private static readonly IcicleError InvalidRequestError = new(
        IcicleErrorCodes.InvalidRequest,
        "Invalid request: send {\"jsonrpc\":\"2.0\",\"method\":…,\"params\"?:{…},\"id\"?:…} or a non-empty array of them.");

    private sealed class Subscription(
        string id,
        InspectionMethodDefinition method,
        JsonObject parameters,
        InspectionConnection connection)
    {
        public string Id { get; } = id;
        public InspectionMethodDefinition Method { get; } = method;
        public JsonObject Params { get; } = parameters;
        public InspectionConnection Connection { get; } = connection;
    }

    private sealed class SubscriptionHub
    {
        public readonly Lock Gate = new();
        public readonly Dictionary<string, Subscription> Active = new(StringComparer.Ordinal);
        public long NextId = 1;
    }

    private static readonly ConditionalWeakTable<App, SubscriptionHub> Hubs = new();

    private readonly App _app;
    private readonly Dictionary<string, RegistryEntry<InspectionMethodDefinition>> _entries;
    private readonly Dictionary<string, InspectionMethodDefinition> _methods;
    private long _changeVersion = 1;

    private sealed class DirectServerTransport(
        InspectionServer server,
        InspectionServeOptions opts,
        InspectionConnection conn) : IVersionedRpcTransport
    {
        private ProtocolSend? _raw;

        public long ChangeVersion => server.ChangeVersion;

        public Task<JsonNode?> CallNodeAsync(string method, JsonNode? parameters = null, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(method);
            JsonObject paramObj;
            if (parameters is null)
            {
                paramObj = new JsonObject();
            }
            else if (parameters is JsonObject po)
            {
                paramObj = po;
            }
            else
            {
                return Task.FromException<JsonNode?>(IcicleError.InvalidParams("", "must be an object"));
            }
            return server.InvokeDirectAsync(method, paramObj, opts, conn, cancellationToken);
        }

        public Task<string?> SendRawAsync(string message, CancellationToken cancellationToken = default)
        {
            _raw ??= WrapJsonRpc((method, parameters) =>
                new ValueTask<JsonNode?>(server.InvokeMethodCoreAsync(method, parameters, opts, conn)),
                opts.CancellationToken);
            return _raw(message, cancellationToken);
        }
    }

    public InspectionServer(App app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var entries = app.Registry.GetEntries(InspectionMethodDefinition.Kind);
        if (!entries.Any(static e => string.Equals(e.Plugin, InspectionPlugin.Name, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"The App has no Inspection Protocol: add {InspectionPlugin.Name} to its Plugins.");
        }
        _app = app;
        _entries = entries.ToDictionary(static e => e.Id, StringComparer.Ordinal);
        _methods = entries.ToDictionary(static e => e.Id, static e => e.Value, StringComparer.Ordinal);
        app.OnStep(() =>
        {
            Interlocked.Increment(ref _changeVersion);
            PollSubscriptions(app);
        });
        var prevObserve = app.World.Observe;
        app.World.Observe = (kind, entity, components) =>
        {
            prevObserve?.Invoke(kind, entity, components);
            // An image brings its own World tick, which can be any older one, and the version must still advance.
            Interlocked.Add(ref _changeVersion, kind == StructuralChangeKind.Replace ? 1L << 32 : 1);
        };
    }

    public App App => _app;
    public IReadOnlyDictionary<string, InspectionMethodDefinition> Methods => _methods;

    /// <summary>Monotonic stamp combining RPC/step/structural mutations, log cursor, and world tick.</summary>
    public long ChangeVersion => unchecked(Volatile.Read(ref _changeVersion) + _app.Log.End + _app.World.Tick);

    /// <summary>Explicitly advances <see cref="ChangeVersion"/>.</summary>
    public void BumpChangeVersion() => Interlocked.Increment(ref _changeVersion);

    /// <summary>Creates a direct in-process transport bypassing JSON string serialization and parsing.</summary>
    public IVersionedRpcTransport CreateDirectTransport(InspectionServeOptions? options = null) =>
        CreateDirectAdapter(options);

    /// <summary>Builds a wire JSON-RPC <see cref="ProtocolSend"/> handler over this server with the requested options.</summary>
    public ProtocolSend CreateHandler(InspectionServeOptions? options = null)
    {
        var adapter = CreateDirectAdapter(options);
        return (message, ct) => adapter.SendRawAsync(message, ct);
    }

    private DirectServerTransport CreateDirectAdapter(InspectionServeOptions? options)
    {
        var opts = options ?? new InspectionServeOptions();
        var conn = new InspectionConnection(
            opts.Notify is null
                ? null
                : (method, p) =>
                {
                    var notif = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = method,
                        ["params"] = p.DeepClone(),
                    };
                    opts.Notify(JsonUtil.ToCompactJson(notif));
                },
            opts.CancellationToken);
        return new DirectServerTransport(this, opts, conn);
    }

    private async Task<JsonNode?> InvokeDirectAsync(
        string method,
        JsonObject parameters,
        InspectionServeOptions opts,
        InspectionConnection conn,
        CancellationToken callToken)
    {
        try
        {
            if (opts.CancellationToken.IsCancellationRequested || callToken.IsCancellationRequested)
                throw new IcicleError(IcicleErrorCodes.Disconnected, "This connection has ended.");
            var result = await InvokeMethodCoreAsync(method, parameters, opts, conn).ConfigureAwait(false);
            return result is { Parent: not null } ? result.DeepClone() : result;
        }
        catch (IcicleError)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new IcicleError(IcicleErrorCodes.Disconnected, "This connection has ended.", innerException: ex);
        }
        catch (Exception ex)
        {
            throw new IcicleError(IcicleErrorCodes.MethodFailed, $"Method \"{method}\" failed: {ex.Message}", innerException: ex);
        }
    }

    private async Task<JsonNode?> InvokeMethodCoreAsync(
        string method,
        JsonObject parameters,
        InspectionServeOptions opts,
        InspectionConnection conn)
    {
        if (_app.Stepping)
        {
            throw new IcicleError(
                IcicleErrorCodes.Busy,
                "The App is in the middle of a Step.",
                hint: "Inspection Methods run between Steps; call them from outside Systems.");
        }
        if (!_methods.TryGetValue(method, out var def))
            throw IcicleError.UnknownMethod(method, _methods.Keys);

        var effect = InspectionEffectExtensions.CallEffect(def.Effect, def.WriteParams, parameters);
        return await RunMethodAsync(
            def.Id,
            def.Effect,
            def.WriteParams,
            def.ParamsSchema,
            parameters,
            opts.ReadOnly,
            async () =>
            {
                JsonNode? result = null;
                Task<JsonNode?>? suspended = null;
                var ctx = new InspectionContext(_app, conn) { Effect = effect, Declared = def.Effect };
                var ran = ctx.TryBetweenSteps(() =>
                {
                    try
                    {
                        var running = def.InvokeAsync(parameters, ctx);
                        if (running.IsCompleted)
                        {
                            result = running.GetAwaiter().GetResult();
                            _app.History?.Called(def, parameters);
                        }
                        else suspended = running.AsTask();
                    }
                    finally
                    {
                        if (suspended is null) EndCall(effect);
                    }
                    return true;
                }, out _);
                if (!ran) throw Disposing($"\"{def.Id}\" did not run");
                if (suspended is null) return result;

                // What the handler does from here on takes its own turns, inside ctx.BetweenSteps.
                try
                {
                    result = await suspended.ConfigureAwait(false);
                    _app.TryBetweenSteps(() => _app.History?.Called(def, parameters));
                }
                finally
                {
                    ran = _app.TryBetweenSteps(() => EndCall(effect));
                }
                return ran ? result : throw Disposing($"\"{def.Id}\" resumed after that, so its result was dropped");
            }).ConfigureAwait(false);
    }

    // Only a call that ran can have changed anything; one rejected for read-only or bad params did not.
    private void EndCall(InspectionEffect effect)
    {
        if (effect == InspectionEffect.Read) return;
        Interlocked.Increment(ref _changeVersion);
        PollSubscriptions(_app);
        _app.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
    }

    internal static IcicleError Disposing(string what) =>
        new(IcicleErrorCodes.BadState, $"The App is being disposed; {what}.");

    public Task<string?> HandleMessageAsync(string message, InspectionServeOptions? options = null) =>
        CreateHandler(options)(message, options?.CancellationToken ?? default);

    public JsonObject BuildOpenRpcDocument()
    {
        var methodDocs = new JsonArray();
        foreach (var e in _entries.Values.OrderBy(static e => e.Id, StringComparer.Ordinal))
        {
            methodDocs.Add((JsonNode?)DescribeMethod(e.Value.Id, e.Value.Summary, e.Value.Effect, e.Value.WriteParams, e.Value.ParamsSchema, e.Value.ResultSchema, e.Plugin));
        }
        return new JsonObject
        {
            ["openrpc"] = "1.3.2",
            ["info"] = new JsonObject
            {
                ["title"] = "icicle",
                ["version"] = "0.0.0",
            },
            ["methods"] = methodDocs,
        };
    }

    internal static JsonObject DescribeMethod(
        string id,
        string summary,
        InspectionEffect effect,
        IReadOnlyList<string>? writeParams,
        JsonObject paramsSchema,
        JsonObject resultSchema,
        string plugin)
    {
        var paramList = new JsonArray();
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (paramsSchema["required"] is JsonArray reqArr)
        {
            foreach (var r in reqArr)
            {
                if (JsonSchemaValidator.TryGetString(r, out var rs)) required.Add(rs);
            }
        }
        if (paramsSchema["properties"] is JsonObject props)
        {
            foreach (var (name, schemaNode) in props)
            {
                paramList.Add((JsonNode?)new JsonObject
                {
                    ["name"] = name,
                    ["required"] = required.Contains(name),
                    ["schema"] = schemaNode?.DeepClone() ?? new JsonObject(),
                });
            }
        }

        var doc = new JsonObject
        {
            ["name"] = id,
            ["summary"] = summary,
            ["paramStructure"] = "by-name",
            ["params"] = paramList,
            ["result"] = new JsonObject
            {
                ["name"] = "result",
                ["schema"] = resultSchema.DeepClone(),
            },
            ["x-icicle-effect"] = effect.ToWireName(),
            ["x-icicle-plugin"] = plugin,
        };
        if (writeParams is { Count: > 0 })
            doc["x-icicle-write-params"] = JsonUtil.StringArray(writeParams);
        return doc;
    }

    internal static async ValueTask<JsonNode?> RunMethodAsync(
        string id,
        InspectionEffect declaredEffect,
        IReadOnlyList<string>? writeParams,
        JsonObject paramsSchema,
        JsonObject parameters,
        bool readOnly,
        Func<ValueTask<JsonNode?>> invoke)
    {
        var effect = InspectionEffectExtensions.CallEffect(declaredEffect, writeParams, parameters);
        if (readOnly && effect != InspectionEffect.Read)
        {
            var hint = declaredEffect == InspectionEffect.Read && writeParams is { Count: > 0 }
                ? $"Without \"{string.Join("\" and \"", writeParams)}\" it is a read."
                : null;
            throw new IcicleError(
                IcicleErrorCodes.Forbidden,
                $"This call of \"{id}\" is a {effect.ToWireName()}, and this connection is read-only.",
                hint: hint);
        }
        var mismatch = JsonSchemaValidator.Validate(parameters, paramsSchema);
        if (mismatch is not null)
            throw IcicleError.InvalidParams(mismatch.Path, mismatch.Message);
        return await invoke().ConfigureAwait(false);
    }

    /// <summary>Generic JSON-RPC 2.0 single/batch/notification dispatcher.</summary>
    public static ProtocolSend WrapJsonRpc(
        Func<string, JsonObject, ValueTask<JsonNode?>> call,
        CancellationToken serverToken = default)
    {
        async Task<JsonObject?> AnswerOneAsync(JsonNode? node, CancellationToken ct)
        {
            if (node is not JsonObject req)
                return MakeErrorResponse(null, InvalidRequestError);

            var hasId = req.TryGetPropertyValue("id", out var idNode);
            var idValid = !hasId || idNode is null ||
                          (idNode is JsonValue idVal &&
                           idVal.GetValueKind() is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null);

            if (!JsonSchemaValidator.TryGetString(req["jsonrpc"], out var ver) || ver != "2.0" ||
                !JsonSchemaValidator.TryGetString(req["method"], out var method) ||
                !idValid)
            {
                return MakeErrorResponse(null, InvalidRequestError);
            }

            JsonObject parameters;
            if (!req.TryGetPropertyValue("params", out var pNode) || pNode is null)
            {
                parameters = new JsonObject();
            }
            else if (pNode is JsonObject po)
            {
                parameters = po;
            }
            else
            {
                return hasId
                    ? MakeErrorResponse(idNode, IcicleError.InvalidParams("", "must be an object"))
                    : null;
            }

            try
            {
                if (serverToken.IsCancellationRequested || ct.IsCancellationRequested)
                    throw new IcicleError(IcicleErrorCodes.Disconnected, "This connection has ended.");
                var result = await call(method, parameters).ConfigureAwait(false);
                if (!hasId) return null;
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = idNode?.DeepClone(),
                    ["result"] = result is { Parent: not null } ? result.DeepClone() : result,
                };
            }
            catch (IcicleError err)
            {
                return hasId ? MakeErrorResponse(idNode, err) : null;
            }
            catch (OperationCanceledException)
            {
                var err = new IcicleError(IcicleErrorCodes.Disconnected, "This connection has ended.");
                return hasId ? MakeErrorResponse(idNode, err) : null;
            }
            catch (Exception ex)
            {
                var err = new IcicleError(IcicleErrorCodes.MethodFailed, $"Method \"{method}\" failed: {ex.Message}", innerException: ex);
                return hasId ? MakeErrorResponse(idNode, err) : null;
            }
        }

        return async (message, callToken) =>
        {
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(message);
            }
            catch (Exception ex)
            {
                var err = new IcicleError(IcicleErrorCodes.ParseError, $"Parse error: {ex.Message}");
                return JsonUtil.ToCompactJson(MakeErrorResponse(null, err));
            }

            if (parsed is not JsonArray batch)
            {
                var resp = await AnswerOneAsync(parsed, callToken).ConfigureAwait(false);
                return resp is null ? null : JsonUtil.ToCompactJson(resp);
            }

            if (batch.Count == 0)
                return JsonUtil.ToCompactJson(MakeErrorResponse(null, InvalidRequestError));

            // Execute batch requests strictly sequentially without interleaving Steps.
            var responses = new JsonArray();
            foreach (var item in batch)
            {
                var resp = await AnswerOneAsync(item, callToken).ConfigureAwait(false);
                if (resp is not null) responses.Add((JsonNode?)resp);
            }
            return responses.Count > 0 ? JsonUtil.ToCompactJson(responses) : null;
        };
    }

    internal static JsonObject MakeErrorResponse(JsonNode? id, IcicleError error)
    {
        var data = error.Data is null ? new JsonObject() : (JsonObject)error.Data.DeepClone();
        data["kind"] = error.Code;
        if (error.Hint is not null) data["hint"] = error.Hint;
        if (error.Path is not null) data["path"] = error.Path;
        if (error.Candidates is { Count: > 0 } && !data.ContainsKey("candidates"))
            data["candidates"] = JsonUtil.StringArray(error.Candidates);

        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = error.JsonRpcCode,
                ["message"] = error.Message,
                ["data"] = data,
            },
        };
    }

    internal static JsonObject Subscribe(JsonFields p, InspectionContext ctx)
    {
        if (ctx.Connection.Notify is null)
            throw new IcicleError(IcicleErrorCodes.BadState, "This transport cannot push notifications for rpc.subscribe.");

        var methodName = p.String("method");
        var subParams = p.Json("params")?.DeepClone().AsObject() ?? [];

        var entry = ctx.App.Registry.GetEntry(InspectionMethodDefinition.Kind, methodName)
            ?? throw IcicleError.UnknownMethod(
                methodName,
                ctx.App.Registry.GetEntries(InspectionMethodDefinition.Kind).Select(static e => e.Id));
        var m = entry.Value;

        if (InspectionEffectExtensions.CallEffect(m.Effect, m.WriteParams, subParams) != InspectionEffect.Read)
            throw IcicleError.InvalidParams("method", $"\"{methodName}\" is not a read method");
        if (!m.IsSynchronous)
            throw IcicleError.InvalidParams("method", $"\"{methodName}\" is asynchronous and cannot be subscribed to");
        var props = m.ParamsSchema["properties"] as JsonObject;
        if (props is null || !props.ContainsKey("since"))
            throw IcicleError.InvalidParams("method", $"\"{methodName}\" does not accept a \"since\" cursor parameter");

        var mismatch = JsonSchemaValidator.Validate(subParams, m.ParamsSchema);
        if (mismatch is not null)
            throw IcicleError.InvalidParams($"params.{mismatch.Path}".TrimEnd('.'), mismatch.Message);

        // Initial synchronous read establishes cursor.
        var initial = m.InvokeSync(subParams, ctx);
        if (initial is JsonObject initObj && initObj.TryGetPropertyValue("cursor", out var initCursor) && initCursor is not null)
            subParams["since"] = initCursor.DeepClone();

        var hub = Hubs.GetOrCreateValue(ctx.App);
        string subId;
        lock (hub.Gate)
        {
            subId = $"sub-{hub.NextId++}";
            hub.Active[subId] = new Subscription(subId, m, subParams, ctx.Connection);
        }

        return new JsonObject
        {
            ["subscription"] = subId,
            ["initial"] = initial?.DeepClone(),
        };
    }

    internal static JsonObject Unsubscribe(JsonFields p, InspectionContext ctx)
    {
        var subId = p.String("subscription");
        if (Hubs.TryGetValue(ctx.App, out var hub))
        {
            lock (hub.Gate)
            {
                if (hub.Active.TryGetValue(subId, out var sub) && ReferenceEquals(sub.Connection, ctx.Connection) && hub.Active.Remove(subId)) return [];
            }
        }
        throw p.Invalid("subscription", "is not a subscription of this client");
    }

    /// <summary>
    /// Reads every subscription and pushes what is new. Runs in a turn on the World. A connection that fails to take a
    /// push loses its subscriptions; the Step or call that polls goes on.
    /// </summary>
    private static void PollSubscriptions(App app)
    {
        if (!Hubs.TryGetValue(app, out var hub)) return;
        Subscription[] subs;
        lock (hub.Gate)
        {
            if (hub.Active.Count == 0) return;
            subs = [.. hub.Active.Values];
        }

        foreach (var sub in subs)
        {
            lock (hub.Gate)
            {
                if (sub.Connection.CancellationToken.IsCancellationRequested) hub.Active.Remove(sub.Id);
                if (!hub.Active.ContainsKey(sub.Id)) continue;
            }
            var push = new JsonObject { ["subscription"] = sub.Id };
            try
            {
                if (sub.Method.InvokeSync(sub.Params, new InspectionContext(app, sub.Connection)) is not JsonObject read) continue;
                if (read["cursor"] is { } cursor) sub.Params["since"] = cursor.DeepClone();
                if (!read.Any(static p => p.Value is JsonArray { Count: > 0 })) continue;
                push["result"] = read.DeepClone();
            }
            catch (Exception ex)
            {
                lock (hub.Gate) hub.Active.Remove(sub.Id);
                var err = ex as IcicleError ?? new IcicleError(IcicleErrorCodes.MethodFailed, ex.Message);
                push["error"] = new JsonObject
                {
                    ["code"] = err.JsonRpcCode,
                    ["kind"] = err.Code,
                    ["message"] = err.Message,
                };
            }
            try
            {
                sub.Connection.Notify!("rpc.notify", push);
            }
            catch (Exception ex)
            {
                lock (hub.Gate)
                {
                    foreach (var other in subs)
                    {
                        if (ReferenceEquals(other.Connection, sub.Connection)) hub.Active.Remove(other.Id);
                    }
                }
                app.Log.Write(LogLevel.Warn, "icicle.inspection", $"A connection lost its subscriptions, as a push to it failed: {ex.Message}");
            }
        }
    }
}

/// <summary>Registers <c>rpc.*</c> and all built-in core Inspection Protocol JSON-RPC 2.0 methods.</summary>
public static class InspectionPlugin
{
    public const string Name = "icicle.inspection";

    public static InspectionMethodDefinition DiscoverMethod { get; } = InspectionMethodDefinition.DefineSync(
        "rpc.discover",
        "Returns the OpenRPC 1.3.2 document describing every registered Inspection Method.",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.OpenObjectSchema(),
        static (_, ctx) => ctx.App.Inspection.BuildOpenRpcDocument());

    public static InspectionMethodDefinition SubscribeMethod { get; } = InspectionMethodDefinition.DefineSync(
        "rpc.subscribe",
        "Subscribes to a synchronous read method accepting a since cursor, pushing rpc.notify when any array changes.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["method"] = JsonSchemaValidator.StringSchema(),
                ["params"] = JsonSchemaValidator.OpenObjectSchema(),
            },
            required: ["method"]),
        JsonSchemaValidator.OpenObjectSchema(),
        InspectionServer.Subscribe);

    public static InspectionMethodDefinition UnsubscribeMethod { get; } = InspectionMethodDefinition.DefineSync(
        "rpc.unsubscribe",
        "Ends one of this client's subscriptions; no rpc.notify for it follows.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["subscription"] = JsonSchemaValidator.StringSchema() },
            required: ["subscription"]),
        JsonSchemaValidator.OpenObjectSchema(),
        InspectionServer.Unsubscribe);

    public static PluginDefinition Instance { get; } = new(
        Name,
        register:
        [
            DiscoverMethod,
            SubscribeMethod,
            UnsubscribeMethod,
            .. CoreInspectionMethods.All,
        ]);
}
