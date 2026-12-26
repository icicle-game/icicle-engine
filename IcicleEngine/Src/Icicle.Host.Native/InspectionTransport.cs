using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.IO;

namespace Icicle.Host.Native;

/// <summary>
/// A served <see cref="NativeAppHost"/> without a window: it owns the host, its App Thread, on which every request
/// starts, and the HTTP server if one runs. Closing it ends them in the order they depend on each other.
/// </summary>
public sealed class InProcessServing : IAsyncDisposable
{
    private readonly NativeAppHost _appHost;
    private readonly HeadlessAppThread _appThread;
    private readonly bool _readOnly;
    private readonly ConcurrentDictionary<string, ProtocolSend> _connected = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _closeGate = new();
    private Task? _closeTask;
    private HttpServing? _http;

    internal InProcessServing(NativeAppHost appHost, HeadlessAppThread appThread, bool readOnly)
    {
        _appHost = appHost;
        _appThread = appThread;
        _readOnly = readOnly;
        Send = Connect("main");
    }

    public NativeAppHost AppHost => _appHost;
    public ProtocolSend Send { get; }
    public string? Url => null;
    public Task Closed => _closed.Task;

    public ProtocolSend Connect(string appId) =>
        _connected.GetOrAdd(appId, id =>
        {
            var raw = _appThread.Serve(_appHost.Connect(id, new AppConnectOptions(ReadOnly: _readOnly)));
            return (message, ct) =>
            {
                if (Volatile.Read(ref _closeTask) is not null)
                {
                    return Task.FromException<string?>(
                        new IcicleError(IcicleErrorCodes.Disconnected, "The served App is closed."));
                }
                return raw(message, ct);
            };
        });

    public Task CloseAsync()
    {
        var existing = Volatile.Read(ref _closeTask);
        if (existing is not null) return existing;
        lock (_closeGate)
        {
            if (_closeTask is not null) return _closeTask;
            var task = CloseCoreAsync();
            Volatile.Write(ref _closeTask, task);
            return task;
        }
    }

    private async Task CloseCoreAsync()
    {
        try
        {
            if (Volatile.Read(ref _http) is { } http)
                await http.CloseAsync().ConfigureAwait(false);
            await _appThread.StopAsync().ConfigureAwait(false);
            await _appHost.CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            _closed.TrySetResult();
        }
    }

    /// <summary>Also serves the Apps over local HTTP, until this serving closes.</summary>
    public async Task<HttpServing> ServeHttpAsync(HttpServeOptions options, CancellationToken cancellationToken = default)
    {
        var http = await InspectionTransport.ServeHttpAsync(_appHost, options, _appThread.Serve, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _http, http);
        return http;
    }

    /// <summary>Serves <c>main</c> over newline-delimited JSON-RPC 2.0 streams until <paramref name="input"/> ends.</summary>
    public Task ServeStdioLinesAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default) =>
        InspectionTransport.ServeStdioLinesAsync(_appHost, input, output, _appThread.Serve, _readOnly, cancellationToken);

    internal void AppsChanged() => Volatile.Read(ref _http)?.AppsChanged();

    public ValueTask DisposeAsync() => new(CloseAsync());
}

public sealed record HttpServeOptions(
    int Port = 15710,
    bool ReadOnly = false);

/// <summary>Local loopback HTTP server (<c>127.0.0.1</c>) exposing <c>GET /__icicle/apps</c> and <c>POST /__icicle/rpc[/&lt;appId&gt;]</c>.</summary>
public sealed class HttpServing : IAsyncDisposable
{
    private readonly NativeAppHost _appHost;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts;
    private readonly Lock _endpointGate = new();
    private readonly Lock _closeGate = new();
    private (string Root, EndpointFileHandle Handle)? _endpoint;
    private List<Task>? _pendingEndpointCloses;
    private bool _endpointClosed;
    private Task? _closeTask;

    internal HttpServing(
        NativeAppHost appHost,
        HttpListener listener,
        string url,
        CancellationTokenSource cts,
        (string Root, EndpointFileHandle Handle)? endpoint,
        Task loopTask)
    {
        _appHost = appHost;
        _listener = listener;
        Url = url;
        _cts = cts;
        _endpoint = endpoint;
        Closed = FinishAfterLoopAsync(loopTask);
    }

    public string Url { get; }
    public Task Closed { get; }

