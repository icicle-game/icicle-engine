using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Host.Native;

/// <summary>What there is to say about playing a recording again that is not of the build that runs, or whose game may have failed.</summary>
/// <param name="said">Takes each sentence as it comes.</param>
public sealed class RecordingReplay(RunRecording recording, Action<string> said)
{
    /// <summary>The saves the game sees: none, for a recording does not hold them. What it writes stays in memory.</summary>
    public HostStorage Storage { get; } = new NoSaves(said);

    /// <summary>What an App without a window needs for the recording of a player: the saves, and a main Window that can have its size and scale. Null for one of the Project, which is played with what the Project has.</summary>
    internal LentHostOptions? Lend()
    {
        if (recording.Machine is null) return null;
        var windows = new OnDemandTargets();
        windows.GetOrCreate("main").Resize(1280, 720);
        return new() { Storage = Storage, PresentationTargets = windows };
    }

    /// <summary>Tells how it came out after <paramref name="steps"/> Steps, and returns whether it ended as recorded.</summary>
    /// <param name="differs">The first Step after which the World was not the one recorded.</param>
    /// <param name="failure">What the last Step threw, or the start when there was none.</param>
    public bool End(int steps, int? differs, Exception? failure)
    {
        if (recording.Omitted > 0) said($"The recording leaves out some input, such as typed characters ({recording.Omitted} in all): the run can go another way.");
        if (differs is { } step) said($"The run had gone another way by Step {step}.");
        // Only that of a published game says how it ended.
        if (recording.Machine is null) return differs is null;
        var recorded = recording.Failure is { } end ? $"{end.Exception} at Step {end.Step}" : null;
        var came = failure is null ? null : $"{failure.GetType().FullName} at Step {steps}";
        said((recorded, came) switch
        {
            (null, null) => $"All {steps} Steps ran. The recording has no end: the game was killed, or still runs.",
            (null, _) => $"The game failed with {came}, and the recording has no failure.",
            (_, null) => $"The game did not fail in {steps} Steps. The recording ends with {recorded}.",
            _ when recorded == came => $"The game failed with {came}, as in the recording.",
            _ => $"The game failed with {came}. The recording ends with {recorded}.",
        });
        return recorded == came && (recorded is not null || differs is null);
    }

    private sealed class NoSaves(Action<string> said) : HostStorage
    {
        private readonly MemoryStorage _written = new();
        private readonly HashSet<string> _known = [];

        public override string Backend => "replay";

        private void Read(string key, string what)
        {
            lock (_known)
            {
                if (_known.Add(key)) said($"The game reads {what} of the player, which a recording does not hold: the run can go another way.");
            }
        }

        protected internal override ValueTask<string?> ReadAsync(string key, CancellationToken cancellationToken)
        {
            Read(key, $"the save \"{key}\"");
            return _written.ReadAsync(key, cancellationToken);
        }

        protected internal override ValueTask PutAsync(string key, string value, CancellationToken cancellationToken)
        {
            lock (_known) _known.Add(key);
            return _written.PutAsync(key, value, cancellationToken);
        }

        protected internal override ValueTask DeleteAsync(string key, CancellationToken cancellationToken)
        {
            lock (_known) _known.Add(key);
            return _written.DeleteAsync(key, cancellationToken);
        }

        protected internal override ValueTask<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken)
        {
            Read(prefix + "*", "the names of the saves");
            return _written.ListAsync(prefix, cancellationToken);
        }
    }
}
