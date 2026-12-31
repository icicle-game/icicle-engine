using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>
/// What one App gets of what the player has: input, sound and saves. While <see cref="Open"/> has not been called, because the App
/// still plays again what has been, no input comes, nothing sounds and nothing is saved.
/// </summary>
internal sealed class PlayerSide(bool open)
{
    private readonly Dictionary<(string Of, string Window), Action> _shown = [];
    private volatile bool _open = open;

    /// <summary>Called with the key of what the App saves.</summary>
    public Action<string>? Saved { get; set; }

    public LentHostOptions Of(LentHostOptions lent) => lent with
    {
        Input = lent.Input is { } input ? new Input(this, input) : null,
        Audio = lent.Audio is { } audio ? new Audio(this, audio) : null,
        Storage = lent.Storage is { } storage ? new Storage(this, storage) : null,
        ProjectStorage = lent.ProjectStorage is { } project ? id => new Storage(this, project(id)) : null,
    };

    /// <summary>Gives the App the player, and the player the cursor and the like that the App has asked for by now.</summary>
    public void Open()
    {
        _open = true;
        foreach (var show in _shown.Values) show();
        _shown.Clear();
    }

    private sealed class Input(PlayerSide side, IHostInput host) : IHostInput
    {
        public IReadOnlyList<HostInputEvent> Drain() => side._open ? host.Drain() : [];
        public void SetImeState(string window, HostImeState? state) => Show("ime", window, () => host.SetImeState(window, state));
        public void SetCursor(string window, string cursor) => Show("cursor", window, () => host.SetCursor(window, cursor));
        public void SetPointerLock(string window, bool locked) => Show("lock", window, () => host.SetPointerLock(window, locked));
        public Task<string> ReadClipboardAsync(CancellationToken cancellationToken = default) => host.ReadClipboardAsync(cancellationToken);
        public Task WriteClipboardAsync(string text, CancellationToken cancellationToken = default) =>
            side._open ? host.WriteClipboardAsync(text, cancellationToken) : Task.CompletedTask;

        private void Show(string of, string window, Action show)
        {
            if (side._open) show();
            else side._shown[(of, window)] = show;
        }
    }

    // All Apps have the one output of the Host, and each numbers its clips and voices by itself. The outputs of devices decode at
    // once, so there is no failure to pass on later.
    private sealed class Audio(PlayerSide side, IHostAudio host) : IHostAudio
    {
        private static int s_lastId;
        private readonly Dictionary<int, int> _clips = [], _voices = [];
        private AudioVoiceChange[] _changes = [];

        private static int IdIn(Dictionary<int, int> own, int id)
        {
            if (!own.TryGetValue(id, out var shared)) own[id] = shared = Interlocked.Increment(ref s_lastId);
            return shared;
        }

        public string Backend => host.Backend;
        public AudioBackendState State => host.State;
        public int SampleRate => host.SampleRate;
        public bool Heard => side._open;
        public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format) => host.LoadClip(IdIn(_clips, clipId), bytes, format);

        public void UnloadClip(int clipId)
        {
            if (_clips.Remove(clipId, out var clip)) host.UnloadClip(clip);
        }

        public void PlayVoice(int voiceId, int clipId, float offset, in AudioVoiceMix mix) => host.PlayVoice(IdIn(_voices, voiceId), IdIn(_clips, clipId), offset, in mix);

        public void UpdateVoices(ReadOnlySpan<AudioVoiceChange> changes)
        {
            if (_changes.Length < changes.Length) _changes = new AudioVoiceChange[changes.Length * 2];
            var count = 0;
            foreach (var (voiceId, mix) in changes)
            {
                if (_voices.TryGetValue(voiceId, out var voice)) _changes[count++] = new AudioVoiceChange(voice, mix);
            }
            host.UpdateVoices(_changes.AsSpan(0, count));
        }

        public void StopVoice(int voiceId)
        {
            if (_voices.Remove(voiceId, out var voice)) host.StopVoice(voice);
        }

        public void SetRoom(int room, float[] left, float[] right) => host.SetRoom(room, left, right);
        public void SetOutput(in AudioOutput output) => host.SetOutput(in output);
        public void Resume() => host.Resume();

        // The output is the Host's, and other Apps go on with it.
        public void Dispose()
        {
            foreach (var voice in _voices.Values) host.StopVoice(voice);
            foreach (var clip in _clips.Values) host.UnloadClip(clip);
            _voices.Clear();
            _clips.Clear();
        }
    }

    internal sealed class Storage(PlayerSide side, HostStorage host) : HostStorage
    {
        internal HostStorage Host => host;
        public override string Backend => host.Backend;
        public override ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default) => host.GetAsync(key, cancellationToken);
        public override ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default) => host.KeysAsync(prefix, cancellationToken);

        public override ValueTask<bool> TryReplaceAsync(string key, string? expected, string value, string? backupKey = null, CancellationToken cancellationToken = default)
        {
            Save(key);
            return host.TryReplaceAsync(key, expected, value, backupKey, cancellationToken);
        }

        public override ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            Save(key);
            return host.SetAsync(key, value, cancellationToken);
        }

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            Save(key);
            return host.RemoveAsync(key, cancellationToken);
        }

        private void Save(string key)
        {
            if (!side._open) throw new IcicleError(IcicleErrorCodes.BadState, $"\"{key}\" is not saved while the game plays again what has been.");
            side.Saved?.Invoke(key);
        }
    }
}
