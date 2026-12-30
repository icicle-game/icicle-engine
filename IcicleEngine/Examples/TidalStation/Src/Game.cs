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

public static class Game
{
    public static IPlugin CreatePlugin() => new PluginDefinition("tide",
        register:
        [
            Visitor.Definition, Rotor.Definition, Displays.Definition, Footsteps.Definition,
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
                    var eye = visitor.Step();
                    foreach (var (rotor, transform) in rotors)
                    {
                        if (rotor.Unit >= visitor.Angles.Length) continue;
                        transform.Value = transform.Value with { Rotation = Quaternion.CreateFromAxisAngle(rotor.Axis, visitor.Angles[rotor.Unit]) };
                    }
                    foreach (var (transform, _, _) in eyes) transform.Value = eye;
                }),
            InspectionMethodDefinition.DefineSync("tide.status", "Inspect the visitor and the station.",
                InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(),
                (_, ctx) => ctx.App.World.Resource<Visitor>().Status()),
        ],
        start: async (ctx, _, _) =>
        {
            var visitor = new Visitor(ctx.World);
            ctx.World.SetResource(visitor);
            await visitor.Graphics.LoadAsync();
        },
        dispose: (ctx, _) => ctx.World.Resource<Visitor>().DisposeAsync());
}

internal sealed class Visitor(World world) : IResource<Visitor>, IAsyncDisposable
{
    public static ResourceDefinition<Visitor> Definition { get; } = ResourceDefinition.DefineObject<Visitor>("tide.Visitor", state: false);

    private static readonly Vector3 Entrance = new(0, 1.68f, 32);
    private readonly Soundscape _sounds = new(world);
    private readonly GameClock _clock = world.Resource<GameClock>();
    private readonly InputStateStore _input = world.Resource<InputStateStore>();
    private readonly InputFrameStore _frame = world.Resource<InputFrameStore>();
    private Vector3 _eye = Entrance;
    private float _yaw, _pitch = 0.11f, _stride, _height = Entrance.Y, _lift, _speed;
    private static readonly string[] Bookmarks =
        ["Digit1", "Digit2", "Digit3", "Digit4", "Digit5", "Digit6", "Digit7", "Digit8", "Digit9", "Digit0"];
    private bool _locked, _tour;
    private double _time, _tourTime;
    public GraphicsMenu Graphics { get; } = new(world);
    public bool Indirect => Graphics.Enabled(Effect.Indirect);
    internal readonly float[] Angles = new float[6];
    internal readonly float[] Speeds = [1, 1, 1, 1, 1, 1];
    // A minute of load history at two samples per second, one row per machine.
    internal readonly float[] History = new float[6 * 124];
    private int _coasting, _sample = -1;
    private static float Load(int unit, float t) => .67f + .08f * MathF.Sin(.33f*t + unit*2.6f)
        + .056f * MathF.Sin(1.7f*t + unit) + .032f * MathF.Sin(4.1f*t + unit*1.8f);
    public uint Running { get; private set; } = 63;
    public bool ShowFps => Graphics.Enabled(Effect.Fps);

    public float Time => (float)_time;

    public JsonObject Status() => new()
    {
        ["gi"] = Indirect,
        ["menu"] = Graphics.Open,
        ["ecsPreference"] = Graphics.ThreadPreference,
        ["aa"] = Graphics.Antialiasing switch { 0 => "off", 1 => "spatial", _ => "temporal" },
        ["ao"] = Graphics.Enabled(Effect.Occlusion),
        ["reflections"] = Graphics.Enabled(Effect.Reflections),
        ["waterReflections"] = Graphics.Enabled(Effect.Water),
        ["shafts"] = Graphics.Enabled(Effect.Shafts),
        ["bloom"] = Graphics.Enabled(Effect.Bloom),
        ["coasting"] = _coasting,
        ["tourClear"] = Tour.Clear(),
        ["fpsVisible"] = ShowFps,
        ["footfalls"] = _sounds.Footfalls,
        ["surface"] = _sounds.Surface,
        ["ambience"] = _sounds.Layers,
        ["running"] = BitOperations.PopCount(Running),
        ["zone"] = Layout.Zone(_eye), ["tour"] = _tour, ["atStart"] = Vector3.Distance(_eye, Entrance) < .001f,
        ["x"] = _eye.X, ["y"] = _eye.Y, ["z"] = _eye.Z,
    };

