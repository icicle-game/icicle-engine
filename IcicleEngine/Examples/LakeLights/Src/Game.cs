using System;
using System.Numerics;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Net;
using Icicle.Render;

#region input
/// <summary>What one player does in a tick. This is all that goes to the others.</summary>
[IcicleInput("lake.Pad")]
public partial struct Pad
{
    [IcicleField(Min = -1, Max = 1)]
    public float X;
    [IcicleField(Min = -1, Max = 1)]
    public float Z;
    /// <summary>Draws the string in.</summary>
    public bool Pull;
    /// <summary>Begins, or begins again.</summary>
    public bool Go;
}
#endregion

/// <summary>Who can hold an end of the string: a player on skates, or as player 0 the lantern.</summary>
[IcicleComponent("lake.Skater")]
public partial struct Skater
{
    public uint Player;
    public Vector3 Speed;
    [IcicleField(Unit = "rad")]
    public float Heading;
    /// <summary>How far the legs have swung.</summary>
    [IcicleField(Unit = "rad")]
    public float Stride;
}

/// <summary>The body of a skater, which leans, or a leg, which swings.</summary>
[IcicleComponent("lake.Limb")]
public partial struct Limb
{
    public Entity Skater;
    /// <summary>-1 for the left leg, 1 for the right one, 0 for the body.</summary>
    public float Side;
}

/// <summary>The string between the two who hold it.</summary>
[IcicleResource("lake.Rope")]
public partial struct Rope
{
    public Vector3 From;
    public Vector3 To;
    [IcicleField(Unit = "m")]
    public float Length = 6.5f;
    /// <summary>How long it stays dark.</summary>
    [IcicleField(Unit = "s")]
    public float Dark;
}

/// <summary>A lamp on the string.</summary>
[IcicleComponent("lake.Bead")]
public partial struct Bead
{
    /// <summary>Counted from the one who holds the first end.</summary>
    public uint Place;
    public Vector3 Before;
}

/// <summary>Shines with the lamp of the string that is at the same place.</summary>
[IcicleComponent("lake.StringLight")]
public partial struct StringLight
{
    public uint Place;
}

/// <summary>What is lit or dark.</summary>
[IcicleComponent("lake.Bulb")]
public partial struct Bulb
{
    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle Lit;
    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle Dark;
    public bool On;
}

/// <summary>A lamp on the tree. The spark that was caught as that many lights it, and all of them the last one, the star.</summary>
[IcicleComponent("lake.TreeBulb")]
public partial struct TreeBulb
{
    public uint Number;
}

/// <summary>Shines the more, the more of the tree is lit.</summary>
[IcicleComponent("lake.TreeLight")]
public partial struct TreeLight;

/// <summary>Drifts over the ice until the string touches it, and then flies to the tree.</summary>
[IcicleComponent("lake.Spark")]
public partial struct Spark
{
    [IcicleField(Unit = "rad")]
    public float Heading;
    [IcicleField(Unit = "rad")]
    public float Phase;
    /// <summary>From 0 to 1 while it appears.</summary>
    public float Grown = 1f;
    /// <summary>From 0 to 1 on its way to the tree.</summary>
    public float Flight;
    public Vector3 From;
    public Vector3 To;
    public uint Number;
}

/// <summary>Drifts over the ice, and puts out the string when that touches it.</summary>
[IcicleComponent("lake.Frost")]
public partial struct Frost
{
    [IcicleField(Unit = "rad")]
    public float Heading;
    /// <summary>How long until it comes back.</summary>
    [IcicleField(Unit = "s")]
    public float Away;
}

[IcicleComponent("lake.Sounds")]
public partial struct Sounds
{
    [IcicleField(AssetKind = "icicle.audio")]
    public AssetHandle Chime;
    [IcicleField(AssetKind = "icicle.audio")]
    public AssetHandle Crack;
    [IcicleField(AssetKind = "icicle.audio")]
    public AssetHandle Done;
}

public enum Phase : uint
{
    /// <summary>Until two are here, or one wants to begin.</summary>
    Open,
    Ready,
    Playing,
    Done,
}

