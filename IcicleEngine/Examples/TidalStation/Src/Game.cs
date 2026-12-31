using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render;

/// <summary>The boot recordings of each surface: four takes, each of the left foot and then the right.</summary>
[IcicleComponent("tide.Footsteps")]
public partial struct Footsteps
{
    [IcicleField(AssetKind = "icicle.audio")] public InlineArray8<AssetHandle> Concrete;
    [IcicleField(AssetKind = "icicle.audio")] public InlineArray8<AssetHandle> Steel;
}

/// <summary>The textures that the station's own shader draws with.</summary>
[IcicleComponent("tide.Displays")]
public partial struct Displays
{
    [IcicleField(AssetKind = "icicle.texture")] public AssetHandle Atlas;
    [IcicleField(AssetKind = "icicle.texture")] public AssetHandle Rock;
    [IcicleField(AssetKind = "icicle.texture")] public AssetHandle Branches;
}

/// <summary>Turns with the machine <see cref="Unit"/>, counted from 0.</summary>
[IcicleComponent("tide.Rotor")]
public partial struct Rotor
{
    public uint Unit;
    public Vector3 Axis;
}

/// <summary>Where the visitor is, what the machines do and whether the menu is open: all that the next Step goes by.</summary>
[IcicleResource("tide.Visit")]
public partial struct Visit
{
    /// <summary>Seconds since the visit began, those in the menu included.</summary>
    [IcicleField(Unit = "s")] public double Time;
    [IcicleField(Unit = "m")] public Vector3 Eye = new(0, 1.68f, 32);
    [IcicleField(Unit = "rad")] public float Yaw;
    [IcicleField(Unit = "rad")] public float Pitch = .11f;

    /// <summary>How far through a stride the visitor is, which sways the eyes up and down.</summary>
    [IcicleField(Unit = "rad")] public float Stride;

    /// <summary>The height of the eyes without the sway and a jump, lower in a crouch.</summary>
    [IcicleField(Unit = "m")] public float Height = 1.68f;

    /// <summary>How far a jump has taken the feet off the ground, and how fast it goes on.</summary>
    [IcicleField(Unit = "m")] public float Lift;
    [IcicleField(Unit = "m/s")] public float Rise;

    /// <summary>Whether the mouse turns the view.</summary>
    public bool Looking;
    public bool Touring;
    [IcicleField(Unit = "s")] public double TourTime;
    public bool InMenu;

    /// <summary>One bit for each machine that is switched on.</summary>
    public uint Running = 63;

    /// <summary>How fast each machine turns, from 0 to 1, and how far it has turned.</summary>
    public InlineArray6<float> Speeds;
    [IcicleField(Unit = "rad")] public InlineArray6<float> Angles;
}

public static class Game
{
    public static IPlugin CreatePlugin() => new PluginDefinition("tide",
        register:
        [
            Visit.Definition, Hearing.Definition, Choices.Definition, Visitor.Definition, Rotor.Definition, Displays.Definition, Footsteps.Definition,
            new RenderFeatureEntry("tide.render", ctx => new StationView(ctx.World, ctx.Session.Device)),
            new RenderPathEntry(new RenderPath("tide.station", ["tide.render"],
                new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["scenePath"] = "tide.scene", ["inspectionPath"] = "icicle.forwardPlus",
                })),
            new RenderPathEntry(new RenderPath("tide.scene",
                ["icicle.cull", "icicle.prepass", "tide.render", "icicle.grid", "icicle.highlight", "icicle.debug_draw"])),
            // It takes the World because the visitor spawns and despawns the sounds and the menu.
            SystemDefinition.Define("tide.walk", on: CoreSchedules.Update, pinned: true,
                run: static (World _, Visitor visitor, Query<Rotor, Mut<Transform>> rotors, Query<Mut<Transform>, With<Camera>, With<Footsteps>> eyes) =>
                {
                    var visit = visitor.Step();
                    ReadOnlySpan<float> angles = visit.Angles;
                    foreach (var (rotor, transform) in rotors)
                    {
                        if (rotor.Unit >= angles.Length) continue;
                        transform.Value = transform.Value with { Rotation = SimMath.AxisAngle(rotor.Axis, angles[(int)rotor.Unit]) };
                    }
                    foreach (var (transform, _, _) in eyes) transform.Value = new(visit.Eye, SimMath.YawPitchRoll(visit.Yaw, visit.Pitch, 0));
                }),
            InspectionMethodDefinition.DefineSync("tide.status", "Inspect the visitor and the station.",
                InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(),
                (_, ctx) => ctx.App.World.Resource<Visitor>().Status()),
        ],
        start: async (ctx, _, _) =>
        {
            var visitor = new Visitor(ctx.World);
            ctx.World.SetResource(visitor);
            var visit = new Visit();
            ((Span<float>)visit.Speeds).Fill(1);
            ctx.World.SetResource(visit);
            ctx.World.SetResource(new Hearing());
            await visitor.Graphics.LoadAsync();
        },
        dispose: (ctx, _) => ctx.World.Resource<Visitor>().DisposeAsync());
}

