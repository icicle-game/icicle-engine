using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.IO;

/// <summary>Options for <see cref="EndpointFileHandle"/>.</summary>
public sealed record EndpointFileOptions(Action<Exception>? OnError = null);

/// <summary>Resolved HTTP RPC endpoint URL and optional Bearer authentication token.</summary>
public sealed record ResolvedEndpoint(string Url, string? Token);

/// <summary>
/// Manages a Project's <c>.icicle/endpoint.json</c> with serialized atomic writes, auto-URL
/// resolution, and ownership-checked cleanup on close.
/// </summary>
public sealed partial class EndpointFileHandle : IAsyncDisposable
{
    private const UnixFileMode EndpointFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const string DisconnectedHint =
        "Start the Editor, a dev server or icicle serve --http on the Project, or give the url.";

    private static readonly JsonWriterOptions IndentedWriterOptions = new()
    {
        Indented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly RootFs _fs;
    private readonly Action<Exception>? _onError;
    private readonly Lock _sync = new();
    private string? _currentUrl;
    private bool _closed;
    private Task _queue = Task.CompletedTask;

    private EndpointFileHandle(string root, EndpointFileOptions? options)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        var top = Path.GetFullPath(root);
        _fs = new RootFs(top, new RootFsOptions(Label: "Project root"));
        _onError = options?.OnError;
    }

    [GeneratedRegex(@"^auto(/.*)?$")]
    private static partial Regex AutoUrlRegex();

    /// <summary>Generates a 256-bit cryptographically random Bearer token as 64 lowercase hex characters.</summary>
    public static string GenerateAuthToken() =>
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>Creates an <see cref="EndpointFileHandle"/> for the Project at <paramref name="root"/>.</summary>
    public static EndpointFileHandle Create(string root, EndpointFileOptions? options = null) =>
        new(root, options);

    /// <summary>
    /// Resolves <c>auto</c> or <c>auto/&lt;appId&gt;</c> against <c>&lt;project&gt;/.icicle/endpoint.json</c>.
    /// Any other URL is returned verbatim.
    /// </summary>
    public static async Task<string> EndpointUrlAsync(
        string url,
        string project,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentException.ThrowIfNullOrEmpty(project);

        if (!AutoUrlRegex().IsMatch(url))
            return url;

        var resolved = await ResolveEndpointAsync(url, project, cancellationToken).ConfigureAwait(false);
        return resolved.Url;
    }

    /// <summary>
    /// Resolves <c>auto</c> or <c>auto/&lt;appId&gt;</c> via <see cref="RootFs"/>, validating the stored URL is a local
    /// <c>http</c> endpoint and returning any stored Bearer token. For explicit URLs, attaches the stored token only
    /// when scheme, host, port, and RPC path match <c>.icicle/endpoint.json</c>.
    /// </summary>
    public static async Task<ResolvedEndpoint> ResolveEndpointAsync(
        string url,
        string project,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentException.ThrowIfNullOrEmpty(project);

        var top = Path.GetFullPath(project);
        var fs = new RootFs(top, new RootFsOptions(Label: "Project root"));
        var match = AutoUrlRegex().Match(url);
        if (!match.Success)
        {
            var matchedToken = await TryReadMatchingTokenAsync(fs, url, cancellationToken).ConfigureAwait(false);
            return new ResolvedEndpoint(url, matchedToken);
        }

        var suffix = string.Empty;
        if (match.Groups[1].Success)
        {
            var appId = match.Groups[1].Value[1..];
            if (!LocalInspectionHttp.IsValidAppId(appId))
            {
                throw new IcicleError(
                    IcicleErrorCodes.InvalidInput,
                    $"Invalid App id \"{appId}\" in endpoint url \"{url}\".");
            }
            suffix = $"/{appId}";
        }

        var file = Path.Combine(top, EndpointFile.EndpointFileName);
        string text;
        try
        {
            var raw = await fs.ReadAsync(EndpointFile.EndpointFileName, cancellationToken).ConfigureAwait(false);
            text = DecodeUtf8(raw);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotFoundError or ArgumentOutOfRangeException)
        {
            throw new IcicleError(
                IcicleErrorCodes.Disconnected,
                $"No server of the Project is running: {ex.Message}",
                hint: DisconnectedHint,
                innerException: ex);
        }

        var parsed = ParseEndpoint(text);
        if (parsed is null)
        {
            throw new IcicleError(
                IcicleErrorCodes.Disconnected,
                $"The Endpoint File \"{file}\" has no valid url.",
                hint: DisconnectedHint);
        }

        return new ResolvedEndpoint($"{parsed.Url}{suffix}", parsed.Token);
    }

    /// <summary>Atomically writes the Endpoint File (owner-only <c>0600</c> on Unix), serialized strictly in call order.</summary>
    public Task WriteAsync(
        string url,
        IReadOnlyList<string> apps,
        CancellationToken cancellationToken = default,
        string? token = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);
        ArgumentNullException.ThrowIfNull(apps);