[IcicleResource("lake.Round")]
public partial struct Round
{
    public Phase Phase;
    /// <summary>How long the Phase still lasts.</summary>
    [IcicleField(Unit = "s")]
    public float Left;
    public uint Caught;
    public uint Lit;
}

/// <summary>
/// Two skate on a lake with a string of lights between them. Every spark that it sweeps up lights a lamp on the tree. Played alone, or
/// when the other one leaves, a lantern holds the other end.
/// </summary>
public static class Game
{
    public const int Lights = 60;
    private const int Beads = 27;
    private const float Reach = 0.5f;
    /// <summary>Half of the ice from side to side, and from the front to the back.</summary>
    private static readonly Vector3 Ice = new(11.2f, 1, 7.7f);

    /// <summary>Up a scale of five notes and down again.</summary>
    private static readonly float[] Notes = [1f, 1.122f, 1.26f, 1.498f, 1.682f, 2f, 2.245f, 2f, 1.682f, 1.498f, 1.26f, 1.122f];

    #region keys
    private static readonly IRegistrable Keys = PlayerInput.Define("lake.keys", static (ref Pad pad, InputStateStore input, Menu menu) =>
    {
        var (x, z) = input.Axis2d("skate");
        pad = new() { X = (float)x, Z = (float)z, Pull = input.IsPressed("pull"), Go = menu.TakeGo() || input.IsPressed("go") };
    });
    #endregion

    private static readonly SystemDefinition RoundSystem = SystemDefinition.Define(
        "lake.round",
        on: CoreSchedules.Update,
        run: static (Players<Pad> players, TimeData time, ResMut<Round> round, MessageWriter<PlaySound> sounds, Query<Sounds> all, Query<TreeBulb, Mut<Bulb>> bulbs) =>
        {
            var go = false;
            foreach (var player in players.Here) go |= players[player].Go && !players.Before(player).Go;
            var now = round.Value;
            now.Left = Math.Max(0, now.Left - time.Dt);
            switch (now.Phase)
            {
                case Phase.Open when go || players.Here.Count >= 2:
                case Phase.Done when go:
                    now = new() { Phase = Phase.Ready, Left = 3 };
                    break;
                case Phase.Ready when now.Left == 0:
                    now = new() { Phase = Phase.Playing, Left = players.Here.Count >= 2 ? 100 : 150 };
                    break;
                case Phase.Playing when now.Left == 0 || now.Lit == Lights:
                    now.Phase = Phase.Done;
                    foreach (Sounds sound in all) sounds.Write(new PlaySound(sound.Done) { Gain = now.Lit == Lights ? 0.9f : 0.4f });
                    break;
            }
            round.Value = now;
            foreach (var (bulb, light) in bulbs)
            {
                // The others go on when their spark arrives.
                var on = bulb.Number == Lights ? now.Lit == Lights : light.Value.On && now.Phase != Phase.Ready;
                if (on != light.Value.On) light.Value = light.Value with { On = on };
            }
        });

    #region hold
    /// <summary>Two hold the string at all times. The lantern takes over from a player who leaves, at the same place, and gives it to one who comes.</summary>
    private static readonly SystemDefinition HoldSystem = SystemDefinition.Define(
        "lake.hold",
        on: CoreSchedules.Update,
        run: static (Players<Pad> players, Query<Mut<Skater>, Mut<Transform>, Mut<Visibility>> skaters) =>
        {
            var (one, two) = (players.Here.Contains(1), players.Here.Contains(2));
            bool Holds(uint player) => player switch { 1 => one || !two, 2 => two, _ => !(one && two) };

            Vector3? left = null;
            foreach (var (skater, at, shown) in skaters)
            {
                if (Holds(skater.Value.Player) || shown.Value.Mode == VisibilityMode.Hidden) continue;
                left = at.Value.Translation;
                shown.Value = new Visibility { Mode = VisibilityMode.Hidden };
            }
            foreach (var (skater, at, shown) in skaters)
            {
                if (!Holds(skater.Value.Player) || shown.Value.Mode != VisibilityMode.Hidden) continue;
                at.Value = at.Value with { Translation = left ?? at.Value.Translation };
                skater.Value = skater.Value with { Speed = default };
                shown.Value = new Visibility();
            }
        });
    #endregion

