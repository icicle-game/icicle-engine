using System.Text.Json.Nodes;

namespace Icicle.Core;

public enum SceneTransitionState { Empty, Loading, Active, Failed }

/// <summary>Owns the entities of one level. Request and Update on the World thread after asset commits.</summary>
public sealed class SceneTransition(World world) : IDisposable
{
    private readonly AssetStore _assets = AssetStore.Of(world) ?? throw new ArgumentException("Missing asset store.", nameof(world));
    private uint _active;
    private uint _pending;
    private bool _disposed;

    public SceneTransitionState State { get; private set; }
    public string? Error { get; private set; }
    public IReadOnlyList<Entity> Entities { get; private set; } = [];
    public int ReadyCount { get; private set; }
    public int TotalCount { get; private set; }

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

            var raw = _assets.GetData(_pending) switch
            {
                SceneDocument doc => doc.ToJson(),
                JsonObject json => json,
                _ => throw new SceneError("format", "decoded scene asset is invalid"),
            };
            var resolved = SceneCodec.ResolveSceneDocument(world, raw, _pending);
            if (resolved.Status == SceneResolveStatus.NotReady) return;

            candidate = SceneCodec.LoadLevel(world, resolved.Document!);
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
            Fail(ex.Message);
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
