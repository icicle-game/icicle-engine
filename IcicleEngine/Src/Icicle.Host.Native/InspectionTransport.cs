using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.IO;

namespace Icicle.Host.Native;

public interface IServing : IAsyncDisposable
{
    string? Url { get; }
    Task Closed { get; }
    Task CloseAsync();
}

/// <summary>Direct in-process JSON-RPC handle over a paused <see cref="NativeAppHost"/>.</summary>
public sealed class InProcessServing : IServing
{
    private readonly NativeAppHost _appHost;
    private readonly bool _readOnly;
    private readonly ConcurrentDictionary<string, ProtocolSend> _connected = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _closeGate = new();
    private Task? _closeTask;

    internal InProcessServing(NativeAppHost appHost, bool readOnly)
    {
        _appHost = appHost;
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
            var raw = _appHost.Connect(id, new AppConnectOptions(ReadOnly: _readOnly));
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
            await _appHost.CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            _closed.TrySetResult();
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync());
}

public sealed record HttpServeOptions(
    int Port = 15710,
    bool ReadOnly = false,
    string? AuthToken = null,
    int MaxConcurrentRequests = InspectionTransport.DefaultMaxConcurrentRequests,
    TimeSpan? RequestReadTimeout = null);

/// <summary>Local loopback HTTP server (<c>127.0.0.1</c>) exposing <c>GET /__icicle/apps</c> and <c>POST /__icicle/rpc[/&lt;appId&gt;]</c>.</summary>
public sealed class HttpServing : IServing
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
        string authToken,
        CancellationTokenSource cts,
        (string Root, EndpointFileHandle Handle)? endpoint,
        Task loopTask)
    {
        _appHost = appHost;
        _listener = listener;
        Url = url;
        AuthToken = authToken;
        _cts = cts;
        _endpoint = endpoint;
        Closed = FinishAfterLoopAsync(loopTask);
    }

    public string Url { get; }
    public string AuthToken { get; }
    string? IServing.Url => Url;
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
            _ = currentHandle.WriteAsync(Url, ids, token: AuthToken);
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
    public const int DefaultMaxConcurrentRequests = 64;
    public static readonly TimeSpan DefaultRequestReadTimeout = TimeSpan.FromSeconds(30);

    private static readonly byte[] TooManyRequestsBody = "{\"error\":\"Too many concurrent requests.\"}"u8.ToArray();

    /// <summary>Starts a paused <see cref="NativeAppHost"/> and returns direct in-process dispatchers.</summary>
    public static async Task<InProcessServing> ServeInProcessAsync(
        NativeAppHostOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var host = await NativeAppHost.CreateAsync(options with { Paused = true }, cancellationToken).ConfigureAwait(false);
        return new InProcessServing(host, options.ReadOnly);
    }

    /// <summary>
    /// Serves <c>main</c> over newline-delimited JSON-RPC 2.0 streams: processes requests strictly in order
    /// and pushes <c>host.apps_changed</c> and <c>rpc.subscribe</c> notifications to <paramref name="output"/>.
    /// </summary>
    public static async Task ServeStdioLinesAsync(
        NativeAppHost appHost,
        TextReader input,
        TextWriter output,
        bool readOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appHost);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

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

        var send = appHost.Connect("main", new AppConnectOptions(
            ReadOnly: readOnly,
            Notify: WriteLine,
            CancellationToken: ended.Token));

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
    public static async Task<HttpServing> ServeHttpAsync(
        NativeAppHost appHost,
        HttpServeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appHost);
        var opts = options ?? new HttpServeOptions();
        if (opts.AuthToken is not null && string.IsNullOrWhiteSpace(opts.AuthToken))
            throw new ArgumentException("AuthToken cannot be empty or whitespace.", nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(opts.MaxConcurrentRequests);
        var readTimeout = opts.RequestReadTimeout ?? DefaultRequestReadTimeout;
        if (readTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "RequestReadTimeout must be positive.");

        var authToken = opts.AuthToken ?? EndpointFileHandle.GenerateAuthToken();
        var (listener, port) = BindLoopbackListener(opts.Port);
        var url = $"http://127.0.0.1:{port}/__icicle/rpc";

        var sends = new ConcurrentDictionary<string, ProtocolSend>(StringComparer.Ordinal);
        var handler = new AppHostHttpHandler(appHost, sends, opts.ReadOnly);
        var cts = new CancellationTokenSource();

        (string Root, EndpointFileHandle Handle)? endpoint = null;
        if (appHost.Project?.Root is { } projectRoot)
        {
            var handle = EndpointFileHandle.Create(projectRoot);
            endpoint = (projectRoot, handle);
            try
            {
                var ids = appHost.Apps().Select(static a => a.AppId).ToArray();
                await handle.WriteAsync(url, ids, cancellationToken, token: authToken).ConfigureAwait(false);
            }
            catch
            {
                try { listener.Stop(); listener.Close(); } catch { /* Ignore. */ }
                cts.Dispose();
                await handle.CloseAsync().ConfigureAwait(false);
                throw;
            }
        }

        var loopTask = RunListenerLoopAsync(listener, handler, authToken, opts.MaxConcurrentRequests, readTimeout, cts.Token);
        return new HttpServing(appHost, listener, url, authToken, cts, endpoint, loopTask);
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
        string authToken,
        int maxConcurrentRequests,
        TimeSpan readTimeout,
        CancellationToken ct)
    {
        var gate = new SemaphoreSlim(maxConcurrentRequests, maxConcurrentRequests);
        var active = new ConcurrentDictionary<Task, byte>();
        try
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

                if (!gate.Wait(0))
                {
                    RejectTooManyRequests(ctx);
                    continue;
                }

                var worker = Task.Run(async () =>
                {
                    try
                    {
                        using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        ioCts.CancelAfter(readTimeout);
                        using var abortReg = ioCts.Token.Register(static s =>
                        {
                            try { ((HttpListenerContext)s!).Response.Abort(); } catch { /* Best-effort abort on timeout/shutdown. */ }
                        }, ctx);
                        var scoped = new ScopedIoTimeoutHandler(handler, ioCts, readTimeout, ct);
                        await LocalInspectionHttp.HandleAsync(ctx, scoped, next: null, ioCts.Token, authToken: authToken)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        try { ctx.Response.Abort(); } catch { /* Ignore aborted response cleanup. */ }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, CancellationToken.None);
                active[worker] = 0;
                _ = worker.ContinueWith(
                    static (t, s) => ((ConcurrentDictionary<Task, byte>)s!).TryRemove(t, out _),
                    active,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        finally
        {
            if (!active.IsEmpty)
            {
                try { await Task.WhenAll(active.Keys).ConfigureAwait(false); }
                catch { /* Worker exceptions are handled inside Task.Run. */ }
            }
            gate.Dispose();
        }
    }

    private static void RejectTooManyRequests(HttpListenerContext ctx)
    {
        try
        {
            ctx.Response.StatusCode = 503;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = TooManyRequestsBody.Length;
            ctx.Response.Close(TooManyRequestsBody, willBlock: false);
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { /* Ignore aborted response cleanup. */ }
        }
    }

    private sealed class ScopedIoTimeoutHandler(
        ILocalInspectionHandler inner,
        CancellationTokenSource ioCts,
        TimeSpan ioTimeout,
        CancellationToken serverCt) : ILocalInspectionHandler
    {
        public IReadOnlyList<ListedApp> GetApps() => inner.GetApps();

        public async Task<RpcDispatchResult> DispatchRpcAsync(string? appId, string body, CancellationToken ct = default)
        {
            // Pause the I/O read timeout during RPC execution so long-running calls are not aborted prematurely.
            ioCts.CancelAfter(Timeout.InfiniteTimeSpan);
            ioCts.Token.ThrowIfCancellationRequested();
            try
            {
                return await inner.DispatchRpcAsync(appId, body, serverCt).ConfigureAwait(false);
            }
            finally
            {
                if (!ioCts.IsCancellationRequested)
                    ioCts.CancelAfter(ioTimeout);
            }
        }
    }

    private sealed class AppHostHttpHandler(
        NativeAppHost appHost,
        ConcurrentDictionary<string, ProtocolSend> sends,
        bool readOnly) : ILocalInspectionHandler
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
            var send = sends.GetOrAdd(targetId, id => appHost.Connect(id, new AppConnectOptions(ReadOnly: readOnly)));
            var response = await send(body, ct).ConfigureAwait(false);
            return RpcDispatchResult.Ok(response);
        }
    }
}