    /// <summary>Updates (or switches/removes) the Project's <c>.icicle/endpoint.json</c> when hosted Apps change.</summary>
    public void AppsChanged()
    {
        var root = _appHost.Project?.Root;
        var ids = _appHost.Apps().Select(static a => a.AppId).ToArray();
        EndpointFileHandle? currentHandle = null;

        lock (_endpointGate)
        {
            if (_endpointClosed)
                return;
            if (!string.Equals(_endpoint?.Root, root, StringComparison.Ordinal))
            {
                var oldHandle = _endpoint?.Handle;
                _endpoint = root is null ? null : (root, EndpointFileHandle.Create(root));
                if (oldHandle is not null)
                {
                    _pendingEndpointCloses ??= [];
                    _pendingEndpointCloses.RemoveAll(static t => t.IsCompletedSuccessfully);
                    _pendingEndpointCloses.Add(oldHandle.CloseAsync());
                }
            }
            currentHandle = _endpoint?.Handle;
        }

        if (currentHandle is not null)
            _ = currentHandle.WriteAsync(Url, ids);
    }

    public Task CloseAsync()
    {
        var existing = Volatile.Read(ref _closeTask);
        if (existing is not null) return existing;
        lock (_closeGate)
        {
            if (_closeTask is not null) return _closeTask;
            var task = CloseCoreAsync();
            Volatile.Write(ref _closeTask, task);
            return task;
        }
    }

    private async Task CloseCoreAsync()
    {
        try { _cts.Cancel(); } catch { /* Already canceled. */ }
        try { _listener.Stop(); } catch { /* Already stopped. */ }
        try { _listener.Close(); } catch { /* Already closed. */ }
        await Closed.ConfigureAwait(false);
        _cts.Dispose();
    }

    private async Task FinishAfterLoopAsync(Task loopTask)
    {
        try { await loopTask.ConfigureAwait(false); }
        catch { /* Shutdown cancellation. */ }

        EndpointFileHandle? handle;
        Task[]? pendingCloses;
        lock (_endpointGate)
        {
            _endpointClosed = true;
            handle = _endpoint?.Handle;
            _endpoint = null;
            pendingCloses = _pendingEndpointCloses is { Count: > 0 } ? [.. _pendingEndpointCloses] : null;
            _pendingEndpointCloses?.Clear();
        }
        if (handle is not null)
        {
            try { await handle.CloseAsync().ConfigureAwait(false); }
            catch { /* Ignore endpoint cleanup failures. */ }
        }
        if (pendingCloses is not null)
        {
            try { await Task.WhenAll(pendingCloses).ConfigureAwait(false); }
            catch { /* Ignore endpoint cleanup failures. */ }
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync());
}

/// <summary>In-process, stdio NDJSON, and local HTTP transports for <see cref="NativeAppHost"/>.</summary>
public static class InspectionTransport
{
    public const int DefaultHttpPort = 15710;

    /// <summary>
    /// Starts a paused <see cref="NativeAppHost"/> and returns direct in-process dispatchers that start every request
    /// on a <see cref="HeadlessAppThread"/>, which also runs the host's frames unless the options name a
    /// <see cref="NativeAppHostOptions.RequestFrame"/>.
    /// </summary>
    /// <param name="beforeFrames">Runs once the Apps have started and before the App Thread runs its first frame.</param>
    public static async Task<InProcessServing> ServeInProcessAsync(
        NativeAppHostOptions options,
        Func<NativeAppHost, Task>? beforeFrames = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var appThread = new HeadlessAppThread();
        InProcessServing? serving = null;
        var host = await NativeAppHost.CreateAsync(
            options with
            {
                Paused = true,
                RequestFrame = options.RequestFrame ?? appThread.RunFrame,
                OnAppsChanged = () =>
                {
                    serving?.AppsChanged();
                    options.OnAppsChanged?.Invoke();
                },
            },
            cancellationToken).ConfigureAwait(false);
        serving = new InProcessServing(host, appThread, options.ReadOnly);
        try
        {
            if (beforeFrames is not null)
                await beforeFrames(host).ConfigureAwait(false);
        }
        catch
        {
            await serving.CloseAsync().ConfigureAwait(false);
            throw;
        }
        appThread.Start();
        return serving;
    }

    /// <summary>
    /// Serves <c>main</c> over newline-delimited JSON-RPC 2.0 streams: processes requests strictly in order
    /// and pushes <c>host.apps_changed</c> and <c>rpc.subscribe</c> notifications to <paramref name="output"/>.
    /// </summary>
    /// <param name="dispatch">
    /// Wraps the send to start every request on the host's App Thread, such as <see cref="HeadlessAppThread.Serve"/>;
    /// only a caller that already runs on that thread passes the send through unchanged.
    /// </param>
    public static async Task ServeStdioLinesAsync(
        NativeAppHost appHost,
        TextReader input,
        TextWriter output,
        Func<ProtocolSend, ProtocolSend> dispatch,
        bool readOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appHost);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(dispatch);

        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var writeLock = new Lock();