/// <summary>Moves the <see cref="Visit"/> on, and has what is only seen and heard of it.</summary>
internal sealed class Visitor(World world) : IResource<Visitor>, IAsyncDisposable
{
    public static ResourceDefinition<Visitor> Definition { get; } = ResourceDefinition.DefineObject<Visitor>("tide.Visitor", state: false);

    private static readonly Vector3 Entrance = new(0, 1.68f, 32);
    private readonly Soundscape _sounds = new(world);
    private readonly GameClock _clock = world.Resource<GameClock>();
    private readonly InputStateStore _input = world.Resource<InputStateStore>();
    private readonly InputFrameStore _frame = world.Resource<InputFrameStore>();
    // The Visit of the Step that runs.
    private Visit _now;
    private static readonly string[] Bookmarks =
        ["Digit1", "Digit2", "Digit3", "Digit4", "Digit5", "Digit6", "Digit7", "Digit8", "Digit9", "Digit0"];
    public GraphicsMenu Graphics { get; } = new(world);
    public bool Indirect => Graphics.Enabled(Effect.Indirect);
    // A minute of load history at two samples per second, one row per machine.
    internal readonly float[] History = new float[6 * 124];
    private int _coasting, _sample = -1;
    private static float Load(int unit, float t) => .67f + .08f * SimMath.Sin(.33f*t + unit*2.6f)
        + .056f * SimMath.Sin(1.7f*t + unit) + .032f * SimMath.Sin(4.1f*t + unit*1.8f);
    public bool ShowFps => Graphics.Enabled(Effect.Fps);

    public JsonObject Status()
    {
        var now = world.Resource<Visit>();
        var heard = world.Resource<Hearing>();
        return new()
        {
            ["gi"] = Indirect,
            ["menu"] = Graphics.Open,
            ["ecsPreference"] = Graphics.ThreadPreference,
            ["aa"] = Graphics.Now.Antialiasing switch { 0 => "off", 1 => "spatial", _ => "temporal" },
            ["ao"] = Graphics.Enabled(Effect.Occlusion),
            ["reflections"] = Graphics.Enabled(Effect.Reflections),
            ["waterReflections"] = Graphics.Enabled(Effect.Water),
            ["shafts"] = Graphics.Enabled(Effect.Shafts),
            ["bloom"] = Graphics.Enabled(Effect.Bloom),
            ["coasting"] = _coasting,
            ["tourClear"] = Tour.Clear(),
            ["fpsVisible"] = ShowFps,
            ["footfalls"] = heard.Footfalls,
            ["surface"] = heard.Footfalls == 0 ? "" : heard.OnSteel ? "steel" : "concrete",
            ["ambience"] = _sounds.Layers,
            ["running"] = BitOperations.PopCount(now.Running),
            ["zone"] = Layout.Zone(now.Eye), ["tour"] = now.Touring, ["atStart"] = Vector3.Distance(now.Eye, Entrance) < .001f,
            ["x"] = now.Eye.X, ["y"] = now.Eye.Y, ["z"] = now.Eye.Z,
        };
    }

    private void Lock(bool value)
    {
        if (value == _now.Looking) return;
        _now.Looking = value;
        _frame.HostInput?.SetPointerLock("main", value);
    }

    public async ValueTask DisposeAsync()
    {
        Lock(false);
        _sounds.Dispose();
        await Graphics.DisposeAsync();
    }

    private bool Move(float dt)
    {
        if (Graphics.HandleInput(_input, _frame, dt, ref _now.InMenu))
        {
            Lock(false);
            return false;
        }
        var touch = Graphics.Touch;
        bool reset = false;
        for (int i = 0; i < Bookmarks.Length; i++)
        {
            if (touch.Bookmark != i && !_input.IsKeyJustPressed(Bookmarks[i]) && !(i == 0 && _input.IsKeyJustPressed("KeyR"))) continue;
            _now.Touring = false;
            reset = true;
            (_now.Eye, _now.Yaw, _now.Pitch) = Layout.Views[i];
            _now.Height = Entrance.Y;
            _now.Rise = _now.Lift = _now.Stride = 0;
        }
        if (_input.IsKeyJustPressed("KeyT") || touch.Tour)
        {
            reset = true;
            _now.Touring = !_now.Touring;
            _now.TourTime = 0;
            _now.Rise = _now.Lift = _now.Stride = 0;
            _now.Height = Entrance.Y;
            if (!_now.Touring && !Layout.Walkable(_now.Eye)) _now.Eye = Entrance;
            Lock(false);
        }
        if (!_frame.Focus().Focused) Lock(false);
        if (_now.Touring)
        {
            (_now.Eye, _now.Yaw, _now.Pitch) = Tour.Sample((float)_now.TourTime);
            _now.TourTime += dt;
            if (_now.TourTime >= Tour.Duration) _now.Touring = false;
        }
        else
        {
            Walk(dt);
        }
        bool use = _input.IsKeyJustPressed("KeyE") || touch.Use;
        if (touch.Active || use)
        {
            int unit = _now.Touring ? -1 : NearbyUnit();
            if (unit >= 0 && use) _now.Running ^= 1u << unit;
            if (touch.Active) touch.Sync(_now.Touring, unit, unit >= 0 && (_now.Running & (1u << unit)) != 0);
        }
        return reset;
    }

