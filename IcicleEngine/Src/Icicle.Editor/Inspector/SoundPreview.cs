using System.Text.Json.Nodes;

namespace Icicle.Editor.Inspector;

/// <summary>Plays a sound file as it was recorded, one at a time.</summary>
internal sealed class SoundPreview(AppSession app, Action changed)
{
    private const int LookMs = 50;

    private sealed class Playing(string clip)
    {
        public string Clip { get; } = clip;
    }

    private Playing? _now;

    public bool Plays(string clip) => _now?.Clip == clip;

    public void Toggle(string clip)
    {
        var next = Plays(clip) ? null : new Playing(clip);
        Set(next);
        if (next is not null) EditorAsync.Track(PlayAsync(next), "inspector.play_sound");
    }

    public void Stop() => Set(null);

    private void Set(Playing? next)
    {
        if (ReferenceEquals(_now, next)) return;
        _now = next;
        changed();
    }

    private async Task PlayAsync(Playing it)
    {
        try
        {
            var voice = (await app.CallAsync("audio.play", new JsonObject { ["clip"] = it.Clip }))!["voiceId"]!.GetValue<int>();
            while (ReferenceEquals(_now, it))
            {
                var status = await app.CallAsync("audio.status");
                if (!status!["activeVoices"]!.AsArray().Any(v => v!["voiceId"]!.GetValue<int>() == voice)) return;
                await Task.Delay(LookMs);
            }
            await app.CallAsync("audio.stop", new JsonObject { ["voiceId"] = voice });
        }
        finally
        {
            if (ReferenceEquals(_now, it)) Set(null);
        }
    }
}