        void WriteLine(string line)
        {
            lock (writeLock)
            {
                output.Write(line);
                output.Write('\n');
                output.Flush();
            }
        }

        var connected = appHost.Connect("main", new AppConnectOptions(
            ReadOnly: readOnly,
            Notify: WriteLine,
            CancellationToken: ended.Token));
        var send = dispatch(connected);

        try
        {
            while (!ended.IsCancellationRequested)
            {
                var line = await input.ReadLineAsync(ended.Token).ConfigureAwait(false);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                var response = await send(line, ended.Token).ConfigureAwait(false);
                if (response is not null)
                    WriteLine(response);
            }
        }
        catch (OperationCanceledException) when (ended.IsCancellationRequested)
        {
            // Clean shutdown.
        }
        finally
        {
            ended.Cancel();
        }
    }

    /// <summary>
    /// Binds a local-only <see cref="HttpListener"/> on <c>127.0.0.1</c> reusing <see cref="LocalInspectionHttp"/>,
    /// supporting <c>port = 0</c> for an ephemeral loopback port, and maintaining <c>.icicle/endpoint.json</c>.
    /// </summary>
    /// <param name="dispatch">
    /// Wraps each App's send to start every request on the host's App Thread, such as
    /// <see cref="HeadlessAppThread.Serve"/>; only a caller that already runs on that thread passes the send through
    /// unchanged.
    /// </param>
    public static async Task<HttpServing> ServeHttpAsync(
        NativeAppHost appHost,
        HttpServeOptions options,
        Func<ProtocolSend, ProtocolSend> dispatch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appHost);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(dispatch);
        var (listener, port) = BindLoopbackListener(options.Port);
        var url = $"http://127.0.0.1:{port}/__icicle/rpc";

        var sends = new ConcurrentDictionary<string, ProtocolSend>(StringComparer.Ordinal);
        var handler = new AppHostHttpHandler(appHost, sends, options.ReadOnly, dispatch);
        var cts = new CancellationTokenSource();

        (string Root, EndpointFileHandle Handle)? endpoint = null;
        if (appHost.Project?.Root is { } projectRoot)
        {
            var handle = EndpointFileHandle.Create(projectRoot);
            endpoint = (projectRoot, handle);
            try
            {
                var ids = appHost.Apps().Select(static a => a.AppId).ToArray();
                await handle.WriteAsync(url, ids, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                try { listener.Stop(); listener.Close(); } catch { /* Ignore. */ }
                cts.Dispose();
                await handle.CloseAsync().ConfigureAwait(false);
                throw;
            }
        }

        var loopTask = RunListenerLoopAsync(listener, handler, cts.Token);
        return new HttpServing(appHost, listener, url, cts, endpoint, loopTask);
    }

    private static (HttpListener Listener, int Port) BindLoopbackListener(int requestedPort)
    {
        if (requestedPort != 0)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{requestedPort}/");
            listener.Start();
            return (listener, requestedPort);
        }

        // HttpListener does not accept port 0 across platforms; probe a free loopback port and retry on race.
        Exception? lastError = null;
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var port = PickFreeLoopbackPort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return (listener, port);
            }
            catch (HttpListenerException ex)
            {
                lastError = ex;
                listener.Close();
            }
        }
        throw lastError ?? new InvalidOperationException("Failed to bind a loopback HTTP port.");
    }

    private static int PickFreeLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private static async Task RunListenerLoopAsync(
        HttpListener listener,
        ILocalInspectionHandler handler,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await LocalInspectionHttp.HandleAsync(ctx, handler, next: null, ct).ConfigureAwait(false);
                }
                catch
                {
                    try { ctx.Response.Abort(); } catch { /* Ignore aborted response cleanup. */ }
                }
            }, CancellationToken.None);
        }
    }

    private sealed class AppHostHttpHandler(
        NativeAppHost appHost,
        ConcurrentDictionary<string, ProtocolSend> sends,
        bool readOnly,
        Func<ProtocolSend, ProtocolSend> dispatch) : ILocalInspectionHandler
    {
        public IReadOnlyList<ListedApp> GetApps() =>
            appHost.Apps().Select(static a => new ListedApp(a.AppId, a.Instance, a.Role)).ToArray();

        public async Task<RpcDispatchResult> DispatchRpcAsync(string? appId, string body, CancellationToken ct = default)
        {
            var ids = appHost.Apps().Select(static a => a.AppId).ToArray();
            if (appId is not null && !ids.Contains(appId, StringComparer.Ordinal))
            {
                return RpcDispatchResult.Error(
                    404,
                    IcicleErrorCodes.GetJsonRpcCode(IcicleErrorCodes.UnknownName),
                    IcicleErrorCodes.UnknownName,
                    $"No App \"{appId}\".",
                    ids);
            }

            var targetId = appId ?? "main";
            var send = sends.GetOrAdd(targetId, id =>
            {
                return dispatch(appHost.Connect(id, new AppConnectOptions(ReadOnly: readOnly)));
            });
            var response = await send(body, ct).ConfigureAwait(false);
            return RpcDispatchResult.Ok(response);
        }
    }
}

