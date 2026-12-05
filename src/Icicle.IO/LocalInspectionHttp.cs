using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Icicle.IO;

/// <summary>An open App reported by <c>GET /__icicle/apps</c>.</summary>
public sealed record ListedApp(string AppId, string Instance, string? Role = null);

/// <summary>Outcome of dispatching one JSON-RPC message over the local inspection HTTP endpoint.</summary>
public sealed record RpcDispatchResult
{
    private RpcDispatchResult(
        bool isError,
        string? response,
        int status,
        int code,
        string? errorKind,
        string? message,
        IReadOnlyList<string> candidates)
    {
        IsError = isError;
        Response = response;
        Status = status;
        Code = code;
        ErrorKind = errorKind;
        Message = message;
        Candidates = candidates;
    }

    public bool IsError { get; }
    public string? Response { get; }
    public int Status { get; }
    public int Code { get; }
    public string? ErrorKind { get; }
    public string? Message { get; }
    public IReadOnlyList<string> Candidates { get; }

    public static RpcDispatchResult Ok(string? response) =>
        new(false, response, response is null ? 204 : 200, 0, null, null, []);

    public static RpcDispatchResult Error(
        int status,
        int code,
        string errorKind,
        string message,
        IReadOnlyList<string>? candidates = null) =>
        new(true, null, status, code, errorKind, message, candidates ?? []);
}

/// <summary>Application callback interface invoked by <see cref="LocalInspectionHttp"/>.</summary>
public interface ILocalInspectionHandler
{
    IReadOnlyList<ListedApp> GetApps();
    Task<RpcDispatchResult> DispatchRpcAsync(string? appId, string body, CancellationToken cancellationToken = default);
}

/// <summary>Transport-agnostic HTTP request passed to <see cref="LocalInspectionHttp"/>.</summary>
public sealed record LocalHttpRequest(
    string Method,
    string Url,
    string? Host,
    string? Origin,
    Stream Body);

/// <summary>Transport-agnostic HTTP response produced by <see cref="LocalInspectionHttp"/>.</summary>
public sealed record LocalHttpResponse(
    int StatusCode,
    string? ContentType,
    string? Body,
    bool Handled = true);

/// <summary>
/// Local-only HTTP router for <c>GET /__icicle/apps</c> and <c>POST /__icicle/rpc[/&lt;appId&gt;]</c>:
/// enforces local <c>Host</c> and optional <c>Origin</c> headers, decodes UTF-8 bodies across
/// arbitrary stream chunk boundaries, and produces reflection-free JSON / JSON-RPC 2.0 responses.
/// </summary>
public static partial class LocalInspectionHttp
{
    public const int DefaultMaxRequestBodyBytes = 16 * 1024 * 1024;

    private const string JsonContentType = "application/json";
    private const string AppsPath = "/__icicle/apps";
    private const string LocalhostSuffix = ".localhost";

