using System.Numerics;
using System.Runtime.CompilerServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using Icicle.Core;

namespace Icicle.Physics.Bepu;

internal sealed class BepuCharacters(BepuPhysicsWorld owner)
{
    private const float SkinWidth = 0.005f;
    private const float GroundProbeDistance = 0.08f;
    private const int MaxSlideIterations = 4;

    private sealed class Entry
    {
        public CharacterDesc Desc;
        public Vector3 Position;
        public Vector3 Velocity;
        public Vector3 LastWrittenPos;
        public CharacterStepInput Input;
        public bool HasInput;
        public CharacterGroundState GroundState = CharacterGroundState.InAir;
        public Vector3 GroundNormal;
        public Vector3 GroundVelocity;
    }

    private readonly struct SweepHit(
        bool hit,
        bool atZeroT,
        float t,
        Vector3 normal,
        CollidableReference collidable,
        Entity entity)
    {
        public readonly bool Hit = hit;
        public readonly bool AtZeroT = atZeroT;
        public readonly float T = t;
        public readonly Vector3 Normal = normal;
        public readonly CollidableReference Collidable = collidable;
        public readonly Entity Entity = entity;
    }

    private struct CharacterSweepHandler(BepuSharedState shared, bool isPlanar, CollisionLayers layers, Entity self) : ISweepHitHandler
    {
        private readonly BepuSharedState _shared = shared;
        private readonly bool _isPlanar = isPlanar;
        private readonly CollisionLayers _layers = layers;
        private readonly Entity _self = self;

        public bool Hit;
        public bool AtZeroT;
        public float BestT;
        public Vector3 BestNormal;
        public CollidableReference BestCollidable;
        public Entity BestEntity;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool AllowTest(CollidableReference collidable)
        {
            ref readonly var meta = ref _shared.TryGetMeta(collidable);
            if (Unsafe.IsNullRef(in meta)) return false;
            if (meta.Entity == _self || meta.IsSensor || meta.IsPlanar != _isPlanar) return false;
            return _layers.InteractsWith(in meta.Layers);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool AllowTest(CollidableReference collidable, int childIndex) => true;

        public void OnHit(ref float maximumT, float t, Vector3 hitLocation, Vector3 hitNormal, CollidableReference collidable)
        {
            ref readonly var meta = ref _shared.TryGetMeta(collidable);
            if (Unsafe.IsNullRef(in meta)) return;
            if (!Hit || t < BestT || (t == BestT && meta.Entity.Raw < BestEntity.Raw))
            {
                Hit = true;
                AtZeroT = false;
                BestT = t;
                var nLen = hitNormal.Length();
                BestNormal = nLen > 1e-6f ? hitNormal / nLen : Vector3.UnitY;
                BestCollidable = collidable;
                BestEntity = meta.Entity;
                maximumT = t;
            }
        }

        public void OnHitAtZeroT(ref float maximumT, CollidableReference collidable)
        {
            ref readonly var meta = ref _shared.TryGetMeta(collidable);
            if (Unsafe.IsNullRef(in meta)) return;
            if (!Hit || 0f < BestT || (BestT == 0f && meta.Entity.Raw < BestEntity.Raw))
            {
                Hit = true;
                AtZeroT = true;
                BestT = 0f;
                BestNormal = Vector3.Zero;
                BestCollidable = collidable;
                BestEntity = meta.Entity;
                maximumT = 0f;
            }
        }
    }

    private readonly BepuPhysicsWorld _owner = owner;
    private readonly Dictionary<Entity, Entry> _entries = [];

    public int Count => _entries.Count;

    public void Upsert(Entity entity, in CharacterDesc desc, Vector3 initialPosition)
    {
        var effPos = desc.IsPlanar ? new Vector3(initialPosition.X, initialPosition.Y, 0f) : initialPosition;
        if (_entries.TryGetValue(entity, out var existing))
        {
            existing.Desc = desc;
            return;
        }
        _entries[entity] = new Entry
        {
            Desc = desc,
            Position = effPos,
            LastWrittenPos = effPos,
        };
    }

    public void Remove(Entity entity) => _entries.Remove(entity);

    public void Prepare(Entity entity, in CharacterStepInput input)
    {
        if (!_entries.TryGetValue(entity, out var entry)) return;
        entry.Input = input;
        entry.HasInput = true;
    }

    private static bool SameBits(float a, float b) =>
        BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    private SweepHit SweepCapsule(Entity self, in CharacterDesc desc, Capsule capsule, Vector3 origin, Vector3 direction, float distance)
    {
        if (distance <= 1e-6f) return default;
        var handler = new CharacterSweepHandler(_owner.Shared, desc.IsPlanar, desc.Layers, self)
        {
            BestT = distance,
        };
        var pose = new RigidPose(origin, Quaternion.Identity);
        var vel = new BodyVelocity(direction, Vector3.Zero);
        _owner.Simulation.Sweep(capsule, pose, vel, distance, _owner.Pool, ref handler);
        if (!handler.Hit) return default;
        return new SweepHit(true, handler.AtZeroT, handler.BestT, handler.BestNormal, handler.BestCollidable, handler.BestEntity);
    }

