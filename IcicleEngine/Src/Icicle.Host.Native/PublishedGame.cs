using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Host.Native;

/// <summary>The launch flags of a published Game, checked: the Scene to start in, the executor they ask for, and the GPU.</summary>
public sealed record PublishedGameFlags(
    string? Scene = null,
    EcsSettings? Ecs = null,
    GpuAdapterPreference Adapter = GpuAdapterPreference.Hardware)
{
    /// <summary>Reads <see cref="PublishedGame.Flags"/>; a bad value or combination is a usage error.</summary>
    public static PublishedGameFlags Parse(ParsedFlagBag bag)
    {
        ArgumentNullException.ThrowIfNull(bag);
        var executor = bag.GetString("executor");
        var threadsText = bag.GetString("threads");
        EcsSettings? ecs = null;
        if (executor is not null || threadsText is not null)
        {
            var threads = CliFlagParser.ParseThreads(threadsText);
            var mode = CliFlagParser.ParseExecutorMode(executor, threads) ?? ExecutorMode.Auto;
            if (mode == ExecutorMode.Single && threads is not null)
                throw CliFlagParser.UsageError("--threads needs the auto or parallel executor, not single.");
            ecs = new EcsSettings(mode, threads);
        }
        var named = CliFlagParser.ParseAdapter(bag.GetString("adapter"));
        if (bag.GetBool("software") && named is GpuAdapterPreference.Hardware)
            throw CliFlagParser.UsageError("--software asks for the software adapter, not --adapter hardware.");
        var adapter = bag.GetBool("software") ? GpuAdapterPreference.Software : named ?? GpuAdapterPreference.Hardware;
        return new PublishedGameFlags(bag.GetString("scene"), ecs, adapter);
    }
}

/// <summary>What a published Game's entry hands to <see cref="PublishedGame.OpenAsync"/>.</summary>
public sealed record PublishedGameOptions
{
    /// <summary>The bundle: <c>project.icicle</c> and <c>content/*.icpak</c>, or the loose Project when not <see cref="Baked"/>.</summary>
    public required string BundleDir { get; init; }

    /// <summary>Makes the Plugin of the Game linked into the executable, once for each start; <see langword="null"/> loads it from the Content Packs' assemblies.</summary>
    public Func<IPlugin>? Game { get; init; }

    /// <summary>The engine Plugins the bundle links: those of every Game, and the Optional ones its Project turned on.</summary>
    public EnginePlugins Engine { get; init; } = EnginePlugins.None;

    public PublishedGameFlags Flags { get; init; } = new();

    /// <summary><see langword="false"/> for a bundle published without baking, which ships its loose assets.</summary>
    public bool Baked { get; init; } = true;

    /// <summary>The folder of an optional <c>runtime.toml</c>.</summary>
    public required string SettingsDir { get; init; }

    /// <summary>The player storage the Game will see for its Project's storage ID: where its saved <see cref="EcsSettings"/> are read.</summary>
    public required Func<string, HostStorage> PlayerStorage { get; init; }
}

/// <summary>
/// The launch of a published Game, shared by its desktop and mobile entries: a Play launch of the bundle as a Project, for
/// the Native launch module to open (its Content Packs or loose assets, and its start Scene or <c>--scene</c>), with the
/// Game linked in or loaded from the packs, and the executor <see cref="ResolveEcsAsync"/> picks. Disposing it unloads a
/// Game loaded from the packs.
/// </summary>
public sealed class PublishedGame : IDisposable
{
    private readonly LoadedSplitGame? _split;

    private PublishedGame(AppLaunchInputs launch, string storageId, LoadedSplitGame? split)
    {
        Launch = launch;
        StorageId = storageId;
        _split = split;
    }

    /// <summary>The launch flags of a published Game: those it shares with <c>icicle desktop</c>, and <c>--software</c>.</summary>
    public static IReadOnlyList<FlagSpec> Flags { get; } =
    [
        LaunchFlags.Scene,
        LaunchFlags.Executor,
        LaunchFlags.Threads,
        LaunchFlags.Adapter,
        new("software", "Same as --adapter software", IsBoolean: true),
    ];

    /// <summary>The Play launch of the Game, with its executor and workers.</summary>
    public AppLaunchInputs Launch { get; }

    /// <summary>Names the player storage of the Game.</summary>
    public string StorageId { get; }

    public static async Task<PublishedGame> OpenAsync(PublishedGameOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var manifest = ProjectManifestCodec.FromToml(await File.ReadAllTextAsync(
            Path.Combine(options.BundleDir, ProjectManifestCodec.FileName), ct).ConfigureAwait(false));
        LoadedSplitGame? split = null;
        try
        {
            if (options.Game is null)
            {
                if (!options.Baked)
                    throw new ArgumentException("A bundle published without baking links its Game.", nameof(options));
                split = await ContentPackStore.LoadSplitGameAsync(options.BundleDir, ct).ConfigureAwait(false);
            }

            // The launch module opens the bundle as a Project: its packs (or loose assets), its start Scene and its roots.
            var launch = new AppLaunchInputs(Inspection: null)
            {
                GamePath = options.BundleDir,
                GameFactory = _ => options.Game?.Invoke() ?? split!.CreatePlugin(),
                Baked = options.Baked,
                ScenePath = options.Flags.Scene,
                Mode = AppMode.Play,
                GpuAdapter = options.Flags.Adapter,
                Engine = options.Engine with { Published = true },
                EcsPreference = EcsSettings.PlatformFixed is null,
            };
            var ecs = await ResolveEcsAsync(options.Flags.Ecs, options.SettingsDir, options.PlayerStorage(manifest.StorageId), ct).ConfigureAwait(false);
            return new PublishedGame(launch with { ExecutorMode = ecs.Mode, Threads = ecs.Workers }, manifest.StorageId, split);
        }
        catch
        {
            split?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The platform's fixed settings (<see cref="EcsSettings.PlatformFixed"/>), else the launch flags' executor, else
    /// <c>runtime.toml</c> in <paramref name="settingsDir"/>, else the settings saved in <paramref name="player"/>.
    /// </summary>
    public static async ValueTask<EcsSettings> ResolveEcsAsync(EcsSettings? launch, string settingsDir, HostStorage player,
        CancellationToken ct = default)
    {
        if ((EcsSettings.PlatformFixed ?? launch) is { } settings)
            return settings;
        string path = Path.Combine(settingsDir, "runtime.toml");
        try
        {
            return EcsSettings.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return await EcsSettings.LoadAsync(player, ct).ConfigureAwait(false);
        }
    }

    public void Dispose() => _split?.Dispose();
}