public sealed record HttpRpcClientOptions(
    string? Project = null,
    bool Pin = false,
    HttpClient? HttpClient = null,
    string? AuthToken = null);

/// <summary>HTTP JSON-RPC 2.0 client supporting <c>auto[/&lt;appId&gt;]</c> endpoint discovery and instance pinning.</summary>
public static class HttpRpcClient
{
    public const int DefaultMaxResponseBodyBytes = LocalInspectionHttp.DefaultMaxRequestBodyBytes;

    private const string DisconnectHint =
        "Check that the dev server, the Editor or icicle serve --http still serves the App at this url.";

    private const string PinId = "icicle.pin";

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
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
        var explicitToken = !string.IsNullOrEmpty(options?.AuthToken)
            ? options.AuthToken
            : Environment.GetEnvironmentVariable("ICICLE_RPC_TOKEN");

        async Task<ResolvedEndpoint> ResolveAsync(CancellationToken ct)
        {
            if (!string.IsNullOrEmpty(explicitToken) &&
                !string.Equals(url, "auto", StringComparison.Ordinal) &&
                !url.StartsWith("auto/", StringComparison.Ordinal))
            {
                return new ResolvedEndpoint(url, explicitToken);
            }

            var resolved = await EndpointFileHandle.ResolveEndpointAsync(url, root, ct).ConfigureAwait(false);
            return !string.IsNullOrEmpty(explicitToken) ? resolved with { Token = explicitToken } : resolved;
        }

