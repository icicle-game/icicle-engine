using System.Text.Json.Nodes;

namespace Icicle.Core.Protocol;

/// <summary>Description of one App hosted by a multi-App Host (reported by <c>host.apps</c> and <c>host.apps_changed</c>).</summary>
public sealed record HostAppInfo(
    string AppId,
    string Mode,
    string Role,
    string Game,
    string Executor,
    int Generation,
    string Instance,
    string Status,
    string? LastError = null,
    int? CodeChanges = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["appId"] = AppId,
            ["mode"] = Mode,
            ["role"] = Role,
            ["game"] = Game,
            ["executor"] = Executor,
            ["generation"] = Generation,
            ["instance"] = Instance,
            ["status"] = Status,
        };
        if (LastError is not null) obj["lastError"] = LastError;
        if (CodeChanges.HasValue) obj["codeChanges"] = CodeChanges.Value;
        return obj;
    }
}

/// <summary>One Host-level JSON-RPC 2.0 method (<c>host.&lt;snake_case&gt;</c>).</summary>
public sealed class HostMethodDefinition(
    string id,
    string summary,
    InspectionEffect effect,
    JsonObject paramsSchema,
    JsonObject resultSchema,
    Func<JsonFields, ValueTask<JsonNode?>> handler)
{
    public string Id { get; } = id;
    public string Summary { get; } = summary;
    public InspectionEffect Effect { get; } = effect;
    public JsonObject ParamsSchema { get; } = paramsSchema;
    public JsonObject ResultSchema { get; } = resultSchema;
    public Func<JsonFields, ValueTask<JsonNode?>> Handler { get; } = handler;
}