public sealed record HttpRpcClientOptions(
    string? Project = null,
    bool Pin = false,
    HttpClient? HttpClient = null);

/// <summary>HTTP JSON-RPC 2.0 client supporting <c>auto[/&lt;appId&gt;]</c> endpoint discovery and instance pinning.</summary>
public static class HttpRpcClient
{
    private const string DisconnectHint =
        "Check that the dev server, the Editor or icicle serve --http still serves the App at this url.";

    private const string PinId = "icicle.pin";

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    });

    /// <summary>
    /// Connects to <c>http://.../__icicle/rpc[/&lt;appId&gt;]</c>, <c>auto</c>, or <c>auto/&lt;appId&gt;</c>.
    /// With <see cref="HttpRpcClientOptions.Pin"/> set, pins to the latest non-editor Game App (or last App)
    /// on first call and verifies its <c>instance</c> via a same-batch <c>app.info</c> on every call.
    /// </summary>
    public static ProtocolSend ConnectHttp(string url, HttpRpcClientOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);
        var root = options?.Project ?? Directory.GetCurrentDirectory();
        var pin = options?.Pin ?? false;
        var http = options?.HttpClient ?? SharedClient;

        Task<string> ResolveAsync(CancellationToken ct) =>
            EndpointFileHandle.EndpointUrlAsync(url, root, ct);

        if (!pin)
        {
            return async (message, ct) =>
                await PostRpcAsync(http, await ResolveAsync(ct).ConfigureAwait(false), message, ct).ConfigureAwait(false);
        }

        var pinGate = new Lock();
        Task<(string TargetUrl, string? AppId)>? pinTask = null;
        CancellationTokenSource? pinCts = null;
        var pinWaiters = 0;
        string? pinnedInstance = null;

        async Task<(string TargetUrl, string? AppId)> DiscoverPinAsync(CancellationToken ct)
        {
            var resolved = await ResolveAsync(ct).ConfigureAwait(false);
            if (!resolved.EndsWith("/__icicle/rpc", StringComparison.Ordinal))
                return (resolved, null);

            var listing = $"{resolved[..^3]}apps";
            string text;
            try
            {
                using var resp = await http.GetAsync(listing, ct).ConfigureAwait(false);
                text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Lost(listing, ex);
            }

            JsonArray? list;
            try
            {
                list = JsonNode.Parse(text) as JsonArray;
            }
            catch (Exception ex)
            {
                throw Lost(listing, ex);
            }

            string? chosenGame = null;
            string? chosenAny = null;
            if (list is not null)
            {
                foreach (var item in list)
                {
                    if (item is not JsonObject obj || !JsonSchemaValidator.TryGetString(obj["appId"], out var id))
                        continue;
                    chosenAny = id;
                    var role = JsonSchemaValidator.TryGetString(obj["role"], out var r) ? r : null;
                    if (!string.Equals(role, "editor", StringComparison.Ordinal))
                        chosenGame = id;
                }
            }

            var appId = chosenGame ?? chosenAny;
            if (appId is null)
            {
                throw new IcicleError(
                    IcicleErrorCodes.Disconnected,
                    $"No App is open at {resolved}.",
                    hint: DisconnectHint);
            }

            return ($"{resolved}/{appId}", appId);
        }

        return async (message, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            Task<(string TargetUrl, string? AppId)> discover;
            lock (pinGate)
            {
                if (pinTask is null)
                {
                    pinCts = new CancellationTokenSource();
                    pinTask = DiscoverPinAsync(pinCts.Token);
                    pinWaiters = 0;
                }
                discover = pinTask;
                pinWaiters++;
            }

            (string targetUrl, string? appId) target;
            try
            {
                target = await discover.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                CancellationTokenSource? toCancel = null;
                CancellationTokenSource? toDispose = null;
                lock (pinGate)
                {
                    if (ReferenceEquals(pinTask, discover))
                    {
                        pinWaiters--;
                        if (discover.IsFaulted || discover.IsCanceled || (!discover.IsCompleted && pinWaiters == 0))
                        {
                            pinTask = null;
                            toCancel = pinCts;
                            pinCts = null;
                            pinWaiters = 0;
                        }
                        else if (discover.IsCompletedSuccessfully && pinCts is not null)
                        {
                            toDispose = pinCts;
                            pinCts = null;
                        }
                    }
                }
                if (toCancel is not null)
                {
                    try { toCancel.Cancel(); } catch { /* Already canceled. */ }
                    _ = discover.ContinueWith(
                        static (t, s) =>
                        {
                            _ = t.Exception;
                            ((CancellationTokenSource)s!).Dispose();
                        },
                        toCancel,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                toDispose?.Dispose();
            }

            if (target.appId is null)
                return await PostRpcAsync(http, target.targetUrl, message, ct).ConfigureAwait(false);

            const string pinCheck = "{\"jsonrpc\":\"2.0\",\"id\":\"icicle.pin\",\"method\":\"app.info\",\"params\":{}}";
            var raw = await PostRpcAsync(http, target.targetUrl, $"[{message},{pinCheck}]", ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(raw))
                throw new IcicleError(IcicleErrorCodes.Disconnected, $"Lost the App \"{target.appId}\" at {target.targetUrl}.", hint: DisconnectHint);

            var parsed = JsonNode.Parse(raw);
            if (parsed is not JsonArray arr)
            {
                if (parsed is JsonObject errWrap &&
                    errWrap["error"] is JsonObject errObj &&
                    errObj["data"] is JsonObject dataObj &&
                    JsonSchemaValidator.TryGetString(dataObj["kind"], out var kind) &&
                    string.Equals(kind, IcicleErrorCodes.UnknownName, StringComparison.Ordinal))
                {
                    var errMsg = JsonSchemaValidator.TryGetString(errObj["message"], out var em) ? em : string.Empty;
                    throw new IcicleError(
                        IcicleErrorCodes.Disconnected,
                        $"The App \"{target.appId}\" this client is pinned to is gone: {errMsg}",
                        hint: "Reconnect to follow the latest App, or name one in the url.");
                }
                return raw;
            }

            JsonObject? pinReply = null;
            JsonNode? userReply = null;
            foreach (var item in arr)
            {
                if (item is JsonObject obj &&
                    JsonSchemaValidator.TryGetString(obj["id"], out var rid) &&
                    string.Equals(rid, PinId, StringComparison.Ordinal))
                {
                    pinReply = obj;
                }
                else if (userReply is null)
                {
                    userReply = item;
                }
            }

            var currentInstance = pinReply?["result"] is JsonObject resObj &&
                JsonSchemaValidator.TryGetString(resObj["instance"], out var inst)
                ? inst
                : null;

            lock (pinGate)
            {
                pinnedInstance ??= currentInstance;
                if (currentInstance is null || !string.Equals(currentInstance, pinnedInstance, StringComparison.Ordinal))
                {
                    throw new IcicleError(
                        IcicleErrorCodes.Disconnected,
                        $"The App \"{target.appId}\" this client is pinned to was rebuilt or opened again.",
                        hint: "Reconnect to follow the latest App, or name one in the url.");
                }
            }

            return userReply is null ? null : JsonUtil.ToCompactJson(userReply);
        };
    }

    private static async Task<string?> PostRpcAsync(HttpClient http, string targetUrl, string message, CancellationToken ct)
    {
        HttpResponseMessage response;
        string text;
        try
        {
            using var content = new StringContent(message, Encoding.UTF8, "application/json");
            response = await http.PostAsync(targetUrl, content, ct).ConfigureAwait(false);
            using (response)
            {
                text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NoContent && text.Length == 0)
                    return null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Lost(targetUrl, ex);
        }

        if (LooksLikeJsonRpc(text))
            return text;

        var preview = text.Length > 200 ? text[..200] : text;
        throw new IcicleError(
            IcicleErrorCodes.Disconnected,
            $"No App answers at {targetUrl}: {(int)response.StatusCode} {preview}",
            hint: DisconnectHint);
    }

    private static bool LooksLikeJsonRpc(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Array ||
                (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("jsonrpc", out _));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static IcicleError Lost(string url, Exception ex) =>
        new(
            IcicleErrorCodes.Disconnected,
            $"Lost the App at {url}: {ex.InnerException?.Message ?? ex.Message}",
            hint: DisconnectHint,
            innerException: ex);
}