    private static readonly SystemDefinition SkateSystem = SystemDefinition.Define(
        "lake.skate",
        on: CoreSchedules.Update,
        after: ["lake.hold"],
        run: static (Players<Pad> players, TimeData time, ResMut<Rope> rope, Query<Mut<Skater>, Mut<Transform>, Visibility> skaters) =>
        {
            Span<Entity> ends = stackalloc Entity[2];
            var held = 0;
            var pull = false;
            foreach (var (entity, skater, _, shown) in skaters)
            {
                if (shown.Mode == VisibilityMode.Hidden || held == 2) continue;
                ends[held++] = entity;
                pull |= players[skater.Value.Player].Pull;
            }
            if (held < 2) return;
            var dt = time.Dt;
            var now = rope.Value;
            now.Length += Math.Clamp((pull ? 2.4f : 6.5f) - now.Length, -5 * dt, 5 * dt);
            skaters.TryGet(ends[0], out var a, out var atA, out _);
            skaters.TryGet(ends[1], out var b, out var atB, out _);
            var way = atB.Value.Translation - atA.Value.Translation;
            var far = Math.Max(way.Length(), 0.01f);
            way /= far;
            // Pulled tight, it draws both together, and keeps them from getting further apart.
            var apart = Vector3.Dot(b.Value.Speed - a.Value.Speed, way);
            var tight = far > now.Length ? (far - now.Length) * 40 + Math.Max(0, apart) * 8 : far < 0.9f ? (far - 0.9f) * 60 : 0;
            var speedA = a.Value.Speed + (Push(a.Value, b.Value.Speed, way, far) + way * tight) * dt;
            var speedB = b.Value.Speed + (Push(b.Value, a.Value.Speed, -way, far) - way * tight) * dt;
            a.Value = Glide(a.Value, atA, speedA, dt);
            b.Value = Glide(b.Value, atB, speedB, dt);
            now.From = Hand(atA.Value, a.Value);
            now.To = Hand(atB.Value, b.Value);
            now.Dark = Math.Max(0, now.Dark - dt);
            rope.Value = now;

            Vector3 Push(in Skater skater, Vector3 speedOfOther, Vector3 toOther, float far)
            {
                if (skater.Player != 0) return new Vector3(players[skater.Player].X, 0, players[skater.Player].Z) * 9;
                // The lantern goes round the one who skates, as fast as that one, and so does nothing alone.
                var round = new Vector3(toOther.Z, 0, -toOther.X) * Math.Min(4.5f, speedOfOther.Length()) + toOther * (far - now.Length * 0.9f) * 3;
                return (round - skater.Speed) * 3;
            }
        });

    private static Skater Glide(Skater skater, Mut<Transform> at, Vector3 speed, float dt)
    {
        speed -= speed * 0.9f * dt;
        var place = at.Value.Translation + speed * dt;
        var edge = (place / Ice).Length();
        if (edge > 1)
        {
            place /= edge;
            var outward = Vector3.Normalize(place / (Ice * Ice));
            speed -= outward * Math.Max(0, Vector3.Dot(speed, outward)) * 1.5f;
        }
        var fast = speed.Length();
        if (fast > 0.3f)
        {
            var turn = MathF.IEEERemainder(SimMath.Atan2(-speed.X, -speed.Z) - skater.Heading, MathF.Tau);
            skater.Heading += turn * Math.Min(1, 7 * dt);
        }
        skater.Speed = speed;
        skater.Stride += fast * 1.5f * dt;
        at.Value = at.Value with { Translation = place, Rotation = SimMath.AxisAngle(Vector3.UnitY, skater.Heading) };
        return skater;
    }

    private static Vector3 Hand(in Transform at, in Skater skater) =>
        at.Translation + Vector3.Transform(skater.Player == 0 ? new(0, 0.75f, 0) : new(0, 0.8f, -0.36f), at.Rotation);

