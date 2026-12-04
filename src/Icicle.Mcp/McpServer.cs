using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Native;

namespace Icicle.Mcp;

/// <summary>App launch options forwarded to in-process Apps and <c>icicle_run</c>.</summary>
public sealed record McpAppInputs
{
    public AppMode? Mode { get; init; }
    public IReadOnlyList<string>? Without { get; init; }
    public IReadOnlyDictionary<string, JsonObject>? Configure { get; init; }
    public string? ScenePath { get; init; }
    public string? AssetsDir { get; init; }
    public uint? Seed { get; init; }
    public ExecutorMode? ExecutorMode { get; init; }
    public string? CustomExecutor { get; init; }
    public int? Threads { get; init; }
    public GpuAdapterPreference? GpuAdapter { get; init; }
    public IPlugin? GamePlugin { get; init; }
    public IGpu? Gpu { get; init; }

    internal AppLaunchInputs ToLaunchInputs(string? gamePath) =>
        // shortcut: AppLaunchInputs does not yet expose Without, Configure, or Workers; forward once added.
        new()
        {
            GamePath = gamePath,
            GamePlugin = GamePlugin,
            ScenePath = ScenePath,
            AssetsDir = AssetsDir,
            Mode = Mode ?? AppMode.Play,
            ExecutorMode = ExecutorMode ?? (CustomExecutor is null && Threads is > 1 ? Core.ExecutorMode.Parallel : Core.ExecutorMode.Single),
            Seed = Seed ?? 0,
            GpuAdapter = GpuAdapter ?? GpuAdapterPreference.Software,
            Gpu = Gpu,
        };
}

/// <summary>Options for constructing an <see cref="McpServer"/> over an existing <see cref="ProtocolClient"/>.</summary>
public sealed record McpServerOptions
{
    /// <summary>Project directory or Game source path for <c>icicle_run</c>; omit to leave out <c>icicle_run</c>.</summary>
    public string? Project { get; init; }

    /// <summary>Base directory for resolving screenshot, thumbnail, and Run Script paths; defaults to current directory.</summary>
    public string? Root { get; init; }

    /// <summary>Rejects write and control methods in <c>icicle_call</c> and <c>icicle_run</c>.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>App build options forwarded to <c>icicle_run</c>.</summary>
    public McpAppInputs? App { get; init; }

    /// <summary>Resolves a <see cref="ProtocolClient"/> for another App id on the same Host (e.g. <c>editor</c>, <c>play</c>).</summary>
    public Func<string, ProtocolClient>? ConnectApp { get; init; }
}

/// <summary>Options for starting an MCP stdio session via <see cref="McpServer.ServeAsync"/>.</summary>
public sealed record McpOptions
{
    /// <summary>Project directory or Game source path. With <see cref="Url"/>, resolves links and enables <c>icicle_run</c>.</summary>
    public string? Project { get; init; }

    /// <summary>Running App HTTP endpoint, <c>auto</c>, or <c>auto/&lt;appId&gt;</c> (read from <c>.icicle/endpoint.json</c>).</summary>
    public string? Url { get; init; }

    /// <summary>Rejects write and control methods and pins unaddressed HTTP endpoints to the first Game App instance.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Per-RPC wait timeout before failing with <c>icicle.timeout</c>.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>App launch inputs applied to the started App and to <c>icicle_run</c>.</summary>
    public McpAppInputs? App { get; init; }

    /// <summary>Input stream for NDJSON requests; defaults to <see cref="Console.In"/>.</summary>
    public TextReader? Input { get; init; }

    /// <summary>Output stream for NDJSON responses; defaults to <see cref="Console.Out"/>.</summary>
    public TextWriter? Output { get; init; }

    /// <summary>Optional <see cref="HttpClient"/> used when connecting over HTTP.</summary>
    public HttpClient? HttpClient { get; init; }
}

