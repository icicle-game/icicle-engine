using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>
/// Goes a few Steps back after every Step and plays them again with the same input. A World that comes out different goes by
/// something that is kept outside of it, such as a field of a class: rewinding, or playing over a network, would go wrong there.
/// </summary>
public sealed class SyncTest
{
    private sealed record Played(StepImage Before, double Delta, IReadOnlyList<HostInputEvent> Events, WorldImage After, string Hash);

    private readonly App _app;
    private readonly int _steps;
    private readonly List<Played> _past = [];
    private StepImage? _before;
    private (int Revision, long Messages, long Assets) _seen;

    /// <param name="steps">How many Steps it goes back.</param>
    public SyncTest(App app, int steps)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentOutOfRangeException.ThrowIfLessThan(steps, 1);
        (_app, _steps) = (app, steps);
    }

    /// <summary>After how many Steps it went back and compared.</summary>
    public int Compared { get; private set; }

    /// <summary>
    /// How often it could not go back over a Step, because an Asset had come in it or something other than a Step had changed the
    /// World or sent a Message: playing the Steps again would do neither.
    /// </summary>
    public int Restarts { get; private set; }

    /// <summary>The Step that came out different, counted from 1; null while there is none.</summary>
    public int? DiffersAt { get; private set; }

    /// <summary>Call it before each Step, once nothing else happens before that.</summary>
    public void BeforeStep()
    {
        if (_past.Count > 0 && Now() != _seen) Restart();
        _before = _app.Capture(_past.LastOrDefault()?.Before);
        _seen = Now();
    }

    /// <summary>Call it after each Step: null when all came out the same, or else what is different, first as it was the first time.</summary>
    public IReadOnlyList<WorldDifference>? AfterStep()
    {
        var before = _before ?? throw new InvalidOperationException("BeforeStep was not called.");
        _before = null;
        if (_app.Assets.Changes.End != _seen.Assets)
        {
            before.Dispose();
            Restart();
            return null;
        }
        if (_past.Count == _steps)
        {
            _past[0].Before.Dispose();
            _past.RemoveAt(0);
        }

        var world = _app.World;
        var input = world.FindObjectResource<InputFrameStore>(CoreResources.InputFrame);
        _past.Add(new(before, _app.Clock.UnscaledDelta, input?.Events ?? [], world.Capture(before.World), Hash()));

        _app.GoBack(_past[0].Before);
        foreach (var step in _past)
        {
            input?.Queue(step.Events);
            // An Asset that has come meanwhile was not there yet, and waits for the next Step.
            _app.Assets.ReplayCommits = [];
            try { _app.Step(step.Delta, draw: false); }
            finally { _app.Assets.ReplayCommits = null; }
            if (world.Capture(step.After).HoldsTheSameAs(step.After) && Hash() == step.Hash) continue;
            DiffersAt = (int)world.GetResource(CoreResources.Time).Frame;
            var again = Detail();
            world.GoBack(step.After);
            return SceneCodec.DiffWorlds(Detail(), again);
        }
        _seen = Now();
        Compared++;
        return null;
    }

    /// <summary>Goes up with each change and with each Message, whoever makes it.</summary>
    private (int, long, long) Now() => (_app.World.Revision, _app.World.Messages.Sent, _app.Assets.Changes.End);

    private void Restart()
    {
        foreach (var step in _past) step.Before.Dispose();
        _past.Clear();
        Restarts++;
    }

    // For objects that the game changes in place, which an image does not copy.
    private string Hash() => WorldHasher.Compute(_app.World, _app.Assets.ResolveCanonicalForHash).Hash;

    /// <summary>Every Entity and Resource there is, also those that the World Hash leaves out because the engine works them out or a Scene has them.</summary>
    private WorldDetail Detail()
    {
        var world = _app.World;
        string NameOf(Entity entity) =>
            world.GetObject<string>(entity, CoreComponents.SceneId) is { } id && world.FindBySceneId(id) == entity ? id : $"~{entity.Index}";
        JsonNode? Name(Entity entity) => world.Alive(entity) ? NameOf(entity) : null;

        var entities = new List<WorldEntityDetail>();
        foreach (var archetype in world.Archetypes)
        {
            foreach (var chunk in archetype.Chunks)
            {
                foreach (var entity in chunk.Entities)
                {
                    var components = new JsonObject();
                    foreach (var component in archetype.Components)
                        if (!component.IsObject || component.Serializer is not null) components[component.Id] = ValueCodec.EncodeComponent(world, component, world.GetRaw(entity, component), Name, entity);
                    entities.Add(new(NameOf(entity), entity, components.ToJsonString(), components));
                }
            }
        }
        var resources = new JsonObject();
        foreach (var (id, resource) in world.Registry.GetEntries(ResourceDefinition.Kind).Select(static entry => (entry.Id, entry.Value)))
            if (!resource.IsObject || (resource.IsState && resource.Serializer is not null)) resources[id] = ValueCodec.EncodeResource(world, resource, world.GetRawResource(resource), Name);
        return new(entities, resources);
    }
}
