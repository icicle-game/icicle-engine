namespace Icicle.Core;

[IcicleComponent("icicle.Logic")]
public partial struct LogicRules
{
    [IcicleField(AssetKind = "icicle.logicGraph")]
    public AssetHandle Graph;

    public bool Inside;
    public bool Previous;
    public int Score;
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

    public static PluginDefinition Instance { get; } = new("icicle.logic", register: [LogicGraph.Kind, State, Evaluate]);
}
