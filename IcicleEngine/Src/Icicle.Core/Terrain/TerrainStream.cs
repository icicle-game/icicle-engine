using System.Collections.ObjectModel;
using System.Numerics;

namespace Icicle.Core;

/// <summary>Keeps the ground around the player: the nearest patches of a <see cref="TerrainField"/>, each with what the game made for it.</summary>
public sealed class TerrainStream : IDisposable
{
    private readonly (int X, int Z)[] _offsets;
    private readonly Dictionary<TerrainKey, TerrainPatch> _active = [];
    private readonly Dictionary<TerrainKey, IDisposable> _leases = [];
    private readonly Func<TerrainPatch, IDisposable>? _acquire;
    private readonly int _fineRadius;
    private TerrainKey _center;
    private TerrainField? _field;
    private bool _disposed;
    /// <summary>The patches that are there now, by their place in the grid.</summary>
    public IReadOnlyDictionary<TerrainKey, TerrainPatch> Resident { get; }
    public long PayloadBytes => _active.Values.Sum(p => (long)p.PayloadBytes);

    public TerrainStream(int capacity, Func<TerrainPatch, IDisposable>? acquire = null, int fineRadius = 0)
    {
        if (capacity is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(capacity));
        ArgumentOutOfRangeException.ThrowIfNegative(fineRadius);
        _fineRadius = fineRadius;
        _acquire = acquire;
        int r = (int)Math.Ceiling(Math.Sqrt(capacity));
        var axis = Enumerable.Range(-r, r * 2 + 1);
        _offsets = (from z in axis from x in axis orderby z * z + x * x, z, x select (x, z)).Take(capacity).ToArray();
        Resident = new ReadOnlyDictionary<TerrainKey, TerrainPatch>(_active);
    }

    /// <summary>
    /// Builds the patches near <paramref name="observer"/>, a place on X and Z, that are missing or have changed, drops those out
    /// of reach, and returns how many it built: 0 when nothing had to change.
    /// </summary>
    public int Sync(TerrainField field, Vector2 observer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(field);
        if (!(Math.Abs(observer.X) < TerrainField.Limit && Math.Abs(observer.Y) < TerrainField.Limit))
            throw new ArgumentOutOfRangeException(nameof(observer));
        var center = new TerrainKey((int)MathF.Floor(observer.X / TerrainPatch.Size),
            (int)MathF.Floor(observer.Y / TerrainPatch.Size));
        if (_field == field && center == _center) return 0;

        var retire = new HashSet<TerrainKey>(_active.Keys);
        var staging = new List<(TerrainPatch Patch, IDisposable? Lease)>();
        try
        {
            foreach (var (x, z) in _offsets)
            {
                var key = new TerrainKey(center.X + x, center.Z + z);
                if (Math.Abs(key.X * TerrainPatch.Size) > TerrainField.Limit ||
                    Math.Abs(key.Z * TerrainPatch.Size) > TerrainField.Limit) continue;
                bool coarse = Math.Max(Math.Abs(x), Math.Abs(z)) > _fineRadius;
                if (_active.TryGetValue(key, out var current) && current.Coarse == coarse &&
                    (_field is not null && field.Unchanged(_field, key) || current.Matches(field)))
                {
                    retire.Remove(key);
                    continue;
                }
                var patch = field.Build(key, coarse);
                staging.Add((patch, _acquire?.Invoke(patch)));
            }
        }
        catch
        {
            foreach (var (_, lease) in staging) lease?.Dispose();
            throw;
        }
        foreach (var key in retire)
        {
            _active.Remove(key);
            if (_leases.Remove(key, out var lease)) lease.Dispose();
        }
        foreach (var (patch, lease) in staging)
        {
            _active.Add(patch.Key, patch);
            if (lease is not null) _leases.Add(patch.Key, lease);
        }
        (_field, _center) = (field, center);
        return staging.Count;
    }

    /// <summary>Drops every patch and disposes what was made for them.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var lease in _leases.Values) lease.Dispose();
        _leases.Clear();
        _active.Clear();
        _field = null;
    }
}
