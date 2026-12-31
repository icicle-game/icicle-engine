using System.Numerics;
using System.Runtime.Intrinsics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>
/// Decides which rigid bodies and characters teleport in a physics step. A teleport comes from an explicit
/// <see cref="PhysicsStep.Teleport"/> call, a <see cref="CharacterMoveFlags.Teleport"/> flag, or a Transform that
/// differs bit-for-bit from the pose last written back. Prepare closes the step's set, and Record reads it.
/// </summary>
internal sealed class TeleportLedger
{
    private readonly HashSet<Entity> _pending = [];
    private readonly HashSet<Entity> _step = [];
    private readonly Dictionary<Entity, Vector3> _characters = [];

    /// <summary>What is left of it between two Steps.</summary>
    internal readonly record struct Image(Entity[] Pending, KeyValuePair<Entity, Vector3>[] Characters);

    public Image Capture() => new([.. _pending], [.. _characters]);

    public void GoBack(in Image was)
    {
        _pending.Clear();
        _pending.UnionWith(was.Pending);
        _characters.Clear();
        foreach (var (entity, position) in was.Characters) _characters.Add(entity, position);
    }

    /// <summary>Requests a teleport that the next Prepare applies.</summary>
    public void Request(Entity entity) => _pending.Add(entity);

    public bool IsRequested(Entity entity) => _pending.Contains(entity);

    /// <summary>
    /// True, and requested, when a non-kinematic body's Transform differs from its last pose; that Transform becomes the last pose.
    /// A kinematic body's Transform is a move target, so only <see cref="Request"/> teleports it.
    /// </summary>
    public bool BodyMoved(Entity entity, TrackedBody body, Vector3 translation, Quaternion rotation)
    {
        if (!body.Moved(translation, rotation)) return false;
        _pending.Add(entity);
        return true;
    }

    /// <summary>
    /// True, and requested, when a <see cref="Request"/> is pending, the character is flagged, or its Transform differs from the position last written back.
    /// A planar character compares x and y only. A character seen for the first time has nothing to differ from.
    /// A <see cref="Request"/> onto the character's own position teleports it too, so the velocity the backend holds is zeroed.
    /// </summary>
    public bool CharacterTeleports(Entity entity, Vector3 position, bool planar, bool flagged)
    {
        // The backend cannot place a character at a non-finite position, so such a write is no teleport.
        var finite = float.IsFinite(position.X) && float.IsFinite(position.Y) && (planar || float.IsFinite(position.Z));
        var moved = finite && _characters.TryGetValue(entity, out var last) &&
            (planar ? position with { Z = last.Z } : position).AsVector128().AsInt32() != last.AsVector128().AsInt32();
        if (!flagged && !moved && !_pending.Contains(entity)) return false;
        _pending.Add(entity);
        return true;
    }

    public void WroteCharacter(Entity entity, Vector3 position) => _characters[entity] = position;

    public void ForgetCharacter(Entity entity) => _characters.Remove(entity);

    /// <summary>Ends Prepare: its requests become this step's teleports, consumed even when Record is disabled.</summary>
    public void EndPrepare()
    {
        _step.Clear();
        _step.UnionWith(_pending);
        _pending.Clear();
    }

    /// <summary>True when the latest physics step teleported the entity; Record restarts its interpolation at the new pose.</summary>
    public bool TeleportedThisStep(Entity entity) => _step.Contains(entity);
}