    /// <summary>The lamps follow the hands, each no further from the next one than the string lets it.</summary>
    private static readonly SystemDefinition RopeSystem = SystemDefinition.Define(
        "lake.rope",
        on: CoreSchedules.Update,
        after: ["lake.skate"],
        run: static (Rope rope, Query<Mut<Bead>, Mut<Transform>, Mut<Bulb>> beads) =>
        {
            Span<Vector3> places = stackalloc Vector3[Beads + 2];
            var flat = new Vector3(1, 0, 1);
            (places[0], places[^1]) = (rope.From * flat, rope.To * flat);
            foreach (var (bead, at, bulb) in beads)
            {
                var place = at.Value.Translation * flat;
                places[(int)bead.Value.Place + 1] = place + (place - bead.Value.Before) * 0.97f;
                bead.Value = bead.Value with { Before = place };
                if (bulb.Value.On != (rope.Dark == 0)) bulb.Value = bulb.Value with { On = rope.Dark == 0 };
            }
            var part = rope.Length / (Beads + 1);
            for (var times = 0; times < 16; times++)
            {
                for (var i = 0; i <= Beads; i++)
                {
                    var way = places[i + 1] - places[i];
                    var far = way.Length();
                    if (far <= part) continue;
                    way *= (far - part) / far;
                    if (i > 0) places[i] += way * (i == Beads ? 1 : 0.5f);
                    if (i < Beads) places[i + 1] -= way * (i == 0 ? 1 : 0.5f);
                }
            }
            var sag = 0.15f + 0.4f * Math.Clamp(1 - Vector3.Distance(places[0], places[^1]) / rope.Length, 0, 1);
            foreach (var (bead, at, _) in beads)
            {
                var t = (bead.Value.Place + 1f) / (Beads + 1);
                var height = rope.From.Y + (rope.To.Y - rope.From.Y) * t - 4 * sag * t * (1 - t);
                at.Value = at.Value with { Translation = places[(int)bead.Value.Place + 1] + Vector3.UnitY * height };
            }
        });

    private static readonly SystemDefinition SparkSystem = SystemDefinition.Define(
        "lake.sparks",
        on: CoreSchedules.Update,
        after: ["lake.rope", "lake.round"],
        run: static (Rng random, TimeData time, Rope rope, ResMut<Round> round, MessageWriter<PlaySound> sounds, Query<Sounds> all,
            Query<Mut<Spark>, Mut<Transform>> sparks, Query<Transform, With<Bead>> beads, Query<TreeBulb, Transform, Mut<Bulb>> bulbs) =>
        {
            foreach (var (row, at) in sparks)
            {
                var spark = row.Value;
                var place = at.Value.Translation;
                if (spark.Flight > 0)
                {
                    spark.Flight += time.Dt / 0.9f;
                    var t = Math.Min(1, spark.Flight);
                    place = spark.From + (spark.To - spark.From) * (t * t * (3 - 2 * t)) + Vector3.UnitY * (10 * t * (1 - t));
                    if (spark.Flight >= 1)
                    {
                        // One that was on its way when a new round began counts no more.
                        if (round.Value.Phase != Phase.Ready)
                        {
                            foreach (var (bulb, _, light) in bulbs) if (bulb.Number == spark.Number) light.Value = light.Value with { On = true };
                            round.Value = round.Value with { Lit = round.Value.Lit + 1 };
                        }
                        (spark.Flight, spark.Grown, place) = (0, 0, SomewhereOnTheIce(random));
                    }
                }
                else
                {
                    spark.Heading += SimMath.Sin(spark.Phase + time.Elapsed * 0.9f) * 1.4f * time.Dt;
                    place = Drift(place, ref spark.Heading, 0.8f * time.Dt) with { Y = 0.6f + 0.12f * SimMath.Sin(spark.Phase + time.Elapsed * 2.2f) };
                    spark.Grown = Math.Min(1, spark.Grown + time.Dt);
                    if (round.Value is { Phase: Phase.Playing, Caught: < Lights } && rope.Dark == 0 && spark.Grown == 1 && Touches(beads, place, Reach))
                    {
                        (spark.Number, spark.From, spark.Flight) = (round.Value.Caught, place, 0.001f);
                        foreach (var (bulb, there, _) in bulbs) if (bulb.Number == spark.Number) spark.To = there.Translation;
                        round.Value = round.Value with { Caught = round.Value.Caught + 1 };
                        foreach (Sounds sound in all) sounds.Write(new PlaySound(sound.Chime) { Gain = 0.5f, Pitch = Notes[(int)spark.Number % Notes.Length] });
                    }
                }
                row.Value = spark;
                at.Value = at.Value with
                {
                    Translation = place,
                    Rotation = SimMath.AxisAngle(Vector3.UnitY, time.Elapsed * 1.5f + spark.Phase),
                    Scale = new Vector3(0.24f * spark.Grown * (1 - 0.6f * Math.Min(1, spark.Flight))),
                };
            }
        });