    private void Lock(bool value)
    {
        if (value == _locked) return;
        _locked = value;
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
        if (Graphics.HandleInput(_input, _frame, dt))
        {
            Lock(false);
            return false;
        }
        var touch = Graphics.Touch;
        bool reset = false;
        for (int i = 0; i < Bookmarks.Length; i++)
        {
            if (touch.Bookmark != i && !_input.IsKeyJustPressed(Bookmarks[i]) && !(i == 0 && _input.IsKeyJustPressed("KeyR"))) continue;
            _tour = false;
            reset = true;
            (_eye, _yaw, _pitch) = Layout.Views[i];
            _height = Entrance.Y;
            _speed = _lift = _stride = 0;
        }
        if (_input.IsKeyJustPressed("KeyT") || touch.Tour)
        {
            reset = true;
            _tour = !_tour;
            _tourTime = 0;
            _speed = _lift = _stride = 0;
            _height = Entrance.Y;
            if (!_tour && !Layout.Walkable(_eye)) _eye = Entrance;
            Lock(false);
        }
        if (!_frame.Focus().Focused) Lock(false);
        if (_tour)
        {
            (_eye, _yaw, _pitch) = Tour.Sample((float)_tourTime);
            _tourTime += dt;
            if (_tourTime >= Tour.Duration) _tour = false;
        }
        else
        {
            Walk(dt);
        }
        bool use = _input.IsKeyJustPressed("KeyE") || touch.Use;
        if (touch.Active || use)
        {
            int unit = _tour ? -1 : NearbyUnit();
            if (unit >= 0 && use) Running ^= 1u << unit;
            if (touch.Active) touch.Sync(_tour, unit, unit >= 0 && (Running & (1u << unit)) != 0);
        }
        return reset;
    }

    public Transform Step()
    {
        float dt = (float)Math.Clamp(_clock.UnscaledDelta, 0, .1);
        _time += dt;
        bool reset = Move(dt);
        _coasting = 0;
        for (int i = 0; i < Speeds.Length; i++)
        {
            bool on = (Running & (1u << i)) != 0;
            Speeds[i] = Math.Clamp(Speeds[i] + (on ? .55f : -.32f) * dt, 0, 1);
            if (!on && Speeds[i] > 0) _coasting++;
            Angles[i] = (Angles[i] + dt * Speeds[i] * MathF.Tau * (1.6f + i * .09f)) % MathF.Tau;
        }
        int sample = (int)(_time * 2);
        if (sample != _sample)
        {
            for (int i = 0; i < Speeds.Length; i++)
            {
                var row = History.AsSpan(i * 124, 121);
                if (_sample < 0)
                    for (int k = 0; k < 120; k++) row[k] = Load(i, (k - 120) * .5f);
                else row[1..].CopyTo(row);
                row[120] = Speeds[i] * Load(i, Time);
            }
            _sample = sample;
        }
        _sounds.Update(_eye, dt, Running, Speeds, _lift > 0, reset);
        return new Transform(_eye, Quaternion.CreateFromYawPitchRoll(_yaw, _pitch, 0));
    }

    private int NearbyUnit()
    {
        int index = -1;
        if (_eye.Z is < -71 and > -81 && MathF.Abs(_eye.X) < 6.6f)
            index = Math.Clamp((int)((_eye.X + 6) * .5f), 0, 5);
        else if (_eye.Z is < 0 and > -54)
        {
            float distance = 6.3f;
            for (int i = 0; i < 6; i++)
            {
                float d = new Vector2(_eye.X - (i % 2 == 0 ? -6.4f : 6.4f), _eye.Z - Layout.Units[i / 2]).Length();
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
        else if (_locked || _input.IsMouseDown(2))
        {
            _yaw -= (float)_input.MouseDelta.Dx * .0024f;
            _pitch -= (float)_input.MouseDelta.Dy * .0024f;
        }
        if (!touch.Active && _input.IsMouseJustPressed(0)) Lock(true);
        _yaw += Axis("ArrowLeft", "ArrowRight") * 1.6f * dt - touch.Look.X;
        _pitch = Math.Clamp(_pitch + Axis("ArrowUp", "ArrowDown") * 1.4f * dt - touch.Look.Y, -1.46f, 1.46f);
        bool crouch = _input.IsKeyDown("ControlLeft") || touch.Crouch;
        float pace = crouch ? 1.65f : _input.IsKeyDown("ShiftLeft") || touch.Stick.LengthSquared() > 1.5f ? 6.4f : 3.45f;
        var direction = new Vector3(Axis("KeyD", "KeyA"), 0, Axis("KeyS", "KeyW"));
        if (touch.Stick.LengthSquared() > .02f) direction += new Vector3(touch.Stick.X, 0, touch.Stick.Y);
        if (direction != Vector3.Zero)
        {
            if (direction.LengthSquared() > 1) direction = Vector3.Normalize(direction);
            Vector3 step = Vector3.Transform(direction, Quaternion.CreateFromAxisAngle(Vector3.UnitY, _yaw)) * pace * dt;
            var previous = _eye;
            int count = (int)(step.Length() / .11f) + 1;
            step /= count;
            for (int i = 0; i < count; i++)
            {
                if (Layout.Walkable(_eye + Vector3.UnitX * step.X)) _eye.X += step.X;
                if (Layout.Walkable(_eye + Vector3.UnitZ * step.Z)) _eye.Z += step.Z;
            }
            _stride += Vector3.Distance(previous, _eye) * 3.8f;
        }
        if ((_input.IsKeyJustPressed("Space") || touch.Jump) && _lift == 0 && !crouch) _speed = 4.2f;
        _speed -= dt * 12;
        _lift = Math.Max(0, _lift + _speed * dt);
        if (_lift == 0) _speed = 0;
        _height += ((crouch ? 1.14f : Entrance.Y) - _height) * (1 - MathF.Exp(-12 * dt));
        _eye.Y = _height + _lift + MathF.Sin(_stride) * .026f;
    }
}
