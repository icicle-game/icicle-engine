using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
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
    Stream Body,
    string? ContentType = null,
    string? Authorization = null);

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

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex AppIdRegex();

    /// <summary>Whether <paramref name="appId"/> is a safe single path segment matching <c>^[A-Za-z0-9._-]+$</c>.</summary>
    public static bool IsValidAppId(string? appId) =>
        !string.IsNullOrEmpty(appId) &&
        appId is not "." and not ".." &&
        AppIdRegex().IsMatch(appId);

    /// <summary>
    /// Whether an HTTP <c>Host</c> header value names this machine (<c>localhost</c>,
    /// <c>127.0.0.1</c>, <c>[::1]</c>, or <c>*.localhost</c>).
    /// </summary>
    public static bool IsLocalHost(string? host) => TryParseLocalHost(host, out _);

    /// <summary>Whether an HTTP <c>Origin</c> URL uses <c>http</c> or <c>https</c> and targets a local hostname.</summary>
    public static bool IsLocalOrigin(string? origin) => TryParseLocalOrigin(origin, out _);

    /// <summary>
    /// Rejects cross-site, cross-port, and DNS-rebinding requests: <c>Host</c> must be local and any present
    /// <c>Origin</c> must use <c>http</c>/<c>https</c> with an exact host and port match against <c>Host</c>.
    /// </summary>
    public static bool IsLocalRequest(string? host, string? origin)
    {
        if (!TryParseLocalHost(host, out var hostUri))
            return false;
        if (origin is null)
            return true;
        return TryParseLocalOrigin(origin, out var originUri) &&
            string.Equals(originUri.Host, hostUri.Host, StringComparison.OrdinalIgnoreCase) &&
            originUri.Port == hostUri.Port;
    }

    /// <summary>Handles one <see cref="LocalHttpRequest"/> against <paramref name="handler"/>.</summary>
    public static async Task<LocalHttpResponse> HandleAsync(
        LocalHttpRequest request,
        ILocalInspectionHandler handler,
        bool allowPassthrough = false,
        CancellationToken cancellationToken = default,
        int maxBodyBytes = DefaultMaxRequestBodyBytes,
        string? authToken = null)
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

        if (ValidateAccess(request.Host, request.Origin, request.Authorization, authToken) is { } denied)
            return denied;

        if (isApps)
        {
            if (!string.Equals(request.Method, "GET", StringComparison.Ordinal))
                return JsonReply(405, SerializeSimpleError("Use GET."));
            return JsonReply(200, SerializeApps(handler.GetApps()));
        }

        if (!string.Equals(request.Method, "POST", StringComparison.Ordinal))
            return JsonReply(405, SerializeSimpleError("POST a JSON-RPC message."));

        if (!IsJsonContentType(request.ContentType))
            return JsonReply(415, SerializeSimpleError("Content-Type must be application/json."));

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
        int maxBodyBytes = DefaultMaxRequestBodyBytes,
        string? authToken = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBodyBytes);

        var req = context.Request;
        var host = req.Headers["Host"];
        var origin = req.Headers["Origin"];
        var contentType = req.Headers["Content-Type"];
        var authorization = req.Headers["Authorization"];

        LocalHttpResponse response;
        if (string.Equals(req.HttpMethod, "POST", StringComparison.Ordinal) &&
            req.ContentLength64 > maxBodyBytes &&
            RpcRouteRegex().IsMatch(ExtractPath(req.RawUrl)))
        {
            response = ValidateAccess(host, origin, authorization, authToken)
                ?? (!IsJsonContentType(contentType)
                    ? JsonReply(415, SerializeSimpleError("Content-Type must be application/json."))
                    : JsonReply(413, SerializeSimpleError($"Request body exceeds maximum size of {maxBodyBytes} bytes.")));
        }
        else
        {
            var localRequest = new LocalHttpRequest(
                req.HttpMethod,
                req.RawUrl ?? "/",
                host,
                origin,
                req.InputStream,
                contentType,
                authorization);

            response = await HandleAsync(localRequest, handler, allowPassthrough: next is not null, cancellationToken, maxBodyBytes, authToken)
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

    /// <summary>
    /// Whether <paramref name="hostname"/> (as formatted by <see cref="Uri.Host"/>) names this machine
    /// (<c>localhost</c>, <c>127.0.0.1</c>, <c>[::1]</c>, or <c>*.localhost</c>).
    /// </summary>
    public static bool IsLocalHostname(string hostname) =>
        string.Equals(hostname, "localhost", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(hostname, "127.0.0.1", StringComparison.Ordinal) ||
        string.Equals(hostname, "[::1]", StringComparison.Ordinal) ||
        (hostname.Length > LocalhostSuffix.Length &&
         hostname.EndsWith(LocalhostSuffix, StringComparison.OrdinalIgnoreCase));

    private static bool TryParseLocalHost(string? host, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(host) || host.IndexOfAny(ForbiddenHostChars) >= 0)
            return false;
        if (!Uri.TryCreate($"http://{host}", UriKind.Absolute, out var parsed))
            return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.Equals(parsed.PathAndQuery, "/", StringComparison.Ordinal) ||
            !IsLocalHostname(parsed.Host))
        {
            return false;
        }
        uri = parsed;
        return true;
    }

    private static bool TryParseLocalOrigin(string? origin, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(origin) || origin.IndexOfAny(['?', '#']) >= 0)
            return false;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed))
            return false;
        if ((!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrEmpty(parsed.Host) ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.Equals(parsed.PathAndQuery, "/", StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(parsed.Fragment) ||
            !IsLocalHostname(parsed.Host))
        {
            return false;
        }
        uri = parsed;
        return true;
    }

    private static bool IsJsonContentType(string? contentType) =>
        !string.IsNullOrWhiteSpace(contentType) &&
        MediaTypeHeaderValue.TryParse(contentType, out var parsed) &&
        string.Equals(parsed.MediaType, JsonContentType, StringComparison.OrdinalIgnoreCase);

    private static bool IsAuthorized(string? authorization, string? authToken)
    {
        if (string.IsNullOrEmpty(authToken))
            return true;
        const string prefix = "Bearer ";
        if (string.IsNullOrEmpty(authorization) ||
            !authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            authorization.Length == prefix.Length)
        {
            return false;
        }
        var provided = Encoding.UTF8.GetBytes(authorization[prefix.Length..]);
        var expected = Encoding.UTF8.GetBytes(authToken);
        return CryptographicOperations.FixedTimeEquals(provided, expected);
    }

    private static LocalHttpResponse? ValidateAccess(string? host, string? origin, string? authorization, string? authToken)
    {
        if (!IsLocalRequest(host, origin))
            return JsonReply(403, SerializeSimpleError("Only local clients may connect."));
        if (!IsAuthorized(authorization, authToken))
            return JsonReply(401, SerializeSimpleError("Unauthorized."));
        return null;
    }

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