/// <summary>Active MCP server session handle tracking stream shutdown and in-process App disposal.</summary>
public sealed class McpHandle : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly InProcessServing? _serving;
    private readonly Task _loopTask;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _closeTask;

    internal McpHandle(CancellationTokenSource cts, InProcessServing? serving, Func<CancellationToken, Task> runLoop)
    {
        _cts = cts;
        _serving = serving;
        _loopTask = RunAndCleanupAsync(runLoop);
    }

    /// <summary>Completes once the stdio loop ends and any in-process App has been disposed.</summary>
    public Task Closed => _closed.Task;

    /// <summary>Cancels the stdio loop and disposes any in-process App.</summary>
    public Task CloseAsync()
    {
        var existing = Volatile.Read(ref _closeTask);
        if (existing is not null) return existing;
        var task = CloseCoreAsync();
        var won = Interlocked.CompareExchange(ref _closeTask, task, null);
        return won ?? task;
    }

    private async Task CloseCoreAsync()
    {
        try { await _cts.CancelAsync().ConfigureAwait(false); } catch { /* Already canceled or disposed. */ }
        await _loopTask.ConfigureAwait(false);
    }

    private async Task RunAndCleanupAsync(Func<CancellationToken, Task> runLoop)
    {
        try
        {
            await runLoop(_cts.Token).ConfigureAwait(false);
        }
        finally
        {
            if (_serving is not null)
            {
                try { await _serving.CloseAsync().ConfigureAwait(false); }
                catch { /* Best-effort cleanup during shutdown. */ }
            }
            _cts.Dispose();
            _closed.TrySetResult();
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync());
}

/// <summary>
/// Zero-dependency, reflection-free Model Context Protocol JSON-RPC 2.0 server exposing
/// the Inspection Protocol meta-tools over newline-delimited stdio streams.
/// </summary>
public sealed partial class McpServer
{
    public const string ServerName = "icicle-engine";
    public const string ServerVersion = "1.2.0";
    public const string LatestProtocolVersion = "2025-03-26";
    public const string LegacyProtocolVersion = "2024-11-05";

    private sealed record ToolEntry(
        string Name,
        string Description,
        bool ReadOnlyHint,
        bool DestructiveHint,
        JsonObject InputSchema,
        Func<JsonObject, CancellationToken, Task<JsonObject>> Handler);

    private readonly ProtocolClient _rawClient;
    private readonly McpServerOptions _options;
    private readonly string _root;
    private readonly ConcurrentDictionary<string, ProtocolClient> _appClients = new(StringComparer.Ordinal);
    private readonly List<ToolEntry> _tools = new(6);
    private readonly Dictionary<string, ToolEntry> _toolsByName = new(6, StringComparer.Ordinal);

    public McpServer(ProtocolClient client, McpServerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        _rawClient = client;
        _options = options ?? new McpServerOptions();
        _root = _options.Root ?? Directory.GetCurrentDirectory();
        RegisterTools();
    }

    /// <summary>
    /// Starts the Project's App (paused) or connects to a running HTTP endpoint and serves MCP over stdio streams.
    /// </summary>
    public static async Task<McpHandle> ServeAsync(McpOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opened = options.Project is not null
            ? await GameLoader.OpenProjectAsync(options.Project, baked: false, cancellationToken).ConfigureAwait(false)
            : null;
        var root = opened?.Root ?? Directory.GetCurrentDirectory();
        var app = options.App ?? new McpAppInputs();

        InProcessServing? serving = null;
        ProtocolClient client;
        Func<string, ProtocolClient> connectApp;

        if (options.Url is not null)
        {
            var url = options.Url;
            var httpOpts = new HttpRpcClientOptions(Project: root, Pin: options.ReadOnly, HttpClient: options.HttpClient);
            client = new ProtocolClient(HttpRpcClient.ConnectHttp(url, httpOpts), options.Timeout);
            connectApp = appId => new ProtocolClient(
                HttpRpcClient.ConnectHttp(AppEndpointUrl(url, appId), httpOpts),
                options.Timeout);
        }
        else if (options.Project is not null || app.GamePlugin is not null)
        {
            serving = await InspectionTransport.ServeInProcessAsync(
                new NativeAppHostOptions
                {
                    Launch = app.ToLaunchInputs(options.Project),
                    ReadOnly = options.ReadOnly,
                },
                cancellationToken).ConfigureAwait(false);
            var inProcess = serving;
            client = new ProtocolClient(inProcess.Send, options.Timeout);
            connectApp = appId => new ProtocolClient(inProcess.Connect(appId), options.Timeout);
        }
        else
        {
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "Name the Project, or a running App's url.");
        }

        var server = new McpServer(client, new McpServerOptions
        {
            Project = options.Project,
            Root = root,
            ReadOnly = options.ReadOnly,
            App = app,
            ConnectApp = connectApp,
        });

