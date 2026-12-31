using System.Text.Json.Nodes;

namespace Icicle.Editor.Viewport;

/// <summary>Lets the sounds of the Edit App be heard while it is on, from the camera <paramref name="camera"/> answers, or not at all while there is none.</summary>
internal sealed class SceneSound(AppSession app, Func<EditorCamera?> camera, Action changed)
{
    private const int LookMs = 33;
    // Sounds go on and end without a change of the World.
    private const int LooksAtRest = 8;

    private bool _listening;

    public bool On { get; private set; }

    public void Turn(bool on)
    {
        if (on == On) return;
        On = on;
        changed();
        if (on && !_listening) EditorAsync.Track(ListenAsync(), "viewport.listen");
    }

    private async Task ListenAsync()
    {
        _listening = true;
        (EditorCamera? Camera, long? Version, int Looks) told = default;
        try
        {
            while (On || told.Camera is not null)
            {
                var from = On ? camera() : null;
                var version = app.ChangeVersion;
                if (from != told.Camera || (from is not null && (version != told.Version || ++told.Looks >= LooksAtRest)))
                {
                    told = (from, version, 0);
                    try
                    {
                        await app.CallAsync("audio.listen", from is null ? [] : new JsonObject { ["position"] = from.Position.ToJson(), ["rotation"] = new JsonArray([.. CameraMath.RotationOf(from).Select(static v => (JsonNode)v)]) });
                    }
                    catch (Exception ex) when (AppSession.IsTransient(ex))
                    {
                        // The App is being replaced: the next one is told anew.
                        told = default;
                    }
                }
                if (On || told.Camera is not null) await Task.Delay(LookMs);
            }
        }
        finally
        {
            _listening = false;
            // Whatever the App refuses, it would refuse again.
            Turn(false);
        }
    }
}
