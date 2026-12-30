using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Host.Native;

/// <summary>Options for <see cref="EndpointFileHandle"/>.</summary>
public sealed record EndpointFileOptions(Action<Exception>? OnError = null);

/// <summary>
/// Manages a Project's <c>.icicle/endpoint.json</c> with serialized atomic writes, auto-URL
/// resolution, and ownership-checked cleanup on close.
/// </summary>
public sealed partial class EndpointFileHandle : IAsyncDisposable
{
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
    private readonly string _file;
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
        _file = Path.Combine(top, EndpointFile.EndpointFileName);
        _onError = options?.OnError;
    }

    [GeneratedRegex(@"^auto(/.*)?$")]
    private static partial Regex AutoUrlRegex();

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

        var match = AutoUrlRegex().Match(url);
        if (!match.Success)
            return url;

        var file = Path.Combine(Path.GetFullPath(project), EndpointFile.EndpointFileName);
        string text;
        try
        {
            text = await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IcicleError(
                IcicleErrorCodes.Disconnected,
                $"No server of the Project is running: {ex.Message}",
                hint: DisconnectedHint,
                innerException: ex);
        }

        var baseUrl = ParseEndpointUrl(text);
        if (baseUrl is null)
        {
            throw new IcicleError(
                IcicleErrorCodes.Disconnected,
                $"The Endpoint File \"{file}\" has no valid url.",
                hint: DisconnectedHint);
        }

        var suffix = match.Groups[1].Success ? match.Groups[1].Value : string.Empty;
        return $"{baseUrl}{suffix}";
    }

    /// <summary>Atomically writes the Endpoint File, serialized strictly in call order.</summary>
    public Task WriteAsync(string url, IReadOnlyList<string> apps, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);
        ArgumentNullException.ThrowIfNull(apps);

        var bytes = SerializeRecord(url, apps);
        lock (_sync)
        {
            if (_closed)
                return Task.CompletedTask;
            var run = RunWriteAsync(_queue, url, bytes, cancellationToken);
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
        Task pending;
        lock (_sync)
        {
            _closed = true;
            pending = _queue;
        }

        await pending.ConfigureAwait(false);
        string? ours;
        lock (_sync)
        {
            ours = _currentUrl;
            _currentUrl = null;
        }
        if (ours is null)
            return;

        string now;
        try
        {
            now = await File.ReadAllTextAsync(_file, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (string.Equals(ParseEndpointUrl(now), ours, StringComparison.Ordinal))
        {
            try
            {
                File.Delete(_file);
            }
            catch
            {
                // Ignore best-effort removal failures during shutdown.
            }
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private async Task RunWriteAsync(Task previous, string url, byte[] bytes, CancellationToken cancellationToken)
    {
        await previous.ConfigureAwait(false);
        lock (_sync)
        {
            if (_closed)
                return;
        }
        await _fs.WriteAsync(EndpointFile.EndpointFileName, bytes, cancellationToken).ConfigureAwait(false);
        lock (_sync) _currentUrl = url;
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

    private static string? ParseEndpointUrl(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("url", out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                return !string.IsNullOrEmpty(value) ? value : null;
            }
        }
        catch (JsonException)
        {
            // Corrupt Endpoint File: treat as missing rather than crashing.
        }

        return null;
    }

    private static byte[] SerializeRecord(string url, IReadOnlyList<string> apps)
    {
        var buffer = new ArrayBufferWriter<byte>(192);
        using (var writer = new Utf8JsonWriter(buffer, IndentedWriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("format", EndpointFile.CurrentFormat);
            writer.WriteString("url", url);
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