    private static readonly Uri LocalBaseUri = new("http://localhost");
    private static readonly char[] ForbiddenHostChars = ['/', '\\', '?', '#', '@', ' ', '\t', '\r', '\n'];
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex(@"^/__icicle/rpc(?:/([^/]+))?$")]
    private static partial Regex RpcRouteRegex();

    /// <summary>
    /// Whether an HTTP <c>Host</c> header value names this machine (<c>localhost</c>,
    /// <c>127.0.0.1</c>, <c>[::1]</c>, or <c>*.localhost</c>).
    /// </summary>
    public static bool IsLocalHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.IndexOfAny(ForbiddenHostChars) >= 0)
            return false;
        if (!Uri.TryCreate($"http://{host}", UriKind.Absolute, out var uri))
            return false;
        return string.IsNullOrEmpty(uri.UserInfo) &&
            string.Equals(uri.PathAndQuery, "/", StringComparison.Ordinal) &&
            IsLocalHostname(uri.Host);
    }

    /// <summary>Whether an HTTP <c>Origin</c> URL targets a local hostname.</summary>
    public static bool IsLocalOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
            return false;
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            !string.IsNullOrEmpty(uri.Host) &&
            IsLocalHostname(uri.Host);
    }

    /// <summary>Rejects cross-site requests and DNS rebinding: <c>Host</c> and any <c>Origin</c> must be local.</summary>
    public static bool IsLocalRequest(string? host, string? origin) =>
        IsLocalHost(host) && (origin is null || IsLocalOrigin(origin));

    /// <summary>Handles one <see cref="LocalHttpRequest"/> against <paramref name="handler"/>.</summary>
    public static async Task<LocalHttpResponse> HandleAsync(
        LocalHttpRequest request,
        ILocalInspectionHandler handler,
        bool allowPassthrough = false,
        CancellationToken cancellationToken = default,
        int maxBodyBytes = DefaultMaxRequestBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBodyBytes);

        var path = ExtractPath(request.Url);
        var rpcMatch = RpcRouteRegex().Match(path);
        var isApps = !rpcMatch.Success && string.Equals(path, AppsPath, StringComparison.Ordinal);

        if (!rpcMatch.Success && !isApps)
        {
            return allowPassthrough
                ? new LocalHttpResponse(0, null, null, Handled: false)
                : JsonReply(404, SerializeSimpleError("Not found; POST to /__icicle/rpc."));
        }

        if (!IsLocalRequest(request.Host, request.Origin))
            return JsonReply(403, SerializeSimpleError("Only local clients may connect."));

        if (isApps)
        {
            if (!string.Equals(request.Method, "GET", StringComparison.Ordinal))
                return JsonReply(405, SerializeSimpleError("Use GET."));
            return JsonReply(200, SerializeApps(handler.GetApps()));
        }

        if (!string.Equals(request.Method, "POST", StringComparison.Ordinal))
            return JsonReply(405, SerializeSimpleError("POST a JSON-RPC message."));

        var (body, tooLarge) = await ReadUtf8BodyAsync(request.Body, maxBodyBytes, cancellationToken).ConfigureAwait(false);
        if (tooLarge)
            return JsonReply(413, SerializeSimpleError($"Request body exceeds maximum size of {maxBodyBytes} bytes."));

        var appId = rpcMatch.Groups[1].Success ? rpcMatch.Groups[1].Value : null;
        var result = await handler.DispatchRpcAsync(appId, body!, cancellationToken).ConfigureAwait(false);

        if (result.IsError)
        {
            return JsonReply(
                result.Status,
                SerializeRpcError(result.Code, result.ErrorKind ?? string.Empty, result.Message ?? string.Empty, result.Candidates));
        }

        if (result.Response is null)
            return new LocalHttpResponse(204, null, null);

        return JsonReply(200, result.Response);
    }

    /// <summary>
    /// Adapts a <see cref="HttpListenerContext"/> to <see cref="LocalInspectionHttp"/>.
    /// Returns <see langword="false"/> after invoking <paramref name="next"/> for unmatched routes.
    /// </summary>
    public static async Task<bool> HandleAsync(
        HttpListenerContext context,
        ILocalInspectionHandler handler,
        Func<Task>? next = null,
        CancellationToken cancellationToken = default,
        int maxBodyBytes = DefaultMaxRequestBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBodyBytes);

        var req = context.Request;
        LocalHttpResponse response;
        if (string.Equals(req.HttpMethod, "POST", StringComparison.Ordinal) &&
            req.ContentLength64 > maxBodyBytes &&
            RpcRouteRegex().IsMatch(ExtractPath(req.RawUrl)))
        {
            response = IsLocalRequest(req.Headers["Host"], req.Headers["Origin"])
                ? JsonReply(413, SerializeSimpleError($"Request body exceeds maximum size of {maxBodyBytes} bytes."))
                : JsonReply(403, SerializeSimpleError("Only local clients may connect."));
        }
        else
        {
            var localRequest = new LocalHttpRequest(
                req.HttpMethod,
                req.RawUrl ?? "/",
                req.Headers["Host"],
                req.Headers["Origin"],
                req.InputStream);

            response = await HandleAsync(localRequest, handler, allowPassthrough: next is not null, cancellationToken, maxBodyBytes)
                .ConfigureAwait(false);
        }

        if (!response.Handled)
        {
            await next!().ConfigureAwait(false);
            return false;
        }

        var res = context.Response;
        try
        {
            res.StatusCode = response.StatusCode;
            if (response.ContentType is not null)
                res.ContentType = response.ContentType;

            if (response.Body is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(response.Body);
                res.ContentLength64 = bytes.Length;
                await res.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                res.ContentLength64 = 0;
            }
        }
        catch (HttpListenerException)
        {
            // Client disconnected while writing the response.
        }
        catch (ObjectDisposedException)
        {
            // Listener was closed concurrently while writing the response.
        }
        finally
        {
            try { res.Close(); } catch { /* Best-effort close on aborted client connections. */ }
        }

        return true;
    }

    private static bool IsLocalHostname(string hostname) =>
        string.Equals(hostname, "localhost", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(hostname, "127.0.0.1", StringComparison.Ordinal) ||
        string.Equals(hostname, "[::1]", StringComparison.Ordinal) ||
        (hostname.Length > LocalhostSuffix.Length &&
         hostname.EndsWith(LocalhostSuffix, StringComparison.OrdinalIgnoreCase));

    private static string ExtractPath(string? url)
    {
        if (string.IsNullOrEmpty(url))
            return "/";
        return Uri.TryCreate(LocalBaseUri, url, out var uri) ? uri.AbsolutePath : "/";
    }

    private static async Task<(string? Body, bool TooLarge)> ReadUtf8BodyAsync(
        Stream body,
        int maxBodyBytes,
        CancellationToken cancellationToken)
    {
        var chunkSize = Math.Min(8192, maxBodyBytes + 1);
        var chunk = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            using var ms = new MemoryStream();
            long total = 0;
            while (true)
            {
                var n = await body.ReadAsync(chunk.AsMemory(0, chunkSize), cancellationToken).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
                if (total > maxBodyBytes)
                    return (null, true);
                ms.Write(chunk, 0, n);
            }
            return (Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static LocalHttpResponse JsonReply(int statusCode, string json) =>
        new(statusCode, JsonContentType, json);

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            write(writer);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string SerializeSimpleError(string message) =>
        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("error", message);
            w.WriteEndObject();
        });

    private static string SerializeApps(IReadOnlyList<ListedApp> apps) =>
        WriteJson(w =>
        {
            w.WriteStartArray();
            foreach (var app in apps)
            {
                w.WriteStartObject();
                w.WriteString("appId", app.AppId);
                w.WriteString("instance", app.Instance);
                if (app.Role is not null)
                    w.WriteString("role", app.Role);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });

    private static string SerializeRpcError(
        int code,
        string kind,
        string message,
        IReadOnlyList<string> candidates) =>
        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNull("id");
            w.WriteStartObject("error");
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            w.WriteStartObject("data");
            w.WriteString("kind", kind);
            w.WriteStartArray("candidates");
            foreach (var candidate in candidates)
                w.WriteStringValue(candidate);
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        });
}
