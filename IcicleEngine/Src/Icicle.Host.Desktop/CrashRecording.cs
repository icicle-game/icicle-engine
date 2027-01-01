using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;

namespace Icicle.Host.Desktop;

/// <summary>Which game a recording is of: how it was built, and which packs it runs from.</summary>
internal sealed record PublishedBuild(string Build, string Content, string Root)
{
    public static PublishedBuild Of(string build, string bundleDir)
    {
        var packs = Path.Combine(bundleDir, AssetManifest.ContentDirName);
        if (!ContentPackStore.HasPacks(packs)) return new(build, "", bundleDir);
        using var opened = ContentPackSet.OpenDirectory(packs);
        return new(build, string.Join(' ', opened.PacksAscending.Select(static pack => $"{pack.Toc.BuildTimestamp}:{pack.Header.HeaderCrc32:x8}")), bundleDir);
    }
}

/// <summary>
/// Records a published game while it runs, and keeps the file when the game does not end well. It stays on this computer. The
/// recording never holds what was typed, a save, a line of the log, the message of an exception, a path or a name of the machine.
/// </summary>
internal sealed class CrashRecording(string folder, PublishedBuild game, AppLaunchInputs launch)
{
    private const int Kept = 3;
    // World Hashes are most of the cost.
    private const int HashEvery = 60;

    private string? _path;
    private GameplayRecorder? _recorder;
    private GameplayRecordingFile? _recording;

    /// <summary>Starts to record, in place of the App before when the game has started again. A game that cannot be recorded runs all the same.</summary>
    public async Task BeginAsync(DesktopAppHost host, App app)
    {
        await DiscardAsync().ConfigureAwait(false);
        (_recording, _recorder) = (null, null);
        FileStream? file = null;
        try
        {
            var scene = Scene();
            file = Create();
            _recorder = new GameplayRecorder(app, app.Seed, scene, game.Build, game.Content, hashEvery: HashEvery, windowSize: host.Window.DrawnSize);
            _recording = new(file, app, _recorder, Machine(host.AppHost.GpuName, app.ExecutorKind, app.Threads));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or IcicleError or InvalidOperationException)
        {
            app.Log.Write(LogLevel.Warn, "host", $"This run is not recorded: {e.Message}");
            if (file is null) return;
            await file.DisposeAsync().ConfigureAwait(false);
            Delete();
        }
    }

    /// <summary>Ends the recording of a game that ended well: nobody needs it.</summary>
    public async Task DiscardAsync()
    {
        if (_recording is null) return;
        try
        {
            await _recording.EndAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // What could not be written is deleted as well.
        }
        Delete();
    }

    /// <summary>Ends the recording with what stopped the game, and returns where it is; null when there is none, as when the graphics card went for good.</summary>
    /// <param name="thrown">What did, when it was not a Step.</param>
    public async Task<string?> KeepAsync(string code, Exception? thrown)
    {
        try
        {
            var cause = _recorder?.Failure ?? thrown;
            if (cause is null)
            {
                // No Step did it, so a replay would end well.
                await DiscardAsync().ConfigureAwait(false);
                return null;
            }
            var failure = new RecordedFailure(code, _recorder?.Count ?? 0, cause.GetType().FullName!, [.. Methods(cause)]);
            if (_recording is not null)
            {
                await _recording.EndAsync(failure).ConfigureAwait(false);
            }
            else
            {
                await using var file = Create();
                file.Write(GameplayRecordingFile.Encode(new(RunScript.CurrentFormat, [], new(0, Scene(), game.Build, game.Content, [], [], 0)
                {
                    Machine = Machine("", (launch.ExecutorMode ?? ExecutorMode.Auto).ToString().ToLowerInvariant(), launch.Threads ?? 0),
                    Failure = failure,
                }), continues: false, packed: true));
            }
            Prune();
            return _path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or IcicleError)
        {
            Console.Error.WriteLine($"No recording of it could be kept: {e.Message}");
            Delete();
            return null;
        }
    }

    private void Delete()
    {
        if (!File.Exists(_path)) return;
        try
        {
            File.Delete(_path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{_path} could not be deleted: {e.Message}");
        }
    }

    private string Scene() => GameplayRecordingFile.SceneIn(game.Root, launch.ScenePath) ?? "";

    private FileStream Create()
    {
        Directory.CreateDirectory(folder);
        Prune();
        for (var number = Numbered().Select(static file => file.Number).DefaultIfEmpty().Max() + 1; ; number++)
        {
            _path = Path.Combine(folder, $"{number}.run.gz");
            try { return new(_path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            // Another copy of the game started at the same time.
            catch (IOException) when (File.Exists(_path)) { }
        }
    }

    private void Prune()
    {
        foreach (var (_, path) in Numbered().OrderByDescending(static file => file.Number).Skip(Kept))
        {
            // Not that of a copy of the game that still runs, which holds it open.
            try { new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose).Dispose(); }
            catch (IOException) { }
        }
    }

    private IEnumerable<(int Number, string Path)> Numbered()
    {
        foreach (var path in Directory.EnumerateFiles(folder, "*.run.gz"))
            if (int.TryParse(Path.GetFileName(path).AsSpan(..^".run.gz".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                yield return (number, path);
    }

    private static RecordedMachine Machine(string graphics, string executor, int threads)
    {
        // Those that change how .NET rounds.
        (string Name, bool On)[] features =
        [
            ("Avx", Avx.IsSupported), ("Avx2", Avx2.IsSupported), ("Fma", Fma.IsSupported), ("Avx512F", Avx512F.IsSupported), ("AdvSimd", AdvSimd.IsSupported),
        ];
        var processor = string.Join(' ', [RuntimeInformation.ProcessArchitecture.ToString(), .. features.Where(static feature => feature.On).Select(static feature => feature.Name)]);
        return new(RuntimeInformation.OSDescription, processor, graphics, executor, threads);
    }

    private static IEnumerable<string> Methods(Exception failure) =>
        from frame in new StackTrace(failure, fNeedFileInfo: false).GetFrames()
        let method = DiagnosticMethodInfo.Create(frame)
        where method is not null
        select $"{method.DeclaringTypeName}.{method.Name}";
}
