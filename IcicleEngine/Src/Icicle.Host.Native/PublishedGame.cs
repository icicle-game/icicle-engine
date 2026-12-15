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
        var adapter = bag.GetBool("software")
            ? GpuAdapterPreference.Software
            : CliFlagParser.ParseAdapter(bag.GetString("adapter")) ?? GpuAdapterPreference.Hardware;
        return new PublishedGameFlags(bag.GetString("scene"), ecs, adapter);
    }
}

/// <summary>What a published Game's entry hands to <see cref="PublishedGame.OpenAsync"/>.</summary>
public sealed record PublishedGameOptions
{
    /// <summary>The bundle: <c>project.icicle</c> and <c>content/*.icpak</c>, or the loose Project when not <see cref="Baked"/>.</summary>
    public required string BundleDir { get; init; }

    /// <summary>The Game linked into the executable; <see langword="null"/> loads it from the Content Packs' assemblies.</summary>
    public IPlugin? Game { get; init; }

    /// <summary>The engine Plugins the bundle links: Render and the features the Game uses.</summary>
    public IReadOnlyList<PluginRef> ExtraPlugins { get; init; } = [];

    public PublishedGameFlags Flags { get; init; } = new();

    /// <summary><see langword="false"/> for a bundle published without baking, which ships its loose assets.</summary>
    public bool Baked { get; init; } = true;

    /// <summary>The folder of an optional <c>runtime.toml</c>.</summary>
    public required string SettingsDir { get; init; }

    /// <summary>The player storage the Game will see for a launch: where its saved <see cref="EcsSettings"/> are read.</summary>
    public required Func<AppLaunchInputs, IHostStorage> PlayerStorage { get; init; }
}

/// <summary>
/// The launch of a published Game, shared by its desktop and mobile entries: opens the bundle (loading the Game from the
/// Content Packs when none is linked in), reads the start Scene, and picks the executor (<see cref="ResolveEcsAsync"/>).
/// Disposing it releases the bundle.
/// </summary>
public sealed class PublishedGame : IDisposable
{
    private readonly IDisposable? _bundle;

    private PublishedGame(AppLaunchInputs launch, IDisposable? bundle)
    {
        Launch = launch;
        _bundle = bundle;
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

    public static async Task<PublishedGame> OpenAsync(PublishedGameOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var flags = options.Flags;
        AppLaunchInputs launch;
        IDisposable? owned = null;
        if (!options.Baked)
        {
            var game = options.Game ?? throw new ArgumentException("A bundle published without baking links its Game.", nameof(options));
            var bundled = await GameLoader.OpenBundledProjectAsync(options.BundleDir, game, baked: false, cancellationToken: ct).ConfigureAwait(false);
            launch = new AppLaunchInputs
            {
                GamePlugin = bundled.Game,
                Mounts = bundled.Mounts,
                Baked = bundled.Project.Baked,
                Root = bundled.Project.Root,
                StorageId = bundled.Project.Manifest.StorageId,
                ScenePath = flags.Scene is null ? bundled.StartSceneFile : GameLoader.SceneFileOf(bundled.Project, flags.Scene),
                ExtraPlugins = options.ExtraPlugins,
            };
        }
        else
        {
            var bundle = options.Game is null
                ? await ContentPackStore.OpenSplitBundleAsync(options.BundleDir, ct).ConfigureAwait(false)
                : await ContentPackStore.OpenPackBundleAsync(options.BundleDir, options.Game, ct).ConfigureAwait(false);
            owned = bundle;
            try
            {
                launch = new AppLaunchInputs
                {
                    GamePlugin = bundle.Game,
                    Mounts = [],
                    Baked = true,
                    Root = bundle.Project.Root,
                    StorageId = bundle.Project.Manifest.StorageId,
                    Files = bundle.HostFiles,
                    SceneDocument = await bundle.ReadSceneAsync(flags.Scene, ct).ConfigureAwait(false),
                    ExtraPlugins = [PluginRef.From(bundle.AssetPlugin), .. options.ExtraPlugins],
                };
            }
            catch
            {
                bundle.Dispose();
                throw;
            }
        }

        try
        {
            launch = launch with { Mode = AppMode.Play, GpuAdapter = flags.Adapter };
            var ecs = await ResolveEcsAsync(flags.Ecs, options.SettingsDir, options.PlayerStorage(launch), ct).ConfigureAwait(false);
            return new PublishedGame(launch with { ExecutorMode = ecs.Mode, Threads = ecs.Workers }, owned);
        }
        catch
        {
            owned?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The platform's fixed settings (<see cref="EcsSettings.PlatformFixed"/>), else the launch flags' executor, else
    /// <c>runtime.toml</c> in <paramref name="settingsDir"/>, else the settings saved in <paramref name="player"/>.
    /// </summary>
    public static async ValueTask<EcsSettings> ResolveEcsAsync(EcsSettings? launch, string settingsDir, IHostStorage player,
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

    public void Dispose() => _bundle?.Dispose();
}
