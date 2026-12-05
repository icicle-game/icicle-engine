using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Icicle.Core;
using Icicle.IO;

namespace Icicle.Cli;

/// <summary>Configuration for <see cref="PreviewServer"/>.</summary>
public sealed record PreviewServerOptions(
    string Dir,
    string Host = "127.0.0.1",
    int Port = 4173);

/// <summary>
/// Built-in static HTTP file server for published Web bundles with mandatory cross-origin isolation
/// headers (<c>COOP: same-origin</c>, <c>COEP: require-corp</c>, <c>CORP: same-origin</c>),
/// pre-compressed <c>.br</c>/<c>.gz</c> serving, and strict <see cref="RootFs"/> path containment.
/// </summary>
public sealed class PreviewServer : IAsyncDisposable
{
    private static readonly FrozenDictionary<string, string> MimeTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".mjs"] = "application/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".wasm"] = "application/wasm",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".svg"] = "image/svg+xml",
        [".webp"] = "image/webp",
        [".ico"] = "image/x-icon",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".mp3"] = "audio/mpeg",
        [".glb"] = "model/gltf-binary",
        [".gltf"] = "model/gltf+json",
        [".bin"] = "application/octet-stream",
        [".icpak"] = "application/octet-stream",
        [".dat"] = "application/octet-stream",
        [".dll"] = "application/octet-stream",
        [".pdb"] = "application/octet-stream",
        [".blat"] = "application/octet-stream",
        [".toml"] = "text/plain; charset=utf-8",
        [".icicle"] = "text/plain; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".woff2"] = "font/woff2",
        [".br"] = "application/octet-stream",
        [".gz"] = "application/gzip",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts;
    private Task? _closeTask;

    private PreviewServer(HttpListener listener, string url, int port, CancellationTokenSource cts, Task loopTask)
    {
        _listener = listener;
        Url = url;
        Port = port;
        _cts = cts;
        Closed = FinishAsync(loopTask);
    }

    public string Url { get; }
    public int Port { get; }
    public Task Closed { get; }

    public static string MimeTypeForPath(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return MimeTypes.TryGetValue(ext, out var mime) ? mime : "application/octet-stream";
    }

    /// <summary>Returns whether <paramref name="requestHost"/> is allowed when listening on <paramref name="bindHost"/>.</summary>
    public static bool IsHostAllowed(string bindHost, string? requestHost) =>
        !LocalInspectionHttp.IsLocalHost(FormatPrefixHost(bindHost)) ||
        LocalInspectionHttp.IsLocalHost(requestHost);

    /// <summary>Starts listening and serving static files from <see cref="PreviewServerOptions.Dir"/>.</summary>
    public static Task<PreviewServer> StartAsync(PreviewServerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var root = Path.GetFullPath(options.Dir);
        if (!Directory.Exists(root))
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Preview directory not found: \"{root}\".");
        }

        if (options.Port is < 0 or > 65535)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"--port must be between 0 and 65535, not \"{options.Port}\".");
        }

        var host = string.IsNullOrWhiteSpace(options.Host) ? "127.0.0.1" : options.Host.Trim();
        var requireLocalHost = LocalInspectionHttp.IsLocalHost(FormatPrefixHost(host));
        var rootFs = new RootFs(root, new RootFsOptions(Label: "Preview"));
        var (listener, boundPort) = BindListener(host, options.Port);
        var formattedHost = host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[')
            ? $"[{host}]"
            : host;
        var url = $"http://{formattedHost}:{boundPort}/";
        var cts = new CancellationTokenSource();
        var loop = RunLoopAsync(listener, rootFs, requireLocalHost, cts.Token);
        return Task.FromResult(new PreviewServer(listener, url, boundPort, cts, loop));
    }

    public Task CloseAsync()
    {
        var existing = Volatile.Read(ref _closeTask);
        if (existing is not null) return existing;
        var task = CloseCoreAsync();
        var won = Interlocked.CompareExchange(ref _closeTask, task, null);
        return won ?? task;
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private async Task CloseCoreAsync()
    {
        try { _cts.Cancel(); } catch { /* Already canceled. */ }
        try { _listener.Stop(); } catch { /* Already stopped. */ }
        try { _listener.Close(); } catch { /* Already closed. */ }
        await Closed.ConfigureAwait(false);
        _cts.Dispose();
    }

    private static async Task FinishAsync(Task loopTask)
    {
        try { await loopTask.ConfigureAwait(false); }
        catch { /* Shutdown cancellation. */ }
    }

    private static (HttpListener Listener, int Port) BindListener(string host, int requestedPort)
    {
        var prefixHost = host is "0.0.0.0" or "::" or "[::]" ? "+" : host;
        if (requestedPort != 0)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://{FormatPrefixHost(prefixHost)}:{requestedPort}/");
            listener.Start();
            return (listener, requestedPort);
        }

        var bindAddr = ResolveBindAddress(host);
        Exception? lastError = null;
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var port = PickFreePort(bindAddr);
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://{FormatPrefixHost(prefixHost)}:{port}/");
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
        throw lastError ?? new InvalidOperationException($"Failed to bind preview HTTP server on {host}.");
    }

    private static string FormatPrefixHost(string host) =>
        host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[')
            ? $"[{host}]"
            : host;

    private static IPAddress ResolveBindAddress(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return IPAddress.Loopback;
        var trimmed = host.Trim('[', ']');
        return IPAddress.TryParse(trimmed, out var ip) ? ip : IPAddress.Loopback;
    }

    private static int PickFreePort(IPAddress address)
    {
        using var tcp = new TcpListener(address, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private static async Task RunLoopAsync(HttpListener listener, RootFs rootFs, bool requireLocalHost, CancellationToken ct)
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
                    await HandleRequestAsync(ctx, rootFs, requireLocalHost, ct).ConfigureAwait(false);
                }
                catch
                {
                    try { ctx.Response.Abort(); } catch { /* Ignore aborted response cleanup. */ }
                }
            }, CancellationToken.None);
        }
    }

    private static async Task HandleRequestAsync(HttpListenerContext ctx, RootFs rootFs, bool requireLocalHost, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
        res.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        res.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        res.Headers["X-Content-Type-Options"] = "nosniff";
        res.Headers["Referrer-Policy"] = "no-referrer";

        var isHead = string.Equals(req.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase);
        if (requireLocalHost && !LocalInspectionHttp.IsLocalHost(req.Headers["Host"]))
        {
            await WriteTextAsync(res, 403, "Forbidden", isHead, ct).ConfigureAwait(false);
            return;
        }
        if (!isHead && !string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            await WriteTextAsync(res, 405, "Method Not Allowed", isHead: false, ct).ConfigureAwait(false);
            return;
        }

        var rawUrl = req.RawUrl ?? "/";
        var qIdx = rawUrl.IndexOfAny(['?', '#']);
        var rawPath = qIdx >= 0 ? rawUrl[..qIdx] : rawUrl;
        if (rawPath.Length == 0) rawPath = "/";

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(rawPath);
        }
        catch (UriFormatException)
        {
            await WriteTextAsync(res, 400, "Bad Request", isHead, ct).ConfigureAwait(false);
            return;
        }

        if (decoded.Contains('\0', StringComparison.Ordinal) || decoded.Contains('\\', StringComparison.Ordinal))
        {
            await WriteTextAsync(res, 403, "Forbidden", isHead, ct).ConfigureAwait(false);
            return;
        }

        var segments = decoded.Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length > 0 && seg[0] == '.')
            {
                await WriteTextAsync(res, 403, "Forbidden", isHead, ct).ConfigureAwait(false);
                return;
            }
        }

        var rel = decoded == "/" ? "index.html" : decoded.TrimStart('/');
        if (rel.Length == 0)
            rel = "index.html";
        else if (rel.EndsWith('/'))
            rel += "index.html";

        string target;
        try
        {
            target = rootFs.Inside(rel);
        }
        catch (Exception)
        {
            await WriteTextAsync(res, 403, "Forbidden", isHead, ct).ConfigureAwait(false);
            return;
        }

        if (Directory.Exists(target))
        {
            rel = $"{rel.TrimEnd('/')}/index.html";
            try
            {
                target = rootFs.Inside(rel);
            }
            catch (Exception)
            {
                await WriteTextAsync(res, 403, "Forbidden", isHead, ct).ConfigureAwait(false);
                return;
            }
        }

        var (servePath, contentType, contentEncoding, addVary) = ResolveRepresentation(rootFs, rel, target, req.Headers["Accept-Encoding"]);
        if (servePath is null || !File.Exists(servePath))
        {
            await WriteTextAsync(res, 404, "Not Found", isHead, ct).ConfigureAwait(false);
            return;
        }

        const int StreamBufferSize = 65536;
        try
        {
            await using var stream = new FileStream(
                servePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                StreamBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = stream.Length;
            res.StatusCode = 200;
            res.ContentType = contentType;
            if (contentEncoding is not null)
                res.Headers["Content-Encoding"] = contentEncoding;
            if (addVary)
                res.Headers["Vary"] = "Accept-Encoding";
            res.ContentLength64 = length;
            if (!isHead && length > 0)
                await stream.CopyToAsync(res.OutputStream, StreamBufferSize, ct).ConfigureAwait(false);
            res.Close();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteTextAsync(res, 500, "Internal Server Error", isHead, ct).ConfigureAwait(false);
        }
    }

    private static (string? Path, string ContentType, string? Encoding, bool Vary) ResolveRepresentation(
        RootFs rootFs,
        string rel,
        string target,
        string? acceptEncoding)
    {
        if (rel.EndsWith(".br", StringComparison.OrdinalIgnoreCase) && File.Exists(target))
        {
            var inner = rel[..^3];
            var mime = Path.HasExtension(inner) ? MimeTypeForPath(inner) : "application/octet-stream";
            return (target, mime, "br", false);
        }
        if (rel.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) && File.Exists(target))
        {
            var inner = rel[..^3];
            var mime = Path.HasExtension(inner) ? MimeTypeForPath(inner) : "application/octet-stream";
            return (target, mime, "gzip", false);
        }

        var baseMime = MimeTypeForPath(target);
        if (!string.IsNullOrEmpty(acceptEncoding))
        {
            if (AcceptsEncoding(acceptEncoding, "br") && TryInsideFile(rootFs, rel + ".br", out var brPath))
                return (brPath, baseMime, "br", true);
            if (AcceptsEncoding(acceptEncoding, "gzip") && TryInsideFile(rootFs, rel + ".gz", out var gzPath))
                return (gzPath, baseMime, "gzip", true);
        }

        return File.Exists(target) ? (target, baseMime, null, false) : (null, baseMime, null, false);
    }

    private static bool TryInsideFile(RootFs rootFs, string rel, out string fullPath)
    {
        try
        {
            var p = rootFs.Inside(rel);
            if (File.Exists(p))
            {
                fullPath = p;
                return true;
            }
        }
        catch
        {
            // Ignore escaping or invalid sibling paths.
        }
        fullPath = string.Empty;
        return false;
    }

    private static bool AcceptsEncoding(string header, string token)
    {
        foreach (var raw in header.Split(','))
        {
            var part = raw.Trim();
            var semi = part.IndexOf(';', StringComparison.Ordinal);
            var name = (semi >= 0 ? part[..semi] : part).Trim();
            if (!string.Equals(name, token, StringComparison.OrdinalIgnoreCase))
                continue;
            if (semi >= 0)
            {
                var param = part[(semi + 1)..].Trim();
                if (string.Equals(param, "q=0", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(param, "q=0.0", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }
        return false;
    }

    private static async Task WriteTextAsync(
        HttpListenerResponse res,
        int statusCode,
        string body,
        bool isHead,
        CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        res.StatusCode = statusCode;
        res.ContentType = "text/plain; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        if (!isHead && bytes.Length > 0)
            await res.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
        res.Close();
    }
}
