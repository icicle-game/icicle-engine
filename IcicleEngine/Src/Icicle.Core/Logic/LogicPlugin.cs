namespace Icicle.Core;

/// <summary>Evaluates a Logic Graph for this Entity in every Step: the Game says whether something is inside, and reads the score and whether the gate is open.</summary>
[IcicleComponent("icicle.Logic", Icon = "link")]
public partial struct LogicRules
{
    /// <summary>The Logic Graph to evaluate; without one nothing changes.</summary>
    [IcicleField(AssetKind = "icicle.logicGraph")]
    public AssetHandle Graph;

    /// <summary>Whether something is in the zone that the rules are about. The Game writes it.</summary>
    public bool Inside;
    /// <summary>What <see cref="Inside"/> was in the Step before, by which the graph notices an entry. The engine writes it.</summary>
    public bool Previous;
    /// <summary>The score that the graph worked out, which it gets back in the next Step.</summary>
    public int Score;
    /// <summary>Whether the graph has the gate open, which it gets back in the next Step.</summary>
    public bool Open;
}

/// <summary>An opt-in game rule per Entity. Gameplay sets inside before evaluation, and reads score/open afterwards.</summary>
public static class LogicPlugin
{
    public const string EvaluateId = "icicle.logic.evaluate";
    public static ComponentDefinition<LogicRules> State => LogicRules.Definition;

    private static readonly SystemDefinition Evaluate = SystemDefinition.Define(EvaluateId, on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["rules"] = SystemParam.Query([QueryTerm.Read(State)]),
            ["assets"] = SystemParam.Res(AssetStore.Resource),
            ["cmd"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var assets = ctx.Resource<AssetStore>("assets");
            ctx.Query("rules").ForEach((entity, row) =>
            {
                var fields = row.Read(State)!;
                if (assets.GetData<LogicGraph>((uint)fields["graph"]!) is not { } graph) return;
                var before = new LogicState((int)fields["score"]!, (bool)fields["previous"]!, (bool)fields["open"]!);
                var next = graph.Evaluate(before, (bool)fields["inside"]!);
                if (next == before) return;
                fields["previous"] = next.Previous;
                fields["score"] = next.Score;
                fields["open"] = next.Open;
                ctx.Commands.Insert(entity, State, fields);
            });
        });

    /// <summary>
    /// Evaluates Logic Graphs in every Update; a Project turns it on with <c>[plugins."icicle.logic"]</c> in
    /// <c>project.icicle</c>.
    /// </summary>
    public static PluginDefinition Instance { get; } = new("icicle.logic", icon: "link", register: [LogicGraph.Kind, State, Evaluate]);
}
