using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render;
using Icicle.Render.Pools;

/// <summary>How the crossing stands. Its Entities are gone when the Scene is loaded anew, and then all begins again.</summary>
[IcicleResource("cliff.Crossing")]
public partial struct Crossing
{
    public Entity Rule = Entity.None;
    public Entity Door = Entity.None;
    public Entity Walker = Entity.None;
    /// <summary>-1 on the left plate, 1 on the right one, 0 between them.</summary>
    public int At;
    public bool Open;
    /// <summary>The brush has raised the hill on the left.</summary>
    public bool Raised;
}

public static class Game
{
    public static IPlugin CreatePlugin() => new PluginDefinition("cliff",
        register:
        [
            Pass.Definition,
            Crossing.Definition,
            SystemDefinition.Define("cliff.walk", on: CoreSchedules.First,
                after: [InputPlugin.StepSystemId, AssetStore.ApplySystemId], pinned: true,
                run: static (World world) => world.Resource<Pass>().Walk()),
            SystemDefinition.Define("cliff.gate", on: CoreSchedules.PostUpdate, pinned: true,
                run: static (World world) => world.Resource<Pass>().ShowGate()),
            InspectionMethodDefinition.DefineSync("cliff.status", "Read the pressure plates and mountain pass.",
                InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(),
                (_, ctx) => ctx.App.World.Resource<Pass>().Status()),
        ],
        start: async (ctx, _, ct) =>
        {
            var pass = new Pass(ctx.World);
            ctx.World.SetResource(pass);
            await pass.StartAsync();
        },
        dispose: (ctx, _) =>
        {
            ctx.World.Resource<Pass>().Dispose();
            return ValueTask.CompletedTask;
        });
}

internal sealed class Pass(World world) : IDisposable, IResource<Pass>
{
    public static ResourceDefinition<Pass> Definition { get; } = ResourceDefinition.DefineObject<Pass>("cliff.Pass", state: false);

    private readonly AssetStore _assets = world.Resource<AssetStore>();
    private readonly InputStateStore _input = world.Resource<InputStateStore>();
    private readonly List<string> _loaded = [];
    private TerrainStream _stream = null!;
    private TerrainField _source = null!, _land = null!, _raised = null!;
    private uint _ridge, _box, _logic, _moss, _stone, _cedar, _honey, _pearl, _pine, _ball, _disk;
    private int _rebuilt;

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

    private Entity Shape(uint mesh, uint color, Vector3 position, Vector3 scale) =>
        world.Spawn(new Generated(), new Transform(position) { Scale = scale }, new MeshRenderer { Mesh = mesh, Material = color });

    public async ValueTask StartAsync()
    {
        var actions = world.Resource<InputActionsStore>();
        actions.Bind("left", [new KeyBinding("ArrowLeft"), new KeyBinding("KeyA")]);
        actions.Bind("right", [new KeyBinding("ArrowRight"), new KeyBinding("KeyD")]);
        actions.Bind("brush", [new KeyBinding("Space")]);
        world.SetResource(new Lighting([0.65f, 1f, 0.45f], [3.1f, 2.85f, 2.5f], [0.41f, 0.55f, 0.72f], [0.18f, 0.16f, 0.14f]));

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

    private Crossing Populate()
    {
        if (_assets.GetData<LogicGraph>(_logic) is null) throw new FormatException(_assets.GetInfo(_logic)?.Error);
        _stream?.Dispose();
        var terrain = new TerrainMeshes(world, "valley", _moss, _pine);
        _stream = new TerrainStream(49, terrain.Acquire, fineRadius: 1);
        ShowGround(raised: false);
        var rule = world.Spawn(new Generated(), new LogicRules { Graph = _logic });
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
        return new Crossing
        {
            Rule = rule,
            Door = Shape(_box, _cedar, new(0, 1.6f, -1), new(2.9f, 3.2f, 0.25f)),
            Walker = Shape(_ball, _cedar, new(0, 0.56f, 2), new(0.96f)),
        };
    }

    private void ShowGround(bool raised)
    {
        var source = _assets.GetData<TerrainField>(_ridge) ?? throw new FormatException(_assets.GetInfo(_ridge)?.Error);
        if (source != _source)
        {
            _source = source;
            _land = source.Raise(new(-9, -6), 7, 5).Raise(new(10, -7), 8, 6).Raise(new(-11, 4), 7, 2.8f)
                .Raise(new(11, 5), 7, 2.4f).Raise(new(-5, -18), 10, 9).Raise(new(6, -17), 9, 6);
            _raised = _land.Raise(new(-8, 0), 4.5f, 5);
        }
        if (_stream.Sync(raised ? _raised : _land, Vector2.Zero) is > 0 and var built) _rebuilt = built;
    }

    public void Walk()
    {
        var now = world.Resource<Crossing>();
        if (!world.Alive(now.Rule)) now = Populate();
        foreach (var change in _input.ActionTransitions)
        {
            if (!change.Pressed) continue;
            if (change.Action == "brush")
            {
                now.Raised = !now.Raised;
                continue;
            }
            if (change.Action is not ("left" or "right")) continue;
            now.At = Math.Clamp(now.At + (change.Action == "right" ? 1 : -1), -1, 1);
            world.Set(now.Walker, world.Get<Transform>(now.Walker) with { Translation = new(now.At * 2, now.At == 0 ? 0.56f : 0.68f, 2) });
            world.Set(now.Rule, world.Get<LogicRules>(now.Rule) with { Inside = now.At != 0 });
        }
        world.SetResource(now);
        ShowGround(now.Raised);
    }

    public void ShowGate()
    {
        var now = world.Resource<Crossing>();
        bool open = world.Get<LogicRules>(now.Rule).Open;
        if (now.Open == open) return;
        world.SetResource(now with { Open = open });
        world.Set(now.Door, world.Get<Transform>(now.Door) with { Translation = new(0, open ? -1.64f : 1.6f, -1) });
    }

    public JsonObject Status()
    {
        var now = world.Resource<Crossing>();
        return new()
        {
            ["position"] = now.At, ["score"] = world.Get<LogicRules>(now.Rule).Score,
            ["open"] = now.Open, ["rebuilt"] = _rebuilt, ["patches"] = _stream.Resident.Count,
            ["hill"] = (now.Raised ? _raised : _land)[-8, 0],
        };
    }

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