    private static readonly SystemDefinition FrostSystem = SystemDefinition.Define(
        "lake.frost",
        on: CoreSchedules.Update,
        after: ["lake.rope", "lake.round"],
        run: static (Rng random, TimeData time, Round round, ResMut<Rope> rope, MessageWriter<PlaySound> sounds, Query<Sounds> all,
            Query<Mut<Frost>, Mut<Transform>> frosts, Query<Transform, With<Bead>> beads) =>
        {
            foreach (var (row, at) in frosts)
            {
                var frost = row.Value;
                var place = at.Value.Translation;
                var size = Math.Min(0.9f, at.Value.Scale.X + 1.5f * time.Dt);
                if (frost.Away > 0)
                {
                    frost.Away -= time.Dt;
                    size = 0;
                    if (frost.Away <= 0) place = SomewhereOnTheIce(random);
                }
                else
                {
                    frost.Heading += 0.25f * time.Dt;
                    place = Drift(place, ref frost.Heading, 0.9f * time.Dt);
                    if (round.Phase == Phase.Playing && rope.Value.Dark == 0 && size == 0.9f && Touches(beads, place, 0.65f))
                    {
                        frost.Away = 3;
                        rope.Value = rope.Value with { Dark = 2.5f };
                        foreach (Sounds sound in all) sounds.Write(new PlaySound(sound.Crack) { Gain = 0.8f });
                    }
                }
                row.Value = frost;
                at.Value = at.Value with { Translation = place with { Y = 0.05f }, Rotation = SimMath.AxisAngle(Vector3.UnitY, time.Elapsed * 0.5f), Scale = new Vector3(size) };
            }
        });

    private static bool Touches(Query<Transform, With<Bead>> beads, Vector3 place, float reach)
    {
        foreach (var (bead, _) in beads)
        {
            var way = (bead.Translation - place) with { Y = 0 };
            if (way.LengthSquared() < reach * reach) return true;
        }
        return false;
    }

    private static Vector3 SomewhereOnTheIce(Rng random)
    {
        var (angle, far) = (random.Range(0f, MathF.Tau), MathF.Sqrt(random.Range(0.02f, 0.75f)));
        return new Vector3(SimMath.Cos(angle), 0, SimMath.Sin(angle)) * far * Ice;
    }

    /// <summary>A step ahead, and back to the middle from the edge.</summary>
    private static Vector3 Drift(Vector3 place, ref float heading, float step)
    {
        if ((place * new Vector3(1, 0, 1) / Ice).Length() > 0.9f) heading = SimMath.Atan2(-place.Z, -place.X);
        return place + new Vector3(SimMath.Cos(heading), 0, SimMath.Sin(heading)) * step;
    }

    private static readonly SystemDefinition LimbSystem = SystemDefinition.Define(
        "lake.limbs",
        on: CoreSchedules.Update,
        after: ["lake.skate"],
        run: static (Query<Skater> skaters, Query<Limb, Mut<Transform>> limbs) =>
        {
            foreach (var (limb, at) in limbs)
            {
                if (!skaters.TryGet(limb.Skater, out var skater)) continue;
                var fast = Math.Min(1, skater.Speed.Length() / 6);
                var angle = limb.Side == 0 ? -0.3f * fast : 0.6f * fast * SimMath.Sin(skater.Stride) * limb.Side;
                var outward = limb.Side == 0 ? 0.08f * fast * SimMath.Sin(skater.Stride) : 0.16f * fast * limb.Side;
                at.Value = at.Value with { Rotation = SimMath.AxisAngle(Vector3.UnitZ, outward) * SimMath.AxisAngle(Vector3.UnitX, angle) };
            }
        });