    private (CharacterGroundState State, Vector3 Normal, Vector3 Velocity, float Distance) ProbeGround(
        Entity self,
        in CharacterDesc desc,
        Capsule capsule,
        Vector3 position,
        float cosMaxSlope,
        float probeDistance)
    {
        var lift = SkinWidth * 2f;
        var hit = SweepCapsule(self, in desc, capsule, position + new Vector3(0f, lift, 0f), -Vector3.UnitY, probeDistance + lift);
        if (!hit.Hit) return (CharacterGroundState.InAir, Vector3.Zero, Vector3.Zero, probeDistance);
        var normal = hit.AtZeroT ? Vector3.UnitY : hit.Normal;
        if (desc.IsPlanar)
        {
            normal = new Vector3(normal.X, normal.Y, 0f);
            var nLen = normal.Length();
            normal = nLen > 1e-6f ? normal / nLen : Vector3.UnitY;
        }
        // Bepu sweep normal points outward from hit surface (against sweep direction); ensure +Y orientation for floors.
        if (normal.Y < 0f && !hit.AtZeroT && Vector3.Dot(normal, -Vector3.UnitY) > 0f)
        {
            normal = -normal;
        }
        var gVel = _owner.Shared.GetCollidableLinearVelocity(hit.Collidable);
        if (desc.IsPlanar) gVel.Z = 0f;
        var dist = MathF.Max(0f, hit.T - lift);

        if (normal.Y >= cosMaxSlope - 1e-4f)
            return (CharacterGroundState.OnGround, normal, gVel, dist);
        if (normal.Y > 0.05f)
            return (CharacterGroundState.OnSteepGround, normal, gVel, dist);
        return (CharacterGroundState.NotSupported, normal, gVel, dist);
    }

