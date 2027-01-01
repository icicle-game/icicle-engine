using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Host.Native;

/// <summary>A recording on the disk. It is written about once a second as the game runs, so that it is there when the process dies.</summary>
public sealed class GameplayRecordingFile
{
    private readonly FileStream _file;
    private readonly bool _packed;
    private readonly RecordedMachine? _machine;
    private readonly App _app;
    private readonly GameplayRecorder _recorder;
    private Task _written;
    private long _next;

    /// <param name="file">An empty file. One whose name ends in <c>.gz</c> is compressed.</param>
    /// <param name="recorder">Nobody else takes from it.</param>
    public GameplayRecordingFile(FileStream file, App app, GameplayRecorder recorder, RecordedMachine? machine = null)
    {
        (_file, _app, _recorder, _machine, _packed) = (file, app, recorder, machine, file.Name.EndsWith(".gz", StringComparison.Ordinal));
        _written = AppendAsync(Task.CompletedTask, recorder.Take(), continues: false, failure: null);
        app.OnStep(() =>
        {
            if (Environment.TickCount64 < _next) return;
            _next = Environment.TickCount64 + 1000;
            _written = AppendAsync(_written, recorder.Take(), continues: true, failure: null);
        });
    }

    /// <summary>Records what a run of <paramref name="launch"/> takes in, so that <c>icicle run --script</c> repeats it.</summary>
    public static GameplayRecordingFile Create(string path, App app, AppLaunchInputs launch, Func<(int, int, float)>? windowSize = null)
    {
        var source = Identify(launch);
        var recorder = new GameplayRecorder(app, app.Seed, SceneIn(source.Root, launch.ScenePath) ?? source.Scene, source.Build, source.Content, windowSize: windowSize);
        return new(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), app, recorder);
    }

    /// <summary>The place of a Scene in the Project at <paramref name="root"/>, for a recording holds no path of the machine.</summary>
    public static string? SceneIn(string root, string? path)
    {
        if (path is null) return null;
        var scene = Path.IsPathRooted(path) ? Path.GetRelativePath(root, path).Replace('\\', '/') : path;
        return Path.IsPathRooted(scene) || scene.StartsWith("../", StringComparison.Ordinal)
            ? throw new IcicleError(IcicleErrorCodes.InvalidInput, "Recording requires a Scene within the Project.") : scene;
    }

    /// <summary>Reads a recording or a Run Script, compressed or not.</summary>
    public static async Task<RunScript> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        byte[] bytes;
        var packed = false;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            if (packed = bytes is [0x1f, 0x8b, ..])
            {
                using var text = new MemoryStream();
                using (var unpacked = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress))
                    await unpacked.CopyToAsync(text, cancellationToken).ConfigureAwait(false);
                bytes = text.ToArray();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Cannot read the Run Script \"{path}\": {ex.Message}", innerException: ex);
        }
        var script = RunScriptCodec.Read(Encoding.UTF8.GetString(bytes));
        // It comes from a player, and a Run Script can do more to the computer it runs on than play.
        if (script.Recording?.Machine is not null) RecordingPlayer.RefuseOtherCalls(script);
        else if (packed) throw NotPublished(path);
        return script;
    }

    /// <summary>The error for a file that is something else than the recording of a published game.</summary>
    public static IcicleError NotPublished(string path) => new(IcicleErrorCodes.InvalidScript, $"\"{path}\" is not a recording of a published game.");

    /// <summary>Writes the rest and closes the file; an App that goes on is no longer recorded. Throws what kept any of it from being written.</summary>
    public async Task EndAsync(RecordedFailure? failure = null)
    {
        void Last()
        {
            _next = long.MaxValue;
            _written = AppendAsync(_written, _recorder.Take(), continues: true, failure);
        }
        try { _app.BetweenSteps(Last); }
        // Nothing steps any more.
        catch (ObjectDisposedException) { Last(); }
        try { await _written.ConfigureAwait(false); }
        finally { await _file.DisposeAsync().ConfigureAwait(false); }
    }

    private async Task AppendAsync(Task before, Func<RunScript> piece, bool continues, RecordedFailure? failure)
    {
        // Off the thread of the game. After a piece that was not written none is: a recording has no gap.
        await before.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var script = piece();
        script = script with { Recording = script.Recording! with { Machine = _machine, Failure = failure } };
        _file.Write(Encode(script, continues, _packed));
        _file.Flush();
    }

    /// <summary>The bytes of a recording, or of the next piece of one. Each piece can be unpacked by itself, whatever becomes of the next.</summary>
    public static byte[] Encode(RunScript script, bool continues, bool packed)
    {
        var text = Encoding.UTF8.GetBytes(RunScriptCodec.Emit(script, continues));
        if (!packed) return text;
        using var bytes = new MemoryStream();
        using (var into = new GZipStream(bytes, CompressionLevel.Optimal, leaveOpen: true)) into.Write(text);
        return bytes.ToArray();
    }

    /// <summary>The run that repeats <paramref name="recording"/>, and what it has to say when the recording is of another build than the one that runs.</summary>
    internal static (RunOptions Options, string? OtherBuild) Apply(RunOptions options, RunRecording recording)
    {
        var launch = options.Launch;
        var scene = recording.Scene;
        string? other;
        // A published game is another build than the Project in any case.
        if (recording.Machine is not null)
        {
            other = $"The recording is of the published build {recording.Build}";
        }
        else
        {
            static bool Differs(string recorded, string now) => recorded.Length != 0 && recorded != now;
            var current = Identify(launch);
            other = (Differs(recording.Build, current.Build), Differs(recording.Content, current.Content)) switch
            {
                (false, false) => null,
                (true, false) => "The recording is of another build: the code or the engine has changed since",
                (false, true) => "The recording is of another build: the assets have changed since",
                _ => "The recording is of another build: the code or the engine and the assets have changed since",
            };
            if (scene == current.Scene) scene = "";
        }
        if (scene.Length > 0) scene = AssetPath.Normalize(scene);
        return (options with
        {
            Launch = launch with { Start = recording.Start, ScenePath = scene.Length == 0 ? launch.ScenePath : scene },
            Frames = options.Frames ?? recording.Deltas.Count,
        }, other is null ? null : $"{other}: this run can come out different.");
    }

    /// <summary>Names the code and the content of the Game that <paramref name="launch"/> runs from its files, for those who play it together on their desktops.</summary>
    internal static string BuildOf(AppLaunchInputs launch)
    {
        var (_, _, build, content) = Identify(launch);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(build + content)).AsSpan(0, 8));
    }

    private static (string Root, string Scene, string Build, string Content) Identify(AppLaunchInputs launch)
    {
        var path = Path.GetFullPath(launch.GamePath ?? ".");
        bool file = File.Exists(path);
        var root = file ? Path.GetDirectoryName(path)! : path;
        var manifestPath = Path.Combine(root, "project.icicle");
        var manifest = !file && File.Exists(manifestPath)
            ? ProjectManifestCodec.FromToml(File.ReadAllText(manifestPath)) : null;
        var sourceFiles = file ? [path] : manifest is null ? Array.Empty<string>() :
            FilesUnder(Path.Combine(root, manifest.Code)).Append(manifestPath);
        var packs = Path.Combine(root, AssetManifest.ContentDirName);
        string? contentRoot =
            manifest is not null && OpenedLaunch.TakesPacks(launch) && ContentPackStore.HasPacks(packs) ? packs :
            launch.AssetsDir is { } assets ? Path.GetFullPath(assets) :
            manifest is null ? null : Path.Combine(root, manifest.Assets);
        var build = Digest(root, sourceFiles, typeof(App).Module.ModuleVersionId.ToString("N"));
        var content = contentRoot is null ? "" : Digest(contentRoot, FilesUnder(contentRoot), "");
        return (root, manifest?.StartScene ?? "", build, content);
    }

    private static IEnumerable<string> FilesUnder(string path)
    {
        if (!Directory.Exists(path)) return [];
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false };
        return Directory.EnumerateFiles(path, "*", options)
            .Where(f => !f.EndsWith(".run", StringComparison.OrdinalIgnoreCase) && !AtomicFile.IsWriteTemp(f));
    }

    private static string Digest(string root, IEnumerable<string> files, string prefix)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(prefix));
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            using var input = File.OpenRead(file);
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file).Replace('\\', '/') + "\0"));
            hash.AppendData(SHA256.HashData(input));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