        if (!pin)
        {
            return async (message, ct) =>
            {
                var endpoint = await ResolveAsync(ct).ConfigureAwait(false);
                return await PostRpcAsync(http, endpoint.Url, message, endpoint.Token, ct).ConfigureAwait(false);
            };
        }

        var pinGate = new Lock();
        Task<(string TargetUrl, string? AppId, string? Token)>? pinTask = null;
        CancellationTokenSource? pinCts = null;
        var pinWaiters = 0;
        string? pinnedInstance = null;

        async Task<(string TargetUrl, string? AppId, string? Token)> DiscoverPinAsync(CancellationToken ct)
        {
            var resolved = await ResolveAsync(ct).ConfigureAwait(false);
            if (!resolved.Url.EndsWith("/__icicle/rpc", StringComparison.Ordinal))
                return (resolved.Url, null, resolved.Token);

            var listing = $"{resolved.Url[..^3]}apps";
            string text;
            HttpStatusCode statusCode;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, listing);
                if (!string.IsNullOrEmpty(resolved.Token))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", resolved.Token);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                statusCode = resp.StatusCode;
                text = await ReadBoundedUtf8Async(resp.Content, DefaultMaxResponseBodyBytes, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Lost(listing, ex);
            }

            if ((int)statusCode < 200 || (int)statusCode >= 300)
            {
                throw new IcicleError(
                    IcicleErrorCodes.Disconnected,
                    $"Failed to list Apps at {listing}: HTTP {(int)statusCode}.",
                    hint: DisconnectHint);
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
                    if (item is not JsonObject obj || !JsonNodeRead.TryGetString(obj["appId"], out var id))
                        continue;
                    if (!LocalInspectionHttp.IsValidAppId(id))
                    {
                        throw new IcicleError(
                            IcicleErrorCodes.Disconnected,
                            $"Invalid App id \"{id}\" reported by {listing}.",
                            hint: DisconnectHint);
                    }
                    chosenAny = id;
                    var role = JsonNodeRead.TryGetString(obj["role"], out var r) ? r : null;
                    if (!string.Equals(role, "editor", StringComparison.Ordinal))
                        chosenGame = id;
                }
            }

            var appId = chosenGame ?? chosenAny;
            if (appId is null)
            {
                throw new IcicleError(
                    IcicleErrorCodes.Disconnected,
                    $"No App is open at {resolved.Url}.",
                    hint: DisconnectHint);
            }

            return ($"{resolved.Url}/{appId}", appId, resolved.Token);
        }

        return async (message, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            Task<(string TargetUrl, string? AppId, string? Token)> discover;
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

            (string targetUrl, string? appId, string? token) target;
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
                return await PostRpcAsync(http, target.targetUrl, message, target.token, ct).ConfigureAwait(false);

            const string pinCheck = "{\"jsonrpc\":\"2.0\",\"id\":\"icicle.pin\",\"method\":\"app.info\",\"params\":{}}";
            var raw = await PostRpcAsync(http, target.targetUrl, $"[{message},{pinCheck}]", target.token, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(raw))
                throw new IcicleError(IcicleErrorCodes.Disconnected, $"Lost the App \"{target.appId}\" at {target.targetUrl}.", hint: DisconnectHint);

            var parsed = JsonNode.Parse(raw);
            if (parsed is not JsonArray arr)
            {
                if (parsed is JsonObject errWrap &&
                    errWrap["error"] is JsonObject errObj &&
                    errObj["data"] is JsonObject dataObj &&
                    JsonNodeRead.TryGetString(dataObj["kind"], out var kind) &&
                    string.Equals(kind, IcicleErrorCodes.UnknownName, StringComparison.Ordinal))
                {
                    var errMsg = JsonNodeRead.TryGetString(errObj["message"], out var em) ? em : string.Empty;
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
                    JsonNodeRead.TryGetString(obj["id"], out var rid) &&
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
                JsonNodeRead.TryGetString(resObj["instance"], out var inst)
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

    private static async Task<string?> PostRpcAsync(
        HttpClient http,
        string targetUrl,
        string message,
        string? authToken,
        CancellationToken ct)
    {
        HttpStatusCode statusCode;
        string text;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, targetUrl)
            {
                Content = new StringContent(message, Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(authToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
            using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            statusCode = response.StatusCode;
            text = await ReadBoundedUtf8Async(response.Content, DefaultMaxResponseBodyBytes, ct).ConfigureAwait(false);
            if (statusCode == HttpStatusCode.NoContent && text.Length == 0)
                return null;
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
            $"No App answers at {targetUrl}: {(int)statusCode} {preview}",
            hint: DisconnectHint);
    }

    private static async Task<string> ReadBoundedUtf8Async(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException($"Response body exceeds maximum size of {maxBytes} bytes.");

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var chunkSize = Math.Min(8192, maxBytes + 1);
        var chunk = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            using var ms = new MemoryStream();
            long total = 0;
            while (true)
            {
                var n = await stream.ReadAsync(chunk.AsMemory(0, chunkSize), ct).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
                if (total > maxBytes)
                    throw new InvalidDataException($"Response body exceeds maximum size of {maxBytes} bytes.");
                ms.Write(chunk, 0, n);
            }
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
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