    public void Step(float dt, Vector3 gravity, List<CharacterStepResult> output)
    {
        output.Clear();
        if (_entries.Count == 0 || dt <= 0f) return;

        var ordered = _entries.Keys.ToArray();
        Array.Sort(ordered, static (a, b) => a.Raw.CompareTo(b.Raw));

        foreach (var entity in ordered)
        {
            var entry = _entries[entity];
            if (!entry.HasInput) continue;
            entry.HasInput = false;

            var desc = entry.Desc;
            var input = entry.Input;
            var planar = desc.IsPlanar;
            var radius = MathF.Max(0.01f, desc.Radius);
            var halfHeight = MathF.Max(0.01f, desc.HalfHeight);
            var capsule = new Capsule(radius, halfHeight * 2f);
            var cosMaxSlope = MathF.Cos(Math.Clamp(desc.MaxSlopeAngle, 0f, 1.56f));

            var effInputPos = planar ? new Vector3(input.Position.X, input.Position.Y, 0f) : input.Position;
            var teleport = (input.Flags & CharacterMoveFlags.Teleport) != 0 ||
                           !SameBits(effInputPos.X, entry.LastWrittenPos.X) ||
                           !SameBits(effInputPos.Y, entry.LastWrittenPos.Y) ||
                           (!planar && !SameBits(effInputPos.Z, entry.LastWrittenPos.Z));
            if (teleport)
            {
                entry.Position = effInputPos;
                if ((input.Flags & CharacterMoveFlags.Teleport) != 0) entry.Velocity = Vector3.Zero;
            }

            var pos = entry.Position;
            var (preState, preNormal, preGVel, _) = ProbeGround(entity, in desc, capsule, pos, cosMaxSlope, GroundProbeDistance);
            var wasGrounded = preState == CharacterGroundState.OnGround;
            var jumping = (input.Flags & CharacterMoveFlags.Jump) != 0;
            var gy = gravity.Y * input.GravityScale;

            float vy;
            if (jumping)
            {
                vy = input.DesiredVelocity.Y;
            }
            else if (wasGrounded && entry.Velocity.Y <= preGVel.Y + 0.05f && input.DesiredVelocity.Y <= 0f)
            {
                vy = preGVel.Y;
            }
            else
            {
                vy = entry.Velocity.Y + gy * dt;
            }

            var horizVel = new Vector3(
                input.DesiredVelocity.X + (wasGrounded ? preGVel.X : 0f),
                0f,
                planar ? 0f : input.DesiredVelocity.Z + (wasGrounded ? preGVel.Z : 0f));

            // Move horizontally with wall sliding and optional automatic stair stepping.
            var steppedUp = false;
            var remHoriz = horizVel * dt;
            for (var iter = 0; iter < MaxSlideIterations; iter++)
            {
                var dist = remHoriz.Length();
                if (dist <= 1e-5f) break;
                var dir = remHoriz / dist;
                var hit = SweepCapsule(entity, in desc, capsule, pos, dir, dist + SkinWidth);
                if (!hit.Hit)
                {
                    pos += remHoriz;
                    break;
                }

                var n = NormalizeHitNormal(hit.Normal, -dir, planar);
                if (hit.Collidable.Mobility == CollidableMobility.Dynamic && desc.MaxStrength > 0f)
                {
                    var pushForce = MathF.Min(desc.MaxStrength, MathF.Max(1f, desc.Mass * horizVel.Length()));
                    var bh = hit.Collidable.BodyHandle;
                    _owner.Simulation.Awakener.AwakenBody(bh);
                    _owner.Simulation.Bodies[bh].ApplyLinearImpulse(-n * (pushForce * dt));
                }

                // Attempt automatic stair step-up against steep low obstacles when grounded.
                if ((wasGrounded || preState == CharacterGroundState.OnSteepGround) && !jumping && input.StepUpHeight > 0f && n.Y < cosMaxSlope)
                {
                    if (TryStepUp(entity, in desc, capsule, pos, remHoriz, input.StepUpHeight, cosMaxSlope, out var steppedPos))
                    {
                        pos = steppedPos;
                        steppedUp = true;
                        vy = MathF.Max(0f, vy);
                        break;
                    }
                }

                var travel = MathF.Max(0f, hit.T - SkinWidth);
                pos += dir * travel;
                var leftover = dist - travel;
                if (leftover <= 1e-5f) break;

                if (n.Y >= cosMaxSlope)
                {
                    // Walk up walkable slope smoothly along the tangent plane.
                    var slide = remHoriz - n * Vector3.Dot(remHoriz, n);
                    var slideLen = slide.Length();
                    remHoriz = slideLen > 1e-6f ? slide * (leftover / slideLen) : Vector3.Zero;
                }
                else
                {
                    var flatN = new Vector3(n.X, 0f, planar ? 0f : n.Z);
                    var fnLen = flatN.Length();
                    if (fnLen > 1e-5f)
                    {
                        flatN /= fnLen;
                        remHoriz = (dir * leftover) - flatN * Vector3.Dot(dir * leftover, flatN);
                        horizVel -= flatN * Vector3.Dot(horizVel, flatN);
                    }
                    else
                    {
                        break;
                    }
                }
            }

            // Move vertically with landing / steep slope slide / ceiling stop.
            var vertDist = MathF.Abs(vy * dt);
            if (vertDist > 1e-5f)
            {
                var vDir = vy >= 0f ? Vector3.UnitY : -Vector3.UnitY;
                var vHit = SweepCapsule(entity, in desc, capsule, pos, vDir, vertDist + SkinWidth);
                if (!vHit.Hit)
                {
                    pos += vDir * vertDist;
                }
                else
                {
                    var travel = MathF.Max(0f, vHit.T - SkinWidth);
                    pos += vDir * travel;
                    var n = NormalizeHitNormal(vHit.Normal, -vDir, planar);
                    if (vy < 0f && n.Y >= cosMaxSlope - 1e-4f)
                    {
                        vy = _owner.Shared.GetCollidableLinearVelocity(vHit.Collidable).Y;
                    }
                    else if (vy < 0f && n.Y > 0.05f)
                    {
                        // Slide down steep slope.
                        var fullVel = new Vector3(horizVel.X, vy, horizVel.Z);
                        fullVel -= n * Vector3.Dot(fullVel, n);
                        var remT = (vertDist - travel) / MathF.Max(1e-4f, MathF.Abs(vy));
                        var slideDelta = new Vector3(fullVel.X, fullVel.Y, planar ? 0f : fullVel.Z) * remT;
                        var sLen = slideDelta.Length();
                        if (sLen > 1e-5f)
                        {
                            var sHit = SweepCapsule(entity, in desc, capsule, pos, slideDelta / sLen, sLen + SkinWidth);
                            pos += sHit.Hit ? (slideDelta / sLen) * MathF.Max(0f, sHit.T - SkinWidth) : slideDelta;
                        }
                        horizVel = new Vector3(fullVel.X, 0f, planar ? 0f : fullVel.Z);
                        vy = fullVel.Y;
                    }
                    else if (vy > 0f && n.Y < -0.5f)
                    {
                        vy = 0f;
                    }
                }
            }

            // Stick-to-floor snap when walking downhill.
            if (!steppedUp && !jumping && wasGrounded && vy <= 0.05f && input.StickToFloorDistance > 0f)
            {
                var snap = ProbeGround(entity, in desc, capsule, pos, cosMaxSlope, input.StickToFloorDistance);
                if (snap.State == CharacterGroundState.OnGround && snap.Distance > SkinWidth && snap.Distance <= input.StickToFloorDistance)
                {
                    pos.Y -= MathF.Max(0f, snap.Distance - SkinWidth);
                }
            }

            if (planar) pos.Z = 0f;

            var (postState, postNormal, postGVel, _) = ProbeGround(entity, in desc, capsule, pos, cosMaxSlope, GroundProbeDistance);
            if (jumping && vy > 0.05f)
            {
                postState = CharacterGroundState.InAir;
                postNormal = Vector3.Zero;
                postGVel = Vector3.Zero;
            }
            else if (postState == CharacterGroundState.OnSteepGround && preState == CharacterGroundState.OnSteepGround)
            {
                // Preserve contact normal if already sliding on steep slope.
                if (postNormal == Vector3.Zero) postNormal = preNormal;
            }

            var outVel = new Vector3(horizVel.X, vy, planar ? 0f : horizVel.Z);
            entry.Position = pos;
            entry.LastWrittenPos = pos;
            entry.Velocity = outVel;
            entry.GroundState = postState;
            entry.GroundNormal = postNormal;
            entry.GroundVelocity = postGVel;

            output.Add(new CharacterStepResult(
                entity,
                planar,
                new Vector3(pos.X, pos.Y, planar ? input.Position.Z : pos.Z),
                outVel,
                postState,
                postNormal,
                postGVel));
        }
    }

