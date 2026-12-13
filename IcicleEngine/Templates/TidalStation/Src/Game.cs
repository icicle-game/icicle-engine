using System;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;

public static class Game
{
    private static readonly ResourceDefinition State = ResourceDefinition.DefineObject<Visitor>("tide.Visitor", state: false);
    internal static Visitor Player(World world) => world.GetObjectResource<Visitor>(State)!;

    public static IPlugin CreatePlugin() => new PluginDefinition("tide",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 1280, ["height"] = 720 }),
            RenderPlugins.Default, InputPlugin.Instance, AudioPlugin.Instance,
        ],
        register:
        [
            State,
            new RenderFeatureEntry("tide.render", ctx => new StationView(ctx.World, ctx.Session.Device)),
            new RenderPathEntry(new RenderPath("tide.station", ["tide.render"])),
            SystemDefinition.Define("tide.walk", on: CoreSchedules.Update, pinned: true,
                paramsMap: new()
                {
                    ["world"] = SystemParam.World(),
                    ["visitor"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform)],
                        new QueryFilter(With: [CameraComponents.Camera])),
                }, run: ctx =>
                {
                    var transform = Player(ctx.World).Step();
                    ctx.Query("visitor").ForEach((_, row) => row.Set(CoreComponents.Transform, transform));
                }),
            InspectionMethodDefinition.DefineSync("tide.status", "Inspect the visitor and the station.",
                InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(),
                (_, ctx) => Player(ctx.App.World).Status()),
        ],
        start: (ctx, _, _) =>
        {
            ctx.World.InsertObjectResource(State, new Visitor(ctx.World));
            return ValueTask.CompletedTask;
        },
        dispose: (ctx, _) =>
        {
            Player(ctx.World)?.Dispose();
            return ValueTask.CompletedTask;
        });
}

internal sealed class Visitor(World world) : IDisposable
{
    private static readonly Vector3 Entrance = new(0, 1.68f, 32);
    private readonly Soundscape _sounds = new(world);
    private readonly GameClock _clock = world.GetObjectResource<GameClock>(CoreResources.Clock)!;
    private readonly InputStateStore _input = world.GetObjectResource<InputStateStore>(InputPlugin.InputState)!;
    private readonly InputFrameStore _frame = world.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)!;
    private Vector3 _eye = Entrance;
    private float _yaw, _pitch = 0.11f, _stride, _height = Entrance.Y, _lift, _speed;
    private static readonly string[] Bookmarks =
        ["Digit1", "Digit2", "Digit3", "Digit4", "Digit5", "Digit6", "Digit7", "Digit8", "Digit9"];
    private bool _locked, _tour;
    private double _time, _tourTime;
    public bool Indirect { get; private set; } = true;
    public uint Running { get; private set; } = 63;
    public float Time => (float)_time;

    public JsonObject Status() => new()
    {
        ["gi"] = Indirect,
        ["tourClear"] = Tour.Clear(),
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

    public void Dispose()
    {
        Lock(false);
        _sounds.Dispose();
    }

    public TransformData Step()
    {
        float dt = (float)Math.Clamp(_clock.UnscaledDelta, 0, .1);
        _time += dt;
        for (int i = 0; i < Bookmarks.Length; i++)
        {
            if (!_input.IsKeyJustPressed(Bookmarks[i]) && !(i == 0 && _input.IsKeyJustPressed("KeyR"))) continue;
            _tour = false;
            (_eye, _yaw, _pitch) = Layout.Views[i];
            _height = Entrance.Y;
            _speed = _lift = _stride = 0;
        }
        if (_input.IsKeyJustPressed("KeyG")) Indirect = !Indirect;
        if (_input.IsKeyJustPressed("KeyT"))
        {
            _tour = !_tour;
            _tourTime = 0;
            _speed = _lift = _stride = 0;
            _height = Entrance.Y;
            if (!_tour && !Layout.Walkable(_eye)) _eye = Entrance;
            Lock(false);
        }
        if (!_frame.Focus().Focused || _input.IsKeyJustPressed("Escape")) Lock(false);
        if (_tour)
        {
            (_eye, _yaw, _pitch) = Tour.Sample((float)_tourTime);
            _tourTime += dt;
            if (_tourTime >= Tour.Duration) _tour = false;
        }
        else
        {
            Walk(dt);
            if (_input.IsKeyJustPressed("KeyE")) SwitchUnit();
        }
        _sounds.Update(_eye,dt,Running,true);
        var q = Quaternion.CreateFromYawPitchRoll(_yaw, _pitch, 0);
        return new TransformData(_eye, new(q.X, q.Y, q.Z, q.W), Vector3.One);
    }

    private void SwitchUnit()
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
        if (index >= 0) Running ^= 1u << index;
    }

    private int Axis(string positive, string negative) =>
        (_input.IsKeyDown(positive) ? 1 : 0) - (_input.IsKeyDown(negative) ? 1 : 0);

    private void Walk(float dt)
    {
        if (_locked || _input.IsMouseDown(2))
        {
            _yaw -= (float)_input.MouseDelta.Dx * .0024f;
            _pitch -= (float)_input.MouseDelta.Dy * .0024f;
        }
        if (_input.IsMouseJustPressed(0)) Lock(true);
        _yaw += Axis("ArrowLeft", "ArrowRight") * 1.6f * dt;
        _pitch = Math.Clamp(_pitch + Axis("ArrowUp", "ArrowDown") * 1.4f * dt, -1.46f, 1.46f);
        bool crouch = _input.IsKeyDown("ControlLeft");
        float pace = crouch ? 1.65f : _input.IsKeyDown("ShiftLeft") ? 6.4f : 3.45f;
        var direction = new Vector3(Axis("KeyD", "KeyA"), 0, Axis("KeyS", "KeyW"));
        if (direction != Vector3.Zero)
        {
            Vector3 step = Vector3.Transform(Vector3.Normalize(direction), Quaternion.CreateFromAxisAngle(Vector3.UnitY, _yaw)) * pace * dt;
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
        if (_input.IsKeyJustPressed("Space") && _lift == 0 && !crouch) _speed = 4.2f;
        _speed -= dt * 12;
        _lift = Math.Max(0, _lift + _speed * dt);
        if (_lift == 0) _speed = 0;
        _height += ((crouch ? 1.14f : Entrance.Y) - _height) * (1 - MathF.Exp(-12 * dt));
        _eye.Y = _height + _lift + MathF.Sin(_stride) * .026f;
    }
}
