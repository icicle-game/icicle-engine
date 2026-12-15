using System.Globalization;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>Player preference applied when a published game next creates its App.</summary>
public sealed record EcsSettings
{
    private const string Key = "icicle.ecs";
    public ExecutorMode Mode { get; }
    public int? Workers { get; }

    public EcsSettings(ExecutorMode mode = ExecutorMode.Auto, int? workers = null)
    {
        if (mode is not (ExecutorMode.Auto or ExecutorMode.Parallel or ExecutorMode.Single))
            throw new ArgumentOutOfRangeException(nameof(mode));
        // Worker threads are created eagerly. Bound counts supplied by editable settings.
        if (workers is < 1 or > 256 || mode == ExecutorMode.Single && workers != null)
            throw new ArgumentOutOfRangeException(nameof(workers), "Choose 1 to 256 workers, or omit workers in single mode.");
        Mode = mode;
        Workers = workers;
    }

    /// <summary>
    /// The settings a published Game on this platform starts with, whatever the player saved: Single on iOS and Auto in the
    /// browser. <see langword="null"/> where it starts with the player's saved settings.
    /// </summary>
    public static EcsSettings? PlatformFixed { get; } =
        OperatingSystem.IsIOS() ? new(ExecutorMode.Single) : OperatingSystem.IsBrowser() ? new() : null;

    public ValueTask SaveAsync(IHostStorage storage, CancellationToken ct = default)
    {
        var settings = new PlayerStorage(storage).Settings;
        if (Mode == ExecutorMode.Auto && Workers == null)
            return settings.RemoveAsync(Key, ct);
        string text = $"executor = \"{Mode.ToString().ToLowerInvariant()}\"";
        if (Workers is int count) text += "\nworkers = " + count.ToString(CultureInfo.InvariantCulture);
        return settings.SetAsync(Key, text, ct);
    }

    public static async ValueTask<EcsSettings> LoadAsync(IHostStorage storage, CancellationToken ct = default)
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
            || count is < 0 or > 256
            || mode == ExecutorMode.Single && count != 0)
            throw new InvalidDataException("workers must be an integer from 0 to 256, or 0 in single mode.");
        return new(mode, count == 0 ? null : (int)count);
    }
}

/// <summary>
/// How this App was launched, given to its Game read-only: whether published Games on this platform start with the
/// player's saved <see cref="EcsSettings"/>, the Executor (<c>single</c> or <c>parallel</c>) and Workers the App runs,
/// and whether all of its assets come from Content Packs.
/// </summary>
public sealed record LaunchPolicy(bool EcsPreference, string Executor, int Workers, bool Baked)
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<LaunchPolicy>("icicle.LaunchPolicy", state: false);
}