    private bool TryStepUp(
        Entity self,
        in CharacterDesc desc,
        Capsule capsule,
        Vector3 start,
        Vector3 horizDelta,
        float stepUpHeight,
        float cosMaxSlope,
        out Vector3 steppedPos)
    {
        steppedPos = start;
        var upHit = SweepCapsule(self, in desc, capsule, start, Vector3.UnitY, stepUpHeight + SkinWidth);
        var actualUp = upHit.Hit ? MathF.Max(0f, upHit.T - SkinWidth) : stepUpHeight;
        if (actualUp < 0.02f) return false;

        var raised = start + new Vector3(0f, actualUp, 0f);
        var dist = horizDelta.Length();
        if (dist <= 1e-5f) return false;
        var dir = horizDelta / dist;

        var fwdHit = SweepCapsule(self, in desc, capsule, raised, dir, dist + SkinWidth);
        var fwdTravel = fwdHit.Hit ? MathF.Max(0f, fwdHit.T - SkinWidth) : dist;
        if (fwdTravel < dist * 0.25f) return false;

        var ahead = raised + dir * fwdTravel;
        var downHit = SweepCapsule(self, in desc, capsule, ahead, -Vector3.UnitY, actualUp + SkinWidth * 2f);
        if (!downHit.Hit || downHit.AtZeroT) return false;
        var downNormal = NormalizeHitNormal(downHit.Normal, Vector3.UnitY, desc.IsPlanar);
        var landedY = ahead.Y - MathF.Max(0f, downHit.T - SkinWidth);
        if (downNormal.Y < cosMaxSlope - 1e-4f)
        {
            // A capsule's bottom hemisphere contacting a sharp step lip yields a tilted edge normal;
            // confirm the step tread just ahead at the raised height is actually walkable and lift to tread height.
            var treadProbeDist = MathF.Max(fwdTravel, desc.Radius + 0.05f);
            var treadFwd = SweepCapsule(self, in desc, capsule, raised, dir, treadProbeDist + SkinWidth);
            var treadX = treadFwd.Hit ? MathF.Max(0f, treadFwd.T - SkinWidth) : treadProbeDist;
            if (treadX <= fwdTravel) return false;
            var treadDown = SweepCapsule(self, in desc, capsule, raised + dir * treadX, -Vector3.UnitY, actualUp + SkinWidth * 2f);
            if (!treadDown.Hit || treadDown.AtZeroT) return false;
            var treadNormal = NormalizeHitNormal(treadDown.Normal, Vector3.UnitY, desc.IsPlanar);
            if (treadNormal.Y < cosMaxSlope - 1e-4f) return false;
            landedY = MathF.Max(landedY, raised.Y - MathF.Max(0f, treadDown.T - SkinWidth));
        }

        if (landedY <= start.Y + 1e-3f) return false;

        steppedPos = new Vector3(ahead.X, landedY, desc.IsPlanar ? 0f : ahead.Z);
        return true;
    }

    private static Vector3 NormalizeHitNormal(Vector3 raw, Vector3 fallback, bool planar)
    {
        var n = raw.LengthSquared() > 1e-8f ? raw : fallback;
        if (planar) n.Z = 0f;
        var len = n.Length();
        if (len <= 1e-6f) return fallback;
        n /= len;
        if (Vector3.Dot(n, fallback) < 0f) n = -n;
        return n;
    }

    public void Clear() => _entries.Clear();
}