        var input = options.Input ?? Console.In;
        var output = options.Output ?? Console.Out;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        return new McpHandle(cts, serving, ct => server.RunStdioAsync(input, output, ct));
    }

    /// <summary>Processes a single JSON-RPC 2.0 message line and returns the compact JSON response, or <see langword="null"/> for notifications.</summary>
    public async Task<string?> HandleMessageAsync(string rawMessage, CancellationToken cancellationToken = default)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(rawMessage);
        }
        catch (JsonException)
        {
            return JsonUtil.ToCompactJson(ErrorEnvelope(null, -32700, "Parse error"));
        }

        if (parsed is not JsonObject req)
            return JsonUtil.ToCompactJson(ErrorEnvelope(null, -32600, "Invalid Request"));

        var hasId = req.TryGetPropertyValue("id", out var idNode);
        if (!TryGetString(req["jsonrpc"], out var version) ||
            !string.Equals(version, "2.0", StringComparison.Ordinal) ||
            !TryGetString(req["method"], out var method) ||
            method.Length == 0)
        {
            return hasId
                ? JsonUtil.ToCompactJson(ErrorEnvelope(idNode, -32600, "Invalid Request"))
                : null;
        }

        if (!hasId)
            return null;

        req.TryGetPropertyValue("params", out var paramsNode);
        JsonObject response = method switch
        {
            "initialize" => ResultEnvelope(idNode, HandleInitialize(paramsNode)),
            "ping" => ResultEnvelope(idNode, new JsonObject()),
            "tools/list" => ResultEnvelope(idNode, HandleToolsList()),
            "tools/call" => await HandleToolsCallAsync(idNode, paramsNode, cancellationToken).ConfigureAwait(false),
            _ => ErrorEnvelope(idNode, -32601, $"Method not found: {method}"),
        };
        return JsonUtil.ToCompactJson(response);
    }

    /// <summary>Reads NDJSON messages sequentially from <paramref name="input"/> and writes responses to <paramref name="output"/> until EOF or cancellation.</summary>
    public async Task RunStdioAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        var writeGate = new Lock();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                var response = await HandleMessageAsync(line, cancellationToken).ConfigureAwait(false);
                if (response is null)
                    continue;
                lock (writeGate)
                {
                    output.Write(response);
                    output.Write('\n');
                    output.Flush();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Clean shutdown.
        }
    }

    private static JsonObject HandleInitialize(JsonNode? paramsNode)
    {
        var negotiated = LatestProtocolVersion;
        if (paramsNode is JsonObject obj &&
            TryGetString(obj["protocolVersion"], out var requested) &&
            (string.Equals(requested, LatestProtocolVersion, StringComparison.Ordinal) ||
             string.Equals(requested, LegacyProtocolVersion, StringComparison.Ordinal)))
        {
            negotiated = requested;
        }

        return new JsonObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject(),
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = ServerName,
                ["version"] = ServerVersion,
            },
        };
    }

    private JsonObject HandleToolsList()
    {
        var arr = new JsonArray();
        foreach (var tool in _tools)
        {
            arr.Add((JsonNode?)new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.DeepClone(),
                ["annotations"] = new JsonObject
                {
                    ["readOnlyHint"] = tool.ReadOnlyHint,
                    ["destructiveHint"] = tool.DestructiveHint,
                },
            });
        }
        return new JsonObject { ["tools"] = arr };
    }

    private async Task<JsonObject> HandleToolsCallAsync(JsonNode? idNode, JsonNode? paramsNode, CancellationToken ct)
    {
        if (paramsNode is not JsonObject callObj || !TryGetString(callObj["name"], out var toolName))
            return ErrorEnvelope(idNode, -32602, "Invalid params: \"name\" must be a string.");

        if (!_toolsByName.TryGetValue(toolName, out var tool))
            return ErrorEnvelope(idNode, -32602, $"Unknown tool: {toolName}");

        JsonObject arguments;
        if (!callObj.TryGetPropertyValue("arguments", out var argsNode) || argsNode is null)
        {
            arguments = new JsonObject();
        }
        else if (argsNode is JsonObject ao)
        {
            arguments = ao;
        }
        else
        {
            return ErrorEnvelope(idNode, -32602, "Invalid params: \"arguments\" must be an object.");
        }

        var result = await GuardedAsync(async () =>
        {
            var mismatch = JsonSchemaValidator.Validate(arguments, tool.InputSchema);
            if (mismatch is not null)
                throw IcicleError.InvalidParams(mismatch.Path, mismatch.Message);
            return await tool.Handler(arguments, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

        return ResultEnvelope(idNode, result);
    }

    private void RegisterTool(
        string name,
        string description,
        InspectionEffect effect,
        JsonObject inputSchema,
        Func<JsonObject, CancellationToken, Task<JsonObject>> handler)
    {
        var entry = new ToolEntry(
            name,
            description,
            ReadOnlyHint: effect == InspectionEffect.Read,
            DestructiveHint: effect == InspectionEffect.Write,
            inputSchema,
            handler);
        _tools.Add(entry);
        _toolsByName[name] = entry;
    }

    private void RegisterTools()
    {
        var readOnly = _options.ReadOnly;
        var writeOrRead = readOnly ? InspectionEffect.Read : InspectionEffect.Write;

        RegisterTool(
            "icicle_apps",
            "Lists every running App on the connected Host (e.g. main, play, editor) with its appId, mode, role, status, and instance id.",
            InspectionEffect.Read,
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject(),
            },
            async (_, ct) => TextJsonResult(await CallClientAsync(null, "host.apps", new JsonObject(), ct).ConfigureAwait(false)));

        RegisterTool(
            "icicle_discover",
            "Lists the running App's Inspection Methods, each with its summary, its effect (read, write or control) and the params that make a read method's call a write. Name one method to get its params and result JSON Schemas. Pass appId to target another App on the Host (e.g. editor, play).",
            InspectionEffect.Read,
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["method"] = new JsonObject { ["type"] = "string", ["description"] = "A method name, like world.query." },
                    ["appId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional target App id from icicle_apps." },
                },
            },
            HandleDiscoverAsync);

        RegisterTool(
            "icicle_call",
            $"Calls one Inspection Method on the running App and returns its result. Writes take effect at once; the App is paused until app.step or app.resume. Pass appId to target another App on the Host (e.g. editor, play).{(readOnly ? " Read-only: write and control methods are rejected." : string.Empty)}",
            writeOrRead,
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["method"] = new JsonObject { ["type"] = "string", ["description"] = "A method name from icicle_discover." },
                    ["params"] = new JsonObject { ["type"] = "object", ["description"] = "The method's params, by name." },
                    ["appId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional target App id from icicle_apps." },
                },
                ["required"] = JsonUtil.StringArray(["method"]),
            },
            async (args, ct) =>
            {
                var method = args["method"]!.GetValue<string>();
                var parameters = args["params"] as JsonObject;
                var appId = OptionalString(args["appId"]);
                return TextJsonResult(await CallClientAsync(appId, method, parameters, ct).ConfigureAwait(false));
            });

        RegisterTool(
            "icicle_screenshot",
            "Screenshots the last frame, of a Step or a Redraw, with render.screenshot: returns a preview at most 256 pixels a side, a link to the full PNG file in .icicle/out/, and its pixel statistics.",
            InspectionEffect.Read,
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Names the file .icicle/out/<name>.png; frame-<frame> by default." },
                    ["view"] = new JsonObject { ["type"] = "string", ["description"] = "A View id from render.view_info; the whole window by default." },
                    ["window"] = new JsonObject { ["type"] = "string", ["description"] = "A Window id from render.view_info; main by default." },
                    ["messages"] = new JsonObject { ["type"] = "boolean", ["description"] = "Whether to include on-screen debug messages; true by default." },
                    ["appId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional target App id from icicle_apps." },
                },
                ["additionalProperties"] = false,
            },
            (args, ct) => CallImageToolAsync("render.screenshot", args, ct));

        RegisterTool(
            "icicle_thumbnail",
            "Draws a ready Asset's Thumbnail with render.thumbnail: returns it as an image, an optional link to its PNG file, and its generation and pixel hash. Request the Asset with asset.load and step until asset.info says it is ready first.",
            InspectionEffect.Read,
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["ref"] = new JsonObject { ["type"] = "string", ["description"] = "<Asset Kind>:<Asset Id or Asset Path>, like icicle.texture:assets/a.png." },
                    ["size"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["minimum"] = 1,
                        ["maximum"] = 256,
                        ["description"] = "The longest side in pixels; 128 by default.",
                    },
                    ["file"] = new JsonObject
                    {
                        ["const"] = false,
                        ["description"] = "Pass false to skip writing a PNG file to disk and return preview only.",
                    },
                    ["appId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional target App id from icicle_apps." },
                },
                ["required"] = JsonUtil.StringArray(["ref"]),
                ["additionalProperties"] = false,
            },
            (args, ct) => CallImageToolAsync("render.thumbnail", args, ct));

        if (_options.Project is null)
            return;

        RegisterTool(
            "icicle_run",
            "A Headless run of the Project in a fresh App, apart from the running one: runs the Run Script's calls at their frames and returns the Run Result, with the World Hash, failed expects and errors.",
            writeOrRead,
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["script"] = new JsonObject
                    {
                        ["type"] = JsonUtil.StringArray(["object", "string"]),
                        ["description"] = "The Run Script, {\"format\":\"icicle.run@1\",\"steps\":[{\"frame\",\"call\",\"params\"?,\"expect\"?}]}, or its .run file relative to the Project.",
                    },
                    ["frames"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["minimum"] = 0,
                        ["description"] = "The script's last frame by default.",
                    },
                    ["seed"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                    ["dt"] = new JsonObject
                    {
                        ["type"] = "number",
                        ["exclusiveMinimum"] = 0,
                        ["description"] = "Seconds per Step; 1/60 by default.",
                    },
                    ["scene"] = new JsonObject { ["type"] = "string", ["description"] = "Scene Asset Path relative to the Project root." },
                    ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = JsonUtil.StringArray(["edit", "play"]) },
                },
                ["required"] = JsonUtil.StringArray(["script"]),
            },
            HandleRunAsync);
    }

    private ProtocolClient RawClientFor(string? appId)
    {
        if (appId is null)
            return _rawClient;
        if (_options.ConnectApp is null)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot route to appId \"{appId}\": this MCP server is bound to a single endpoint.");
        }
        return _appClients.GetOrAdd(appId, _options.ConnectApp);
    }

    private async Task<JsonNode?> CallClientAsync(string? appId, string method, JsonObject? parameters, CancellationToken ct)
    {
        var raw = RawClientFor(appId);
        if (_options.ReadOnly && !string.Equals(method, "rpc.discover", StringComparison.Ordinal))
            await RequireReadAsync(raw, method, parameters, ct).ConfigureAwait(false);
        return await raw.CallAsync(method, parameters, ct).ConfigureAwait(false);
    }

    private static async Task RequireReadAsync(
        ProtocolClient client,
        string method,
        JsonObject? parameters,
        CancellationToken ct)
    {
        var doc = await client.CallAsync("rpc.discover", null, ct).ConfigureAwait(false) as JsonObject;
        if (doc?["methods"] is not JsonArray methods)
            return;

        foreach (var item in methods)
        {
            if (item is not JsonObject m ||
                !TryGetString(m["name"], out var name) ||
                !string.Equals(name, method, StringComparison.Ordinal))
            {
                continue;
            }

            if (!TryParseEffect(m["x-icicle-effect"], out var declared))
                return;

            List<string>? writeParams = null;
            if (m["x-icicle-write-params"] is JsonArray wpArr && wpArr.Count > 0)
            {
                writeParams = new List<string>(wpArr.Count);
                foreach (var wp in wpArr)
                {
                    if (TryGetString(wp, out var s))
                        writeParams.Add(s);
                }
            }

            var effect = InspectionEffectExtensions.CallEffect(declared, writeParams, parameters);
            if (effect == InspectionEffect.Read)
                return;

            throw new IcicleError(
                IcicleErrorCodes.Forbidden,
                $"The server is read-only, and this call of {method} is a {effect.ToWireName()}.");
        }
        // Unknown methods pass through so the App's error reports close matches.
    }

    private async Task<JsonObject> HandleRunAsync(JsonObject args, CancellationToken ct)
    {
        var scriptNode = args["script"];
        RunScript script;
        if (TryGetString(scriptNode, out var scriptPath))
        {
            var fullPath = Path.GetFullPath(scriptPath, _root);
            string text;
            try
            {
                text = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IcicleError(
                    IcicleErrorCodes.InvalidInput,
                    $"Cannot read the Run Script \"{scriptPath}\": {ex.Message}",
                    innerException: ex);
            }
            script = RunScriptCodec.Read(text);
        }
        else if (scriptNode is JsonObject scriptObj)
        {
            script = RunScriptCodec.FromJson(scriptObj);
        }
        else
        {
            throw IcicleError.InvalidParams("script", "must be an object or string");
        }

        int? frames = null;
        if (args.TryGetPropertyValue("frames", out var framesNode) && framesNode is not null)
        {
            if (!TryGetInt64(framesNode, out var f) || f < 0 || f > int.MaxValue)
                throw IcicleError.InvalidParams("frames", "must be a non-negative 32-bit integer");
            frames = (int)f;
        }

        var app = _options.App ?? new McpAppInputs();
        var seed = app.Seed ?? 0u;
        if (args.TryGetPropertyValue("seed", out var seedNode) && seedNode is not null)
        {
            if (!TryGetInt64(seedNode, out var s) || s < 0 || s > uint.MaxValue)
                throw IcicleError.InvalidParams("seed", "must be a non-negative 32-bit unsigned integer");
            seed = (uint)s;
        }

        var dt = 1.0 / 60.0;
        if (args.TryGetPropertyValue("dt", out var dtNode) && dtNode is not null)
        {
            if (!TryGetDouble(dtNode, out var d) || !(d > 0 && double.IsFinite(d)))
                throw IcicleError.InvalidParams("dt", "must be a positive finite number");
            dt = d;
        }

        var scene = OptionalString(args["scene"]) ?? app.ScenePath;

        // shortcut: RunOptions does not yet expose Mode, Without, Configure, or Workers; forward once added.
        var runOptions = new RunOptions
        {
            GamePath = _options.Project,
            GamePlugin = app.GamePlugin,
            ScenePath = scene,
            AssetsDir = app.AssetsDir,
            Root = _root,
            Script = script,
            Frames = frames,
            Seed = seed,
            Dt = dt,
            ReadOnly = _options.ReadOnly,
            ExecutorMode = app.ExecutorMode ?? (app.CustomExecutor is null && app.Threads is > 1 ? ExecutorMode.Parallel : ExecutorMode.Single),
            GpuAdapter = app.GpuAdapter ?? GpuAdapterPreference.Software,
            Gpu = app.Gpu,
        };

        var result = await HeadlessRunner.RunHeadlessAsync(runOptions, ct).ConfigureAwait(false);
        if (_options.ReadOnly)
        {
            var forbidden = result.Errors.FirstOrDefault(static e =>
                string.Equals(e.Kind, IcicleErrorCodes.Forbidden, StringComparison.Ordinal));
            if (forbidden is not null)
            {
                throw new IcicleError(
                    IcicleErrorCodes.Forbidden,
                    forbidden.Message,
                    hint: forbidden.Hint,
                    path: forbidden.Path,
                    candidates: forbidden.Candidates);
            }
        }

        var json = RunResultToJson(result);
        var toolResult = TextJsonResult(json);
        toolResult["structuredContent"] = json;
        return toolResult;
    }

    private static JsonObject RunResultToJson(RunResult r)
    {
        var shotsArr = new JsonArray();
        foreach (var s in r.Shots)
        {
            var so = (JsonObject)s.RawResult.DeepClone();
            so["name"] = s.Name;
            so["path"] = s.Path;
            if (s.Golden is not null)
                so["golden"] = s.Golden.ToJson();
            shotsArr.Add((JsonNode?)so);
        }

        var expectsArr = new JsonArray();
        foreach (var e in r.Expects)
        {
            var eo = new JsonObject
            {
                ["index"] = e.Index,
                ["ok"] = e.Ok,
            };
            if (e.Diff is { Count: > 0 })
            {
                var diffArr = new JsonArray();
                foreach (var d in e.Diff)
                {
                    var dObj = new JsonObject
                    {
                        ["path"] = d.Path,
                        ["expected"] = d.Expected?.DeepClone(),
                    };
                    if (d.HasActual)
                        dObj["actual"] = d.Actual?.DeepClone();
                    diffArr.Add((JsonNode?)dObj);
                }
                eo["diff"] = diffArr;
            }
            expectsArr.Add((JsonNode?)eo);
        }

        var errorsArr = new JsonArray();
        foreach (var err in r.Errors)
            errorsArr.Add((JsonNode?)RunErrorToJson(err));

        var obj = new JsonObject
        {
            ["ok"] = r.Ok,
            ["exitCode"] = r.ExitCode,
            ["game"] = r.Game,
            ["seed"] = r.Seed,
            ["dt"] = r.Dt,
            ["frames"] = r.Frames,
            ["worldHash"] = r.WorldHash,
            ["uncovered"] = JsonUtil.StringArray(r.Uncovered),
            ["shots"] = shotsArr,
            ["expects"] = expectsArr,
            ["errors"] = errorsArr,
            ["logCounts"] = new JsonObject
            {
                ["debug"] = r.LogCounts.Debug,
                ["info"] = r.LogCounts.Info,
                ["warn"] = r.LogCounts.Warn,
                ["error"] = r.LogCounts.Error,
            },
            ["perf"] = r.Perf?.DeepClone(),
        };
        if (r.Executor is not null) obj["executor"] = r.Executor;
        if (r.Threads.HasValue) obj["threads"] = r.Threads.Value;
        if (r.Hashes is not null)
        {
            var hashArr = new JsonArray();
            foreach (var h in r.Hashes)
                hashArr.Add((JsonNode?)new JsonObject { ["frame"] = h.Frame, ["hash"] = h.Hash });
            obj["hashes"] = hashArr;
        }
        return obj;
    }

    private async Task<JsonObject> HandleDiscoverAsync(JsonObject args, CancellationToken ct)
    {
        var method = OptionalString(args["method"]);
        var appId = OptionalString(args["appId"]);
        var doc = await CallClientAsync(appId, "rpc.discover", null, ct).ConfigureAwait(false) as JsonObject;
        var methods = doc?["methods"] as JsonArray ?? [];

        if (method is null)
        {
            var summaries = new JsonArray();
            foreach (var item in methods)
            {
                if (item is not JsonObject m)
                    continue;
                var summary = new JsonObject
                {
                    ["name"] = m["name"]?.DeepClone(),
                    ["summary"] = m["summary"]?.DeepClone(),
                    ["effect"] = m["x-icicle-effect"]?.DeepClone(),
                };
                if (m["x-icicle-write-params"] is JsonNode wp)
                    summary["writeParams"] = wp.DeepClone();
                summaries.Add((JsonNode?)summary);
            }
            return TextJsonResult(summaries);
        }

        foreach (var item in methods)
        {
            if (item is JsonObject m && TryGetString(m["name"], out var name) && string.Equals(name, method, StringComparison.Ordinal))
                return TextJsonResult(m.DeepClone());
        }

        throw new IcicleError(
            IcicleErrorCodes.MethodNotFound,
            $"Method \"{method}\" is not registered.",
            hint: "Call icicle_discover without method to list every method.");
    }

    private async Task<JsonObject> CallImageToolAsync(string rpcMethod, JsonObject args, CancellationToken ct)
    {
        var appId = OptionalString(args["appId"]);
        var callParams = new JsonObject();
        foreach (var (key, value) in args)
        {
            if (string.Equals(key, "appId", StringComparison.Ordinal))
                continue;
            callParams[key] = value?.DeepClone();
        }
        callParams["inline"] = "preview";

        var result = await CallClientAsync(appId, rpcMethod, callParams, ct).ConfigureAwait(false);
        return FormatImageResult(result);
    }

    private JsonObject FormatImageResult(JsonNode? result)
    {
        if (result is not JsonObject obj)
            throw new IcicleError(IcicleErrorCodes.MethodFailed, "Image method returned a non-object result.");

        var written = (JsonObject)obj.DeepClone();
        var preview = written["preview"] as JsonObject;
        written.Remove("preview");
        if (preview is null || !TryGetString(preview["base64"], out var base64))
            throw new IcicleError(IcicleErrorCodes.MethodFailed, "Image result is missing preview.base64.");

        var content = new JsonArray
        {
            (JsonNode?)new JsonObject
            {
                ["type"] = "image",
                ["mimeType"] = "image/png",
                ["data"] = base64,
            },
        };

        if (TryGetString(written["path"], out var relPath))
        {
            var fullPath = Path.GetFullPath(relPath, _root);
            content.Add((JsonNode?)new JsonObject
            {
                ["type"] = "resource_link",
                ["uri"] = new Uri(fullPath).AbsoluteUri,
                ["name"] = Path.GetFileName(fullPath),
                ["mimeType"] = "image/png",
            });
        }

        content.Add((JsonNode?)new JsonObject
        {
            ["type"] = "text",
            ["text"] = JsonUtil.ToCompactJson(written),
        });

        return new JsonObject
        {
            ["content"] = content,
            ["structuredContent"] = written,
        };
    }

    private static string? OptionalString(JsonNode? node) =>
        TryGetString(node, out var s) ? s : null;

    [GeneratedRegex(@"/__icicle/rpc(?:/[^/]+)?$")]
    private static partial Regex RpcEndpointSuffixRegex();

    /// <summary>Targets <paramref name="appId"/> on the same HTTP endpoint or <c>auto</c> Endpoint File as <paramref name="url"/>.</summary>
    public static string AppEndpointUrl(string url, string appId)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);
        ArgumentException.ThrowIfNullOrEmpty(appId);
        if (string.Equals(url, "auto", StringComparison.Ordinal) || url.StartsWith("auto/", StringComparison.Ordinal))
            return $"auto/{appId}";
        var replaced = RpcEndpointSuffixRegex().Replace(url, $"/__icicle/rpc/{appId}");
        return string.Equals(replaced, url, StringComparison.Ordinal)
            ? $"{url.TrimEnd('/')}/{appId}"
            : replaced;
    }

    private static async Task<JsonObject> GuardedAsync(Func<Task<JsonObject>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var errResult = TextJsonResult(RunErrorToJson(HeadlessRunner.ToRunError(ex)));
            errResult["isError"] = true;
            return errResult;
        }
    }

    private static JsonObject TextJsonResult(JsonNode? value) =>
        new()
        {
            ["content"] = new JsonArray
            {
                (JsonNode?)new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = JsonUtil.ToCompactJson(value),
                },
            },
        };

    private static JsonObject RunErrorToJson(RunError err)
    {
        var obj = new JsonObject
        {
            ["code"] = err.Code,
            ["kind"] = err.Kind,
            ["message"] = err.Message,
        };
        if (err.Hint is not null) obj["hint"] = err.Hint;
        if (err.Path is not null) obj["path"] = err.Path;
        if (err.Candidates is not null) obj["candidates"] = JsonUtil.StringArray(err.Candidates);
        return obj;
    }

    private static JsonObject ResultEnvelope(JsonNode? idNode, JsonNode? result) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["result"] = result,
        };

    private static JsonObject ErrorEnvelope(JsonNode? idNode, int code, string message) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };

    private static bool TryGetString(JsonNode? node, out string result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) { result = s; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.String)
            {
                result = el.GetString()!;
                return true;
            }
        }
        result = string.Empty;
        return false;
    }

    private static bool TryParseEffect(JsonNode? node, out InspectionEffect effect)
    {
        if (TryGetString(node, out var wire))
        {
            switch (wire)
            {
                case "read": effect = InspectionEffect.Read; return true;
                case "write": effect = InspectionEffect.Write; return true;
                case "control": effect = InspectionEffect.Control; return true;
            }
        }
        effect = default;
        return false;
    }

    private static bool TryGetInt64(JsonNode? node, out long result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) { result = l; return true; }
            if (v.TryGetValue<int>(out var i)) { result = i; return true; }
            if (v.TryGetValue<uint>(out var u)) { result = u; return true; }
            if (v.TryGetValue<ulong>(out var ul) && ul <= long.MaxValue) { result = (long)ul; return true; }
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Truncate(d) == d && d >= long.MinValue && d <= long.MaxValue)
            {
                result = (long)d;
                return true;
            }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
            {
                if (el.TryGetInt64(out var elL)) { result = elL; return true; }
                if (el.TryGetDouble(out var ed) && double.IsFinite(ed) && Math.Truncate(ed) == ed && ed >= long.MinValue && ed <= long.MaxValue)
                {
                    result = (long)ed;
                    return true;
                }
            }
        }
        result = 0;
        return false;
    }

    private static bool TryGetDouble(JsonNode? node, out double result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) { result = d; return true; }
            if (v.TryGetValue<float>(out var f)) { result = f; return true; }
            if (v.TryGetValue<long>(out var l)) { result = l; return true; }
            if (v.TryGetValue<int>(out var i)) { result = i; return true; }
            if (v.TryGetValue<uint>(out var u)) { result = u; return true; }
            if (v.TryGetValue<decimal>(out var m)) { result = (double)m; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var ed))
            {
                result = ed;
                return true;
            }
        }
        result = 0;
        return false;
    }
}