        var bytes = SerializeRecord(url, apps, token);
        lock (_sync)
        {
            if (_closed)
                return Task.CompletedTask;
            _currentUrl = url;
            var run = RunWriteAsync(_queue, bytes, cancellationToken);
            if (_onError is { } onError)
            {
                _queue = CatchToHandlerAsync(run, onError);
                return _queue;
            }
            _queue = SwallowAsync(run);
            return run;
        }
    }

    /// <summary>
    /// Waits for queued writes and deletes the Endpoint File only if its current <c>url</c> still
    /// equals the last URL written by this handle. Missing or corrupt files are ignored.
    /// </summary>
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        string? ours;
        Task pending;
        lock (_sync)
        {
            ours = _currentUrl;
            _currentUrl = null;
            _closed = true;
            pending = _queue;
        }

        await pending.ConfigureAwait(false);
        if (ours is null)
            return;

        string now;
        try
        {
            var raw = await _fs.ReadAsync(EndpointFile.EndpointFileName, cancellationToken).ConfigureAwait(false);
            now = DecodeUtf8(raw);
        }
        catch
        {
            return;
        }

        if (string.Equals(ParseEndpointUrl(now), ours, StringComparison.Ordinal))
        {
            try
            {
                File.Delete(_fs.Inside(EndpointFile.EndpointFileName));
            }
            catch
            {
                // Ignore best-effort removal failures during shutdown.
            }
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private async Task RunWriteAsync(Task previous, byte[] bytes, CancellationToken cancellationToken)
    {
        await previous.ConfigureAwait(false);
        lock (_sync)
        {
            if (_closed)
                return;
        }
        await AtomicFile.WriteWholeAsync(
            _fs.Inside(EndpointFile.EndpointFileName),
            bytes,
            cancellationToken,
            unixCreateMode: EndpointFileMode).ConfigureAwait(false);
    }

    private static async Task CatchToHandlerAsync(Task task, Action<Exception> onError)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            onError(ex);
        }
    }

    private static async Task SwallowAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Keep subsequent queued writes unblocked.
        }
    }

    private static async Task<string?> TryReadMatchingTokenAsync(
        RootFs fs,
        string explicitUrl,
        CancellationToken cancellationToken)
    {
        if (!TryParseLocalHttpUri(explicitUrl, out var targetUri))
            return null;

        byte[] raw;
        try
        {
            raw = await fs.ReadAsync(EndpointFile.EndpointFileName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotFoundError or ArgumentOutOfRangeException)
        {
            return null;
        }

        var parsed = ParseEndpoint(DecodeUtf8(raw));
        if (parsed?.Token is null || !TryParseLocalHttpUri(parsed.Url, out var baseUri))
            return null;

        if (!string.Equals(targetUri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
            targetUri.Port != baseUri.Port)
        {
            return null;
        }

        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        var targetPath = targetUri.AbsolutePath;
        var pathMatches = string.Equals(targetPath, basePath, StringComparison.Ordinal) ||
            (targetPath.Length > basePath.Length &&
             targetPath.StartsWith(basePath, StringComparison.Ordinal) &&
             targetPath[basePath.Length] == '/');
        return pathMatches ? parsed.Token : null;
    }

    private static string DecodeUtf8(byte[] raw)
    {
        var span = raw.AsSpan();
        if (span.StartsWith(Encoding.UTF8.Preamble))
            span = span[Encoding.UTF8.Preamble.Length..];
        return Encoding.UTF8.GetString(span);
    }

    private static bool TryParseLocalHttpUri([NotNullWhen(true)] string? value, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['?', '#']) >= 0)
            return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed))
            return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.IsNullOrEmpty(parsed.Query) ||
            !string.IsNullOrEmpty(parsed.Fragment) ||
            !LocalInspectionHttp.IsLocalHostname(parsed.Host) ||
            !IsInspectionRpcPath(parsed.AbsolutePath))
        {
            return false;
        }
        uri = parsed;
        return true;
    }

    private static bool IsInspectionRpcPath(string path)
    {
        const string prefix = "/__icicle/rpc";
        var trimmed = path.TrimEnd('/');
        if (string.Equals(trimmed, prefix, StringComparison.Ordinal))
            return true;
        if (trimmed.Length > prefix.Length + 1 &&
            trimmed.StartsWith(prefix, StringComparison.Ordinal) &&
            trimmed[prefix.Length] == '/')
        {
            return LocalInspectionHttp.IsValidAppId(trimmed[(prefix.Length + 1)..]);
        }
        return false;
    }

    private static string? ParseEndpointUrl(string text) => ParseEndpoint(text)?.Url;

    private static ResolvedEndpoint? ParseEndpoint(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("url", out var prop) ||
                prop.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var value = prop.GetString();
            if (!TryParseLocalHttpUri(value, out _))
                return null;

            string? token = null;
            if (doc.RootElement.TryGetProperty("token", out var tokenProp) &&
                tokenProp.ValueKind == JsonValueKind.String)
            {
                var t = tokenProp.GetString();
                if (!string.IsNullOrEmpty(t))
                    token = t;
            }

            return new ResolvedEndpoint(value, token);
        }
        catch (JsonException)
        {
            // Corrupt Endpoint File: treat as missing rather than crashing.
        }

        return null;
    }

    private static byte[] SerializeRecord(string url, IReadOnlyList<string> apps, string? token)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, IndentedWriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("format", EndpointFile.CurrentFormat);
            writer.WriteString("url", url);
            if (!string.IsNullOrEmpty(token))
                writer.WriteString("token", token);
            writer.WriteStartArray("apps");
            foreach (var app in apps)
                writer.WriteStringValue(app);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var result = new byte[buffer.WrittenCount + 1];
        buffer.WrittenSpan.CopyTo(result);
        result[^1] = (byte)'\n';
        return result;
    }
}