    public Visit Step()
    {
        _now = world.Resource<Visit>();
        float dt = (float)Math.Clamp(_clock.UnscaledDelta, 0, .1);
        _now.Time += dt;
        bool reset = Move(dt);
        _coasting = 0;
        Span<float> speeds = _now.Speeds, angles = _now.Angles;
        for (int i = 0; i < speeds.Length; i++)
        {
            bool on = (_now.Running & (1u << i)) != 0;
            speeds[i] = Math.Clamp(speeds[i] + (on ? .55f : -.32f) * dt, 0, 1);
            if (!on && speeds[i] > 0) _coasting++;
            angles[i] = (angles[i] + dt * speeds[i] * MathF.Tau * (1.6f + i * .09f)) % MathF.Tau;
        }
        int sample = (int)(_now.Time * 2);
        if (sample > _sample)
        {
            for (int i = 0; i < speeds.Length; i++)
            {
                var row = History.AsSpan(i * 124, 121);
                if (_sample < 0)
                    for (int k = 0; k < 120; k++) row[k] = Load(i, (k - 120) * .5f);
                else row[1..].CopyTo(row);
                row[120] = speeds[i] * Load(i, (float)_now.Time);
            }
            _sample = sample;
        }
        _sounds.Update(_now.Eye, dt, _now.Running, speeds, _now.Lift > 0, reset);
        world.SetResource(_now);
        return _now;
    }

    private int NearbyUnit()
    {
        int index = -1;
        if (_now.Eye.Z is < -71 and > -81 && MathF.Abs(_now.Eye.X) < 6.6f)
            index = Math.Clamp((int)((_now.Eye.X + 6) * .5f), 0, 5);
        else if (_now.Eye.Z is < 0 and > -54)
        {
            float distance = 6.3f;
            for (int i = 0; i < 6; i++)
            {
                float d = new Vector2(_now.Eye.X - (i % 2 == 0 ? -6.4f : 6.4f), _now.Eye.Z - Layout.Units[i / 2]).Length();
                if (d < distance)
                {
                    index = i;
                    distance = d;
                }
            }
        }
        return index;
    }

    private int Axis(string positive, string negative) =>
        (_input.IsKeyDown(positive) ? 1 : 0) - (_input.IsKeyDown(negative) ? 1 : 0);

    private void Walk(float dt)
    {
        var touch = Graphics.Touch;
        if (touch.Active) Lock(false);
        else if (_now.Looking || _input.IsMouseDown(2))
        {
            _now.Yaw -= (float)_input.MouseDelta.Dx * .0024f;
            _now.Pitch -= (float)_input.MouseDelta.Dy * .0024f;
        }
        if (!touch.Active && _input.IsMouseJustPressed(0)) Lock(true);
        _now.Yaw += Axis("ArrowLeft", "ArrowRight") * 1.6f * dt - touch.Look.X;
        _now.Pitch = Math.Clamp(_now.Pitch + Axis("ArrowUp", "ArrowDown") * 1.4f * dt - touch.Look.Y, -1.46f, 1.46f);
        bool crouch = _input.IsKeyDown("ControlLeft") || touch.Crouch;
        float pace = crouch ? 1.65f : _input.IsKeyDown("ShiftLeft") || touch.Stick.LengthSquared() > 1.5f ? 6.4f : 3.45f;
        var direction = new Vector3(Axis("KeyD", "KeyA"), 0, Axis("KeyS", "KeyW"));
        if (touch.Stick.LengthSquared() > .02f) direction += new Vector3(touch.Stick.X, 0, touch.Stick.Y);
        if (direction != Vector3.Zero)
        {
            if (direction.LengthSquared() > 1) direction = Vector3.Normalize(direction);
            Vector3 step = Vector3.Transform(direction, SimMath.AxisAngle(Vector3.UnitY, _now.Yaw)) * pace * dt;
            var previous = _now.Eye;
            int count = (int)(step.Length() / .11f) + 1;
            step /= count;
            for (int i = 0; i < count; i++)
            {
                if (Layout.Walkable(_now.Eye + Vector3.UnitX * step.X)) _now.Eye.X += step.X;
                if (Layout.Walkable(_now.Eye + Vector3.UnitZ * step.Z)) _now.Eye.Z += step.Z;
            }
            _now.Stride += Vector3.Distance(previous, _now.Eye) * 3.8f;
        }
        if ((_input.IsKeyJustPressed("Space") || touch.Jump) && _now.Lift == 0 && !crouch) _now.Rise = 4.2f;
        _now.Rise -= dt * 12;
        _now.Lift = Math.Max(0, _now.Lift + _now.Rise * dt);
        if (_now.Lift == 0) _now.Rise = 0;
        _now.Height += ((crouch ? 1.14f : Entrance.Y) - _now.Height) * (1 - SimMath.Exp(-12 * dt));
        _now.Eye.Y = _now.Height + _now.Lift + SimMath.Sin(_now.Stride) * .026f;
    }
}