/// <summary>
/// Callbacks supplied by a Host to build its standard <c>host.*</c> methods.
/// <see cref="Apps"/> and <see cref="Project"/> are required; the others are omitted when unsupported.
/// </summary>
public sealed class HostHandlers
{
    public required Func<JsonFields, ValueTask<JsonNode?>> Apps { get; init; }
    public required Func<JsonFields, ValueTask<JsonNode?>> Project { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? OpenProject { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? CloseProject { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? CreateApp { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? DisposeApp { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? RebuildApp { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? Plugins { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? SetPlugins { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? ContinueApp { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? Window { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? WindowControl { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? SetInputFocus { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? ImportFiles { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? Reveal { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? OpenCode { get; init; }
    public Func<JsonFields, ValueTask<JsonNode?>>? PickFiles { get; init; }
}

/// <summary>Builds the standard <c>host.*</c> methods, <c>host.apps_changed</c> notifications, and <see cref="ServeHost"/> router.</summary>
public static class HostMethods
{
    public static IReadOnlyList<string> StandardNames { get; } =
    [
        "host.apps",
        "host.project",
        "host.open_project",
        "host.close_project",
        "host.create_app",
        "host.dispose_app",
        "host.rebuild_app",
        "host.plugins",
        "host.set_plugins",
        "host.continue_app",
        "host.window",
        "host.window_control",
        "host.set_input_focus",
        "host.import_files",
        "host.reveal",
        "host.open_code",
        "host.pick_files",
    ];

    public static IReadOnlyList<HostMethodDefinition> Create(HostHandlers h)
    {
        ArgumentNullException.ThrowIfNull(h);
        var list = new List<HostMethodDefinition>(StandardNames.Count)
        {
            new("host.apps", "Lists the Host's Apps with mode, role, game, executor, generation, instance, and status.",
                InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), new JsonObject { ["type"] = "array" }, h.Apps),
            new("host.project", "Returns the Project Manifest of the currently opened Project.",
                InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(), h.Project),
        };

        var empty = JsonSchemaValidator.EmptyObjectSchema();
        var open = JsonSchemaValidator.OpenObjectSchema();
        var str = JsonSchemaValidator.StringSchema();
        var nullRes = new JsonObject { ["type"] = "null" };
        var appIdParams = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["appId"] = str }, ["appId"]);
        var executor = JsonSchemaValidator.EnumSchema("auto", "single", "parallel");

        if (h.OpenProject is not null)
        {
            list.Add(new("host.open_project", "Opens the Project at path on the Host.",
                InspectionEffect.Control,
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["path"] = str }, ["path"]),
                open, h.OpenProject));
        }
        if (h.CloseProject is not null)
        {
            list.Add(new("host.close_project", "Closes the currently open Project and disposes its Game Apps.",
                InspectionEffect.Control, empty, nullRes, h.CloseProject));
        }
        if (h.CreateApp is not null)
        {
            var createHandler = h.CreateApp;
            static JsonObject UpTo(double most, string description) => new() { ["type"] = "number", ["minimum"] = 0, ["maximum"] = most, ["default"] = 0, ["description"] = description };
            list.Add(new("host.create_app", "Builds and starts an App, optionally loading scene or cloning sceneFrom (mutually exclusive). With history, one in Play Mode keeps its last Steps for play.show_step. With together, as many Apps more are built and all play one game, each as a player of its own.",
                InspectionEffect.Control,
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["appId"] = str,
                    ["mode"] = JsonSchemaValidator.EnumSchema("edit", "play"),
                    ["scene"] = str,
                    ["sceneFrom"] = str,
                    ["paused"] = JsonSchemaValidator.BoolSchema(),
                    ["history"] = JsonSchemaValidator.BoolSchema().WithDefault(false),
                    ["executor"] = executor,
                    ["together"] = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                    {
                        ["appIds"] = JsonSchemaValidator.ArraySchema(str),
                        ["delay"] = UpTo(1000, "Milliseconds of the way in one direction."),
                        ["jitter"] = UpTo(1000, "Up to how many milliseconds longer it takes."),
                        ["loss"] = UpTo(50, "How many of a hundred packets are lost and sent again."),
                    }, ["appIds"]),
                }, ["appId", "mode"]),
                open,
                p =>
                {
                    if (p.Has("scene") && p.Has("sceneFrom")) throw p.Invalid("sceneFrom", "must be left out when scene is given");
                    return createHandler(p);
                }));
        }
        if (h.DisposeApp is not null)
        {
            list.Add(new("host.dispose_app", "Disposes and removes a hosted App.",
                InspectionEffect.Control, appIdParams, nullRes, h.DisposeApp));
        }
        if (h.RebuildApp is not null)
        {
            list.Add(new("host.rebuild_app", "Rebuilds a hosted App from current source files, on executor when given and on its earlier one when not.",
                InspectionEffect.Control,
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["appId"] = str,
                    ["keepWorld"] = JsonSchemaValidator.BoolSchema().WithDefault(true),
                    ["executor"] = executor,
                }, ["appId"]),
                open, h.RebuildApp));
        }
        if (h.Plugins is not null)
        {
            list.Add(new("host.plugins", "Lists the Optional Plugins of the open Project, in the groups engine and game: whether each is on, its icon, its options and their schema or the Plugin whose code sets them, what it needs, what needs it, what it registers and which files use that. The group always has the Plugins of every App that take options.",
                InspectionEffect.Read, empty, open, h.Plugins));
        }
        if (h.SetPlugins is not null)
        {
            list.Add(new("host.set_plugins", "Replaces the [plugins] of project.icicle, an object of options by Plugin id, and rebuilds the App main with it. When that fails, neither the file nor the App changes. Returns the previous content.",
                InspectionEffect.Control,
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["plugins"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "object" } },
                }, ["plugins"]),
                open, h.SetPlugins));
        }
        if (h.ContinueApp is not null)
        {
            list.Add(new("host.continue_app", "Continues the game of an App that keeps its Steps from the past one it shows: a new App plays it all again up to there, out of sight, and takes the place of the old one, paused. play.history tells how far it is. Showing another Step or letting the App go on cancels it, and the App stays as it is then, or when a Step comes out different.",
                InspectionEffect.Control, appIdParams, open, h.ContinueApp));
        }
        if (h.Window is not null)
        {
            list.Add(new("host.window", "Reads the native window's state, its size in logical pixels, and inputFocus, the App Window its keyboard and pointer go to.",
                InspectionEffect.Read, empty, open, h.Window));
        }
        if (h.WindowControl is not null)
        {
            list.Add(new("host.window_control", "Controls the native window: resize takes width and height in logical pixels, start_resize takes edge.",
                InspectionEffect.Control,
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["action"] = JsonSchemaValidator.EnumSchema("minimize", "maximize", "fullscreen", "restore", "close", "resize", "start_move", "start_resize"),
                    ["width"] = JsonSchemaValidator.IntegerSchema(1),
                    ["height"] = JsonSchemaValidator.IntegerSchema(1),
                    ["edge"] = JsonSchemaValidator.EnumSchema("n", "s", "e", "w", "ne", "nw", "se", "sw"),
                }, ["action"]),
                open, h.WindowControl));
        }
        if (h.SetInputFocus is not null)
        {
            var focusHandler = h.SetInputFocus;
            var number = JsonSchemaValidator.NumberSchema();
            list.Add(new("host.set_input_focus", "Hands the native window's keyboard and pointer to window of appId, with pointer coordinates mapped from rect, where that window shows in the native window in logical pixels. A null appId, given alone, hands them back to the App that presents the native window.",
                InspectionEffect.Control,
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["appId"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                    ["window"] = str,
                    ["rect"] = JsonSchemaValidator.ObjectSchema(
                        new Dictionary<string, JsonObject> { ["x"] = number, ["y"] = number, ["width"] = number, ["height"] = number },
                        ["x", "y", "width", "height"]),
                }, ["appId"]),
                nullRes,
                p =>
                {
                    if (p.Has("appId"))
                    {
                        if (!p.Has("window")) throw p.Invalid("window", "is required with an appId");
                    }
                    else if (p.Names.FirstOrDefault(static name => name != "appId") is { } other)
                    {
                        throw p.Invalid(other, "must be left out when appId is null");
                    }
                    return focusHandler(p);
                }));
        }
        if (h.ImportFiles is not null)
        {
            list.Add(new("host.import_files", "Copies the files at absolute paths into folder, a directory of the Project's assets or code by its path from the Project root.",
                InspectionEffect.Control,
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["paths"] = JsonSchemaValidator.ArraySchema(str),
                    ["folder"] = str,
                }, ["paths", "folder"]),
                open, h.ImportFiles));
        }
        if (h.Reveal is not null)
        {
            list.Add(new("host.reveal", "Reveals a Project or theme path in the OS file manager.",
                InspectionEffect.Control,
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["path"] = str,
                    ["root"] = JsonSchemaValidator.EnumSchema("project", "themes").WithDefault("project"),
                }, ["path"]),
                nullRes, h.Reveal));
        }
        if (h.OpenCode is not null)
        {
            list.Add(new("host.open_code", "Opens a code file in the configured external editor.",
                InspectionEffect.Control,
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["path"] = str }, ["path"]),
                nullRes, h.OpenCode));
        }
        if (h.PickFiles is not null)
        {
            list.Add(new("host.pick_files", "Opens a native file/folder picker dialog.",
                InspectionEffect.Control,
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["folder"] = JsonSchemaValidator.BoolSchema().WithDefault(false),
                    ["multiple"] = JsonSchemaValidator.BoolSchema().WithDefault(false),
                }),
                JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["paths"] = JsonSchemaValidator.ArraySchema(str) }, ["paths"]),
                h.PickFiles));
        }

        return list;
    }

    /// <summary>Serializes the <c>host.apps_changed</c> JSON-RPC 2.0 notification.</summary>
    public static string AppsChangedNotification(IEnumerable<HostAppInfo> apps)
    {
        var arr = new JsonArray();
        foreach (var app in apps) arr.Add((JsonNode?)app.ToJson());
        var notif = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "host.apps_changed",
            ["params"] = new JsonObject { ["apps"] = arr },
        };
        return JsonUtil.ToCompactJson(notif);
    }

    private static bool TargetsHost(string message)
    {
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(message); }
        catch { return false; }

        static bool OneForHost(JsonNode? n) =>
            n is JsonObject obj &&
            JsonSchemaValidator.TryGetString(obj["method"], out var m) &&
            (m == "rpc.discover" || m.StartsWith("host.", StringComparison.Ordinal));

        if (parsed is JsonArray arr) return arr.Any(OneForHost);
        return OneForHost(parsed);
    }

    private class DirectHostRouter(
        IReadOnlyList<HostMethodDefinition> methods,
        Dictionary<string, HostMethodDefinition> byId,
        ProtocolSend? app,
        ProtocolClient? client,
        bool readOnly,
        CancellationToken serverToken) : IInProcessRpcTransport
    {
        private ProtocolSend? _rawRouter;

        public async Task<JsonNode?> CallNodeAsync(string method, JsonNode? parameters = null, CancellationToken cancellationToken = default)
        {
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
                throw IcicleError.InvalidParams("", "must be an object");
            }

            if (serverToken.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                throw new IcicleError(IcicleErrorCodes.Disconnected, "This connection has ended.");

            try
            {
                return await DispatchAsync(method, paramObj, cancellationToken).ConfigureAwait(false);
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

        public async ValueTask<JsonNode?> DispatchAsync(string method, JsonObject parameters, CancellationToken callToken = default)
        {
            if (byId.TryGetValue(method, out var hm))
            {
                return await InspectionServer.RunMethodAsync(
                    hm.Id,
                    hm.Effect,
                    null,
                    hm.ParamsSchema,
                    parameters,
                    readOnly,
                    () => hm.Handler(new JsonFields(parameters, hm.ParamsSchema))).ConfigureAwait(false);
            }

            if (method == "rpc.discover")
            {
                JsonObject doc;
                if (client is not null)
                {
                    doc = await client.CallAsync("rpc.discover", cancellationToken: callToken == default ? serverToken : callToken).ConfigureAwait(false) as JsonObject
                        ?? new JsonObject { ["openrpc"] = "1.3.2", ["info"] = new JsonObject { ["title"] = "icicle", ["version"] = "0.0.0" }, ["methods"] = new JsonArray() };
                }
                else
                {
                    doc = new JsonObject
                    {
                        ["openrpc"] = "1.3.2",
                        ["info"] = new JsonObject { ["title"] = "icicle", ["version"] = "0.0.0" },
                        ["methods"] = new JsonArray(),
                    };
                }

                var combined = new List<(string Name, JsonObject Doc)>();
                if (doc["methods"] is JsonArray existing)
                {
                    foreach (var item in existing)
                    {
                        if (item is JsonObject io && JsonSchemaValidator.TryGetString(io["name"], out var n))
                            combined.Add((n, (JsonObject)io.DeepClone()));
                    }
                }
                foreach (var m in methods)
                {
                    combined.Add((m.Id, InspectionServer.DescribeMethod(m.Id, m.Summary, m.Effect, null, m.ParamsSchema, m.ResultSchema, "icicle.host")));
                }
                combined.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
                var sortedArr = new JsonArray();
                foreach (var (_, md) in combined) sortedArr.Add((JsonNode?)md);
                doc["methods"] = sortedArr;
                return doc;
            }

            if (client is null)
            {
                throw new IcicleError(
                    IcicleErrorCodes.MethodNotFound,
                    $"Method \"{method}\" is not registered.",
                    new JsonObject { ["candidates"] = JsonUtil.StringArray(RegistryRules.Closest(method, byId.Keys)) },
                    hint: "This endpoint has no App: create one with host.create_app, then call it at its appId.");
            }

            return await client.CallAsync(method, parameters, callToken == default ? serverToken : callToken).ConfigureAwait(false);
        }

        public Task<string?> SendRawAsync(string message, CancellationToken ct)
        {
            if (app is not null && !serverToken.IsCancellationRequested && !TargetsHost(message))
                return app(message, ct);
            _rawRouter ??= InspectionServer.WrapJsonRpc((m, p) => DispatchAsync(m, p, serverToken), serverToken);
            return _rawRouter(message, ct);
        }
    }

    private sealed class VersionedHostRouter(
        IReadOnlyList<HostMethodDefinition> methods,
        Dictionary<string, HostMethodDefinition> byId,
        ProtocolSend? app,
        ProtocolClient? client,
        IVersionedRpcTransport versioned,
        bool readOnly,
        CancellationToken serverToken)
        : DirectHostRouter(methods, byId, app, client, readOnly, serverToken), IVersionedRpcTransport
    {
        public long ChangeVersion => versioned.ChangeVersion;
    }

    /// <summary>Creates a direct in-process host router merging <c>host.*</c> and <c>rpc.discover</c> over <paramref name="app"/>.</summary>
    public static IInProcessRpcTransport ServeHostDirect(
        IReadOnlyList<HostMethodDefinition> methods,
        IInProcessRpcTransport? app = null,
        bool readOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(methods);
        var byId = methods.ToDictionary(static m => m.Id, StringComparer.Ordinal);
        var client = app is null ? null : new ProtocolClient(app);
        return app is IVersionedRpcTransport versioned
            ? new VersionedHostRouter(methods, byId, null, client, versioned, readOnly, cancellationToken)
            : new DirectHostRouter(methods, byId, null, client, readOnly, cancellationToken);
    }

    /// <summary>
    /// Routes <c>host.*</c> calls and merges <c>rpc.discover</c> (annotating Host methods with
    /// <c>x-icicle-plugin: "icicle.host"</c>). Pure App messages (including batches) pass through intact.
    /// </summary>
    public static ProtocolSend ServeHost(
        IReadOnlyList<HostMethodDefinition> methods,
        ProtocolSend? app = null,
        bool readOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(methods);
        var byId = methods.ToDictionary(static m => m.Id, StringComparer.Ordinal);
        var client = app is null ? null : new ProtocolClient(app);
        DirectHostRouter router = app?.Target is IVersionedRpcTransport versioned
            ? new VersionedHostRouter(methods, byId, app, client, versioned, readOnly, cancellationToken)
            : new DirectHostRouter(methods, byId, app, client, readOnly, cancellationToken);
        return router.SendRawAsync;
    }
}
