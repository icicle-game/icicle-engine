using System.Globalization;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>How many Task Pool worker threads an App may run: they start eagerly, so the count is bounded.</summary>
public static class WorkerThreads
{
    public const int Max = 256;

    /// <summary>Why <paramref name="count"/> is no worker count ("must be ..."), or <see langword="null"/> when it is one.</summary>
    public static string? Refusal(int count) =>
        count < 1 ? "must be at least 1" : count > Max ? $"must be from 1 to {Max}, not {count}" : null;

    /// <summary>The executor a worker count asks for when none is named: Parallel for more than one thread, else none.</summary>
    public static ExecutorMode? ModeFor(int? count) => count is > 1 ? ExecutorMode.Parallel : null;
}

/// <summary>Player preference applied when a published game next creates its App.</summary>
public sealed record EcsSettings
{
    private const string Key = "icicle.ecs";
    /// <summary>Whether the Systems of the game share several threads.</summary>
    public ExecutorMode Mode { get; }
    /// <summary>How many worker threads there are, from 1 to 256; null for as many as suit the device.</summary>
    public int? Workers { get; }

    public EcsSettings(ExecutorMode mode = ExecutorMode.Auto, int? workers = null)
    {
        if (mode is not (ExecutorMode.Auto or ExecutorMode.Parallel or ExecutorMode.Single))
            throw new ArgumentOutOfRangeException(nameof(mode));
        // Worker threads are created eagerly. Bound counts supplied by editable settings.
        if (workers is { } count && WorkerThreads.Refusal(count) is not null || mode == ExecutorMode.Single && workers != null)
            throw new ArgumentOutOfRangeException(nameof(workers), $"Choose 1 to {WorkerThreads.Max} workers, or omit workers in single mode.");
        Mode = mode;
        Workers = workers;
    }

    /// <summary>
    /// The settings a published Game on this platform starts with, whatever the player saved: Single on iOS and Auto in the
    /// browser. <see langword="null"/> where it starts with the player's saved settings.
    /// </summary>
    public static EcsSettings? PlatformFixed { get; } =
        OperatingSystem.IsIOS() ? new(ExecutorMode.Single) : OperatingSystem.IsBrowser() ? new() : null;

    /// <summary>Keeps the settings for the next start of the published game; iOS and browsers never use them.</summary>
    public ValueTask SaveAsync(HostStorage storage, CancellationToken ct = default)
    {
        var settings = new PlayerStorage(storage).Settings;
        if (Mode == ExecutorMode.Auto && Workers == null)
            return settings.RemoveAsync(Key, ct);
        string text = $"executor = \"{Mode.ToString().ToLowerInvariant()}\"";
        if (Workers is int count) text += "\nworkers = " + count.ToString(CultureInfo.InvariantCulture);
        return settings.SetAsync(Key, text, ct);
    }

    /// <summary>
    /// What the player saved with <see cref="SaveAsync"/>, or the defaults when nothing was; a saved text that makes no sense
    /// throws an <see cref="InvalidDataException"/>.
    /// </summary>
    public static async ValueTask<EcsSettings> LoadAsync(HostStorage storage, CancellationToken ct = default)
    {
        var text = await new PlayerStorage(storage).Settings.GetAsync(Key, ct).ConfigureAwait(false);
        return text == null ? new() : Parse(text);
    }

    public static EcsSettings Parse(string text)
    {
        var doc = TomlCodec.Parse(text);
        var table = doc.Count == 1 && doc["ecs"] is JsonObject ecs ? ecs : doc;
        foreach (var (key, _) in table)
            if (key is not ("executor" or "workers"))
                throw new InvalidDataException($"Unknown ECS setting '{key}'.");
        var mode = table["executor"]?.ToString() switch
        {
            null or "auto" => ExecutorMode.Auto,
            "single" => ExecutorMode.Single,
            "parallel" => ExecutorMode.Parallel,
            _ => throw new InvalidDataException("executor must be auto, single or parallel."),
        };
        long count = 0;
        if (table["workers"] is { } node && (node is not JsonValue value || !value.TryGetValue(out count))
            || count is < 0 or > WorkerThreads.Max
            || mode == ExecutorMode.Single && count != 0)
            throw new InvalidDataException($"workers must be an integer from 0 to {WorkerThreads.Max}, or 0 in single mode.");
        return new(mode, count == 0 ? null : (int)count);
    }
}

/// <summary>How this game was started, as a Resource that the game reads.</summary>
/// <param name="EcsPreference">Whether this start follows the <see cref="EcsSettings"/> that the player saved, unless a start option
/// or <c>runtime.toml</c> says otherwise, so that a menu may offer them.</param>
/// <param name="Executor">How the Systems run now: <see cref="ExecutorMode.Single"/> or <see cref="ExecutorMode.Parallel"/>.</param>
/// <param name="Workers">How many worker threads there are now.</param>
/// <param name="Baked">Whether all Assets come from the packs of a published game.</param>
public sealed record LaunchPolicy(bool EcsPreference, ExecutorMode Executor, int Workers, bool Baked) : IResource<LaunchPolicy>
{
    static ResourceDefinition<LaunchPolicy> IResource<LaunchPolicy>.Definition => Resource;

    public static ResourceDefinition<LaunchPolicy> Resource { get; } =
        ResourceDefinition.DefineObject<LaunchPolicy>("icicle.LaunchPolicy", state: false);
}
