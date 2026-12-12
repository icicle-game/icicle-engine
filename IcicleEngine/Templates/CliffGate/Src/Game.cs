using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Extract;
using Icicle.Render.Pools;

public static class Game
{
    private static readonly ResourceDefinition State = ResourceDefinition.DefineObject<Pass>("cliff.Pass", state: false);
    private static Pass Session(World world) => world.GetObjectResource<Pass>(State)!;

    public static IPlugin CreatePlugin() => new PluginDefinition("cliff",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 960, ["height"] = 540 }),
            RenderPlugins.Default, InputPlugin.Instance, LogicPlugin.Instance,
        ],
        register:
        [
            State,
            SystemDefinition.Define("cliff.walk", on: CoreSchedules.First,
                after: [InputPlugin.StepSystemId, AssetStore.ApplySystemId], pinned: true,
                paramsMap: new() { ["world"] = SystemParam.World() }, run: ctx => Session(ctx.World).Walk()),
            SystemDefinition.Define("cliff.gate", on: CoreSchedules.PostUpdate, pinned: true,
                paramsMap: new() { ["world"] = SystemParam.World() }, run: ctx => Session(ctx.World).ShowGate()),
            InspectionMethodDefinition.DefineSync("cliff.status", "Read the pressure plates and mountain pass.",
                InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(),
                (_, ctx) => Session(ctx.App.World).Status()),
        ],
        start: async (ctx, _, ct) =>
        {
            var pass = new Pass(ctx.World);
            ctx.World.InsertObjectResource(State, pass);
            await pass.StartAsync();
        },
        dispose: (ctx, _) =>
        {
            Session(ctx.World).Dispose();
            return ValueTask.CompletedTask;
        });
}

internal sealed class Pass(World world) : IDisposable
{
    private readonly AssetStore _assets = world.GetObjectResource<AssetStore>(CoreResources.Assets)!;
    private readonly InputStateStore _input = world.GetObjectResource<InputStateStore>(InputPlugin.InputState)!;
    private readonly List<string> _loaded = [];
    private TerrainStream _stream = null!;
    private TerrainField _source = null!, _land = null!, _raised = null!;
    private uint _ridge, _box, _logic, _moss, _stone, _cedar, _honey, _pearl, _pine, _ball, _disk;
    private Entity _rule = Entity.None, _door, _walker;
    private int _x, _rebuilt;
    private bool _open;

    private uint Load(string reference)
    {
        _loaded.Add(reference);
        return _assets.Load(reference);
    }

    private uint Mesh(string name, BakedMesh mesh)
    {
        string reference = "icicle.mesh:#cliff/" + name;
        _loaded.Add(reference);
        return _assets.Create(reference, mesh);
    }

    private static ComponentInit At(Vector3 position, Vector3 scale) =>
        CoreComponents.Transform.Init(TransformData.Identity with { Translation = position, Scale = scale });