    private static readonly SystemDefinition LightSystem = SystemDefinition.Define(
        "lake.lights",
        on: CoreSchedules.Update,
        after: ["lake.sparks", "lake.frost"],
        run: static (Rope rope, Round round, TimeData time, Query<Bulb, Mut<MeshRenderer>> bulbs, Query<Bead, Transform> beads,
            Query<Mut<PointLight>, Mut<Transform>, Opt<StringLight>, Opt<TreeLight>> lights) =>
        {
            foreach (var (bulb, shown) in bulbs)
            {
                var material = bulb.On ? bulb.Lit : bulb.Dark;
                if (shown.Value.Material != material) shown.Value = shown.Value with { Material = material };
            }
            foreach (var (light, at, onString, onTree) in lights)
            {
                if (!onString.TryGet(out var place) && !onTree.HasValue) continue;
                var wanted = onTree.HasValue ? 70f * round.Lit / Lights : rope.Dark == 0 ? 6 : 0;
                light.Value = light.Value with { Intensity = light.Value.Intensity + (wanted - light.Value.Intensity) * Math.Min(1, 6 * time.Dt) };
                if (onTree.HasValue) continue;
                foreach (var (bead, there) in beads) if (bead.Place == place.Place) at.Value = at.Value with { Translation = there.Translation + Vector3.UnitY * 0.25f };
            }
        });

    #region camera
    /// <summary>Each player has a camera in the World, which goes along with the skater a little.</summary>
    private static readonly SystemDefinition CameraSystem = SystemDefinition.Define(
        "lake.camera",
        on: CoreSchedules.Update,
        after: ["lake.skate"],
        run: static (TimeData time, Query<Camera, Mut<Transform>> cameras, Query<Skater, Transform> skaters) =>
        {
            foreach (var (camera, at) in cameras)
            foreach (var (skater, there) in skaters)
            {
                if (skater.Player == 0 || skater.Player != camera.Player) continue;
                var wanted = new Vector3(0.35f * there.Translation.X, 13, 17 + 0.25f * there.Translation.Z);
                at.Value = at.Value with { Translation = at.Value.Translation + (wanted - at.Value.Translation) * Math.Min(1, 2.5f * time.Dt) };
            }
        });
    #endregion

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "lake",
        register:
        [
            Skater.Definition, Limb.Definition, Rope.Definition, Bead.Definition, StringLight.Definition, Bulb.Definition, TreeBulb.Definition,
            TreeLight.Definition, Spark.Definition, Frost.Definition, Sounds.Definition, Round.Definition, Menu.Definition,
            Keys, RoundSystem, HoldSystem, SkateSystem, RopeSystem, SparkSystem, FrostSystem, LimbSystem, LightSystem, CameraSystem, Menu.ShowSystem,
        ],
        start: static async (ctx, _, _) =>
        {
            var actions = ctx.World.Resource<InputActionsStore>();
            actions.Bind("skate.x", [new KeyBinding("KeyD"), new KeyBinding("ArrowRight"), new KeyBinding("KeyA", -1), new KeyBinding("ArrowLeft", -1), new GamepadAxisBinding(GamepadAxis.LeftX)]);
            actions.Bind("skate.z", [new KeyBinding("KeyS"), new KeyBinding("ArrowDown"), new KeyBinding("KeyW", -1), new KeyBinding("ArrowUp", -1), new GamepadAxisBinding(GamepadAxis.LeftY)]);
            actions.BindAxis2d("skate", new Axis2dBinding("skate.x", "skate.z"));
            actions.Bind("pull", [new KeyBinding("Space"), new GamepadButtonBinding(GamepadButton.A)]);
            actions.Bind("leave", [new KeyBinding("Escape"), new GamepadButtonBinding(GamepadButton.Back)]);
            actions.Bind("go", [new KeyBinding("Enter"), new GamepadButtonBinding(GamepadButton.Start)]);
            ctx.World.SetResource(await Menu.LoadAsync(ctx.World));
        });
}
