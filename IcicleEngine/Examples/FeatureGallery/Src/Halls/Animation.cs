using System;
using System.Globalization;
using System.Numerics;
using Icicle.Animation;
using Icicle.Core;

/// <summary>Moves its Entity along a closed curve around a center, for a limb to reach after.</summary>
[IcicleComponent("gallery.OrbitTarget")]
public partial struct OrbitTarget
{
    public float CenterX;
    public float CenterY;
    public float CenterZ;
    public float AmpX;
    public float AmpY;
    public float AmpZ;
    public float FreqX;
    public float FreqY;
    public float FreqZ;
    public float Phase;
}

/// <summary>What the Animation Events of its Entity told so far.</summary>
[IcicleComponent("gallery.EventStats")]
public partial struct EventStats
{
    public uint FootstepCount;
    public uint WaveCount;
    public uint TotalEvents;
    public uint LastLayer;
    public FixedString64 LastEventName;
    public FixedString64 LastEventPayload;
}

/// <summary>The limbs to measure, and what they reach for.</summary>
[IcicleComponent("gallery.IkRigRefs")]
public partial struct IkRigRefs
{
    public Entity Hand;
    public Entity HandTarget;
    public Entity TailTip;
    public Entity TailTarget;
    public Entity LeftFoot;
    public Entity RightFoot;
}

/// <summary>How far hand and tail are from their targets and how high the feet stand, in meters; -1 without the Entity.</summary>
[IcicleComponent("gallery.IkMetrics")]
public partial struct IkMetrics
{
    public float HandError;
    public float TailError;
    public float LeftFootY;
    public float RightFootY;
}

/// <summary>
/// A figure whose Animation Graph blends its gait, waves with the arms alone and breathes on top; its hand reaches for an
/// orb, its tail for a beacon, and its feet stand on two steps of different heights. The figure beside it needs no code:
/// its clip goes and turns, and Root Motion takes it along.
/// </summary>
public static class CharacterAnimation
{
    public static IDefinedEntry[] Entries =>
    [
        OrbitTarget.Definition, EventStats.Definition, IkRigRefs.Definition, IkMetrics.Definition,
        DriveTargetsSystem, ConsumeEventsSystem, MeasureIkSystem,
    ];

    private static readonly SystemDefinition DriveTargetsSystem = SystemDefinition.Define(
        "gallery.driveTargets",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<OrbitTarget, Mut<Transform>> targets) =>
        {
            foreach (var (orbit, at) in targets)
            {
                at.Value = at.Value with
                {
                    Translation = new Vector3(
                        orbit.CenterX + orbit.AmpX * SimMath.Sin(time.Elapsed * orbit.FreqX + orbit.Phase),
                        orbit.CenterY + orbit.AmpY * SimMath.Cos(time.Elapsed * orbit.FreqY + orbit.Phase),
                        orbit.CenterZ + orbit.AmpZ * SimMath.Sin(time.Elapsed * orbit.FreqZ + orbit.Phase)),
                };
            }
        });

    private static readonly SystemDefinition ConsumeEventsSystem = SystemDefinition.Define(
        "gallery.consumeEvents",
        on: CoreSchedules.PostUpdate,
        after: [AnimationPlugin.AnimationSetId],
        before: [TransformPlugin.TransformSetId],
        edit: EditPolicy.Skip,
        run: static (MessageReader<AnimationEvent> events, Query<Mut<EventStats>> players) =>
        {
            foreach (var told in events)
            {
                if (!players.TryGet(told.Player, out var player)) continue;
                var stats = player.Value;
                if (told.Name == "footstep") stats.FootstepCount++;
                if (told.Name == "wave") stats.WaveCount++;
                stats.TotalEvents++;
                stats.LastLayer = told.Layer;
                stats.LastEventName = told.Name;
                stats.LastEventPayload = told.Payload;
                player.Value = stats;
            }
        });

    private static readonly SystemDefinition MeasureIkSystem = SystemDefinition.Define(
        "gallery.measureIk",
        on: CoreSchedules.PostUpdate,
        after: [TransformPlugin.PoseSetId],
        edit: EditPolicy.Skip,
        run: static (ScreenPrinter screen, Query<IkRigRefs, EventStats, Mut<IkMetrics>> rigs, Query<GlobalTransform> places) =>
        {
            Vector3? PlaceOf(Entity entity) => places.TryGet(entity, out var place) ? place.Translation : null;
            float Between(Entity limb, Entity target) => PlaceOf(limb) is { } from && PlaceOf(target) is { } to ? Vector3.Distance(from, to) : -1f;
            foreach (var (rig, stats, metrics) in rigs)
            {
                var measured = new IkMetrics
                {
                    HandError = Between(rig.Hand, rig.HandTarget),
                    TailError = Between(rig.TailTip, rig.TailTarget),
                    LeftFootY = PlaceOf(rig.LeftFoot)?.Y ?? -1f,
                    RightFootY = PlaceOf(rig.RightFoot)?.Y ?? -1f,
                };
                metrics.Value = measured;
                screen.Print(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Events: {stats.FootstepCount} steps, {stats.WaveCount} waves | IK err: hand {measured.HandError:F3}m, chain {measured.TailError:F3}m | Feet Y: L={measured.LeftFootY:F2}m R={measured.RightFootY:F2}m"),
                    key: "gallery.status", seconds: 0);
            }
        });
}