    private Entity Shape(uint mesh, uint color, Vector3 position, Vector3 scale) =>
        world.Spawn(SceneComponents.Generated.Init(), At(position, scale),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", color)));

    public async ValueTask StartAsync()
    {
        var actions = world.GetObjectResource<InputActionsStore>(InputPlugin.InputActions)!;
        actions.Bind("left", [new KeyBinding("ArrowLeft"), new KeyBinding("KeyA")]);
        actions.Bind("right", [new KeyBinding("ArrowRight"), new KeyBinding("KeyD")]);
        actions.Bind("brush", [new KeyBinding("Space")]);
        world.InsertObjectResource(SceneLightingResources.SceneLighting,
            new Lighting([0.65f, 1f, 0.45f], [3.1f, 2.85f, 2.5f], [0.41f, 0.55f, 0.72f], [0.18f, 0.16f, 0.14f]));

        _ridge = Load("icicle.terrain:cg3n4a6s2k");
        _logic = Load("icicle.logicGraph:cg1d5n6z4t");
        Load("icicle.material:cg4a1b2c1d");
        _moss = Load("icicle.material:cg4a1b2c0d");
        _stone = Load("icicle.material:cg4a1b2c2d");
        _cedar = Load("icicle.material:cg4a1b2c3d");
        _honey = Load("icicle.material:cg4a1b2c4d");
        _pearl = Load("icicle.material:cg4a1b2c5d");
        _box = Mesh("box", BakedMesh.FromMeshData(Primitives.CreateBox()));
        _pine = Mesh("pine", Pine());
        _ball = Mesh("ball", BakedMesh.FromMeshData(Primitives.CreateSphere(0.5f, 12, 8)));
        _disk = Mesh("disk", BakedMesh.FromMeshData(Primitives.CreateCylinder(0.5f, 1, 16)));
        await _assets.SettledAsync();
    }

    private void Populate()
    {
        if (_assets.GetData<LogicGraph>(_logic) is null) throw new FormatException(_assets.GetInfo(_logic)?.Error);
        _open = false;
        _x = 0;
        _stream?.Dispose();
        _source = null!;
        var terrain = new TerrainMeshes(world, "valley", _moss, _pine);
        _stream = new TerrainStream(49, terrain.Acquire, fineRadius: 1);
        LoadRidge();
        _rule = world.Spawn(SceneComponents.Generated.Init(), LogicPlugin.State.Init(("graph", _logic)));
        foreach (int side in new[] { -1, 1 })
        {
            float x = side * 1.7f;
            Shape(_box, _stone, new(x, 0.38f, -1), new(0.95f, 0.76f, 1));
            Shape(_box, _cedar, new(x, 2, -1), new(0.6f, 3.4f, 0.6f));
            Shape(_box, _honey, new(x, 2.86f, -1), new(0.72f, 0.18f, 0.72f));
            Shape(_ball, _honey, new(side * 2.56f, 2.72f, -1), new(0.43f, 0.66f, 0.43f));
            Shape(_disk, _stone, new(side * 2, 0.05f, 2), new(1.25f, 0.1f, 1.25f));
            Shape(_disk, _honey, new(side * 2, 0.14f, 2), new(1, 0.12f, 1));
        }
        for (int i = 0; i <= 10; i++)
            Shape(_box, _pearl, new(0, 0.04f, 2 - i), new(i == 0 ? 3.2f : 2.2f, 0.08f, 0.85f));
        Shape(_box, _cedar, new(0, 3.35f, -1), new(5.4f, 0.5f, 0.9f));
        Shape(_box, _stone, new(0, 3.7f, -1), new(6.1f, 0.26f, 1.3f));
        Shape(_box, _honey, new(0, 3.27f, -0.5f), new(0.68f, 0.88f, 0.1f));
        _door = Shape(_box, _cedar, new(0, 1.6f, -1), new(2.9f, 3.2f, 0.25f));
        _walker = Shape(_ball, _cedar, new(0, 0.56f, 2), new(0.96f));
    }

    private void LoadRidge()
    {
        var source = _assets.GetData<TerrainField>(_ridge) ?? throw new FormatException(_assets.GetInfo(_ridge)?.Error);
        if (source == _source) return;
        _source = source;
        _land = source.Raise(new(-9, -6), 7, 5).Raise(new(10, -7), 8, 6).Raise(new(-11, 4), 7, 2.8f)
            .Raise(new(11, 5), 7, 2.4f).Raise(new(-5, -18), 10, 9).Raise(new(6, -17), 9, 6);
        _raised = _land.Raise(new(-8, 0), 4.5f, 5);
        _rebuilt = _stream.Sync(_land, Vector2.Zero);
    }

    public void Walk()
    {
        if (!world.Alive(_rule)) Populate();
        else LoadRidge();
        foreach (var change in _input.ActionTransitions)
        {
            if (!change.Pressed) continue;
            if (change.Action == "brush")
            {
                _rebuilt = _stream.Sync(_raised, Vector2.Zero);
                (_land, _raised) = (_raised, _land);
                continue;
            }
            if (change.Action is not ("left" or "right")) continue;
            _x = Math.Clamp(_x + (change.Action == "right" ? 1 : -1), -1, 1);
            world.Insert(_walker, At(new(_x * 2, _x == 0 ? 0.56f : 0.68f, 2), new(0.96f)));
            var state = world.Get(_rule, LogicPlugin.State)!;
            state["inside"] = _x != 0;
            world.Insert(_rule, LogicPlugin.State, state);
        }
    }

    public void ShowGate()
    {
        bool open = (bool)world.Get(_rule, LogicPlugin.State)!["open"]!;
        if (_open == open) return;
        _open = open;
        world.Insert(_door, At(new(0, open ? -1.64f : 1.6f, -1), new(2.9f, 3.2f, 0.25f)));
    }

    public JsonObject Status() => new()
    {
        ["position"] = _x, ["score"] = (int)world.Get(_rule, LogicPlugin.State)!["score"]!,
        ["open"] = _open, ["rebuilt"] = _rebuilt, ["patches"] = _stream.Resident.Count,
        ["hill"] = _land[-8, 0],
    };

    public void Dispose()
    {
        _stream?.Dispose();
        foreach (string reference in _loaded) _assets.Release(reference);
    }

    private static BakedMesh Pine()
    {
        var mesh = Primitives.BuildMeshData(
            [0, 1.8f, 0, -0.64f, -0.23f, 0, 0, -0.23f, 0.64f, 0.64f, -0.23f, 0, 0, -0.23f, -0.64f],
            [0, 1, 0, 1, 0, 0, 1, -0.94f, 0.34f, 0, 0, 0, 1, 1,
             0, 0.34f, 0.94f, 1, 0, 0, 1, 0.94f, 0.34f, 0, 0, 0, -1, 1,
             0, 0.34f, -0.94f, -1, 0, 0, 1],
            new Vector2[5], [0, 1, 2, 0, 2, 3, 0, 3, 4, 0, 4, 1]);
        return BakedMesh.FromMeshData(mesh, "icicle.material:cg4a1b2c1d");
    }
}
