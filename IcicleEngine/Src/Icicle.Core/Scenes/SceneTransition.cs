namespace Icicle.Core;

/// <summary>
/// What a <see cref="SceneTransition"/> does: nothing yet, loading the next level, playing one, or failed for
/// <see cref="SceneTransition.Error"/>.
/// </summary>
public enum SceneTransitionState { Empty, Loading, Active, Failed }

/// <summary>
/// Changes from one level to the next, and keeps the old one until the new one is loaded: call <see cref="Request"/> once, then
/// <see cref="Update"/> in every Step. In a game that goes back, keep it in an Object Resource that <see cref="IGoesBack"/> and
/// gives this along.
/// </summary>
public sealed class SceneTransition(World world) : IGoesBack, IDisposable
{
    private readonly AssetStore _assets = AssetStore.Of(world) ?? throw new ArgumentException("Missing asset store.", nameof(world));
    private uint _active;
    private uint _pending;
    private bool _disposed;

    /// <summary>Whether a level plays, the next one is loading, or that failed.</summary>
    public SceneTransitionState State { get; private set; }
    public string? Error { get; private set; }
    /// <summary>The Entities of the level that plays; empty before the first one.</summary>
    public IReadOnlyList<Entity> Entities { get; private set; } = [];
    public int ReadyCount { get; private set; }
    public int TotalCount { get; private set; }

    /// <summary>
    /// Starts to load a level, given as its Asset Path or Asset Id, in place of one that is still loading; a level that cannot be
    /// found shows as <see cref="SceneTransitionState.Failed"/>.
    /// </summary>
    public void Request(string reference)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Cancel();
        try
        {
            _pending = _assets.Load(reference);
            State = SceneTransitionState.Loading;
            ReadyCount = 0;
            TotalCount = 1;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Fail(ex.Message);
        }
    }

    /// <summary>Gives up the level that is loading and keeps the one that plays.</summary>
    public void Cancel()
    {
        if (_pending != _active) Release(_pending);
        _pending = 0;
        State = _active == 0 ? SceneTransitionState.Empty : SceneTransitionState.Active;
        Error = null;
        ReadyCount = TotalCount = 0;
    }

    /// <summary>Optionally inspect the candidate before retiring the old level. Returning false discards the candidate.</summary>
    public void Update(Func<IReadOnlyList<Entity>, bool>? accept = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State != SceneTransitionState.Loading) return;
        IReadOnlyList<Entity> candidate = [];
        try
        {
            var seen = new HashSet<uint> { _pending };
            var handles = new List<uint> { _pending };
            ReadyCount = 0;
            for (var i = 0; i < handles.Count; i++)
            {
                var info = _assets.GetInfo(handles[i]);
                if (info is null || info.State is AssetState.Failed or AssetState.Released)
                {
                    Fail(info?.Error ?? "A Scene dependency is unavailable.");
                    return;
                }
                if (info.State != AssetState.Ready) continue;
                ReadyCount++;
                foreach (var dep in _assets.DependsOn(handles[i]))
                    if (seen.Add(dep)) handles.Add(dep);
            }
            TotalCount = handles.Count;
            if (ReadyCount < TotalCount) return;

            var resolved = SceneSpawn.Resolve(world, _pending, null, owner: null);
            if (resolved.Status == SceneSpawnStatus.NotReady) return;

            // Filled as Entities spawn, so a failure part-way retires exactly what was spawned.
            var spawned = new Entity[resolved.Plan!.Count];
            Array.Fill(spawned, Entity.None);
            candidate = Array.AsReadOnly(spawned);
            SceneSpawn.Materialize(world, resolved.Plan, spawned);
            if (accept is not null && !accept(candidate))
                throw new SceneError("entities", "The level did not pass validation.");
            Retire(Entities);
            if (_active != _pending) Release(_active);
            Entities = candidate;
            _active = _pending;
            _pending = 0;
            State = SceneTransitionState.Active;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Retire(candidate);
            Fail(SceneError.Tell(ex));
        }
    }

    private void Retire(IReadOnlyList<Entity> entities)
    {
        foreach (var entity in entities)
            if (world.Alive(entity)) world.Despawn(entity);
    }

    private void Fail(string reason)
    {
        Cancel();
        State = SceneTransitionState.Failed;
        Error = reason;
    }

    private void Release(uint handle)
    {
        if (handle == 0) return;
        var references = AssetReferrers.GetReferences(world);
        if (!references.ContainsKey(handle))
            AssetReferrers.CascadeReleaseHandles(world, _assets, [handle], references);
    }

    object IGoesBack.Capture() => (_active, _pending, State, Error, Entities, ReadyCount, TotalCount);

    void IGoesBack.GoBack(object image) =>
        (_active, _pending, State, Error, Entities, ReadyCount, TotalCount) = ((uint, uint, SceneTransitionState, string?, IReadOnlyList<Entity>, int, int))image;

    /// <summary>Removes the level and lets go of its Assets.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        Cancel();
        Retire(Entities);
        Release(_active);
        Entities = [];
        State = SceneTransitionState.Empty;
        _disposed = true;
    }
}
