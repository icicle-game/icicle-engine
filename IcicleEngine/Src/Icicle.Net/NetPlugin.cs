using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Net;

/// <summary>
/// Several players in one game over a network. A game that has it moves on in ticks of 1/60 of a second, also when it is played
/// alone, and its Systems read what the players do from <see cref="Players{T}"/>.
/// </summary>
public sealed class NetPlugin : IPlugin, IPlaysTogether
{
    /// <summary>The System of <see cref="CoreSchedules.First"/> that puts what the players do into the World: one of First that reads it runs after it.</summary>
    public const string SealSystemId = "icicle.net.seal";

    public static NetPlugin Instance { get; } = new();

    private static readonly SystemDefinition SealSystem = SystemDefinition.Define(SealSystemId, static (World world) => world.Resource<NetSession>().Seal(),
        on: CoreSchedules.First, after: [InputPlugin.StepSystemId], edit: EditPolicy.Skip);

    private static readonly InspectionMethodDefinition StateMethod = InspectionMethodDefinition.DefineSync(
        "net.state",
        "Reads how the game with others goes on this machine: state (alone, connecting, joining, playing or returning), the player's number, the tick played last, how many ticks it is ahead of what is certain (0 when it waits for the others), how many ticks later what the player does counts, how many ticks have come that it has not played yet, how often it went back because another player did something else than was guessed, and problem, which tells why there is no game with others (null when nothing went wrong).",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.OpenObjectSchema(),
        static (_, ctx) =>
        {
            var world = ctx.App.World;
            var session = world.Resource<NetSession>();
            return new JsonObject
            {
                ["state"] = JsonNamingPolicy.CamelCase.ConvertName(session.State.ToString()),
                ["player"] = world.Resource<LocalPlayer>().Number,
                ["tick"] = world.Resource<TimeData>().Frame,
                ["ahead"] = session.Ahead,
                ["delay"] = session.Delay,
                ["behind"] = session.Behind,
                ["corrections"] = session.Corrections,
                ["problem"] = session.ProblemText,
            };
        });

    private NetPlugin() { }

    public string Name => "icicle.net";

    public string Icon => "avatar";

    public IReadOnlyList<PluginRef> Requires => [InputPlugin.Instance];

    public JsonObject Defaults => new() { ["ahead"] = 8, ["leastDelay"] = 0, ["mostDelay"] = 15 };

    public JsonObject ConfigSchema { get; } = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
    {
        ["ahead"] = Ticks(0, 8, "How far the game may guess ahead, in ticks of a 60th of a second. What the connection needs beyond that becomes delay. With 0 it waits for all."),
        ["leastDelay"] = Ticks(0, 0, "The fewest ticks until what a player does counts. The later, the less has to be guessed."),
        ["mostDelay"] = Ticks(1, 15, "The most ticks until what a player does counts. On a worse connection it comes late, for that player alone."),
    });

    private static JsonObject Ticks(int least, int fallback, string description) =>
        new() { ["type"] = "integer", ["minimum"] = least, ["maximum"] = 30, ["default"] = fallback, ["description"] = description };

    public void Build(IAppBuilder app, JsonObject config) => app.Register(NetSession.Definition, LocalInput.Definition, SealSystem, StateMethod);

    public ValueTask StartAsync(PluginContext ctx, JsonObject config, CancellationToken cancellationToken = default)
    {
        var inputs = ctx.Registry.GetEntries(InputDefinition.Kind);
        List<BuildIssue> issues = [.. SharedWorld.Check(ctx.Registry)];
        if (inputs.Count > 1)
            issues.Add(new("net/inputs", $"The game has the inputs \"{inputs[0].Id}\" and \"{inputs[1].Id}\", and a player has one.", inputs[1].Plugin, inputs[1].Id, InputDefinition.Kind.Id, Hint: "Put the fields of both into one."));
        var fields = new JsonFields(config);
        var options = new NetOptions(fields.Integer("ahead"), fields.Integer("leastDelay"), fields.Integer("mostDelay"));
        if (options.LeastDelay > options.MostDelay)
            issues.Add(new("net/delay", $"The leastDelay of \"icicle.net\" is {options.LeastDelay}, and its mostDelay only {options.MostDelay}.", Name, Name, "plugin"));
        if (issues.Count > 0) throw new AppBuildError(issues);

        var local = new LocalInput();
        ctx.World.InsertObjectResource(LocalInput.Definition, local);
        var session = new NetSession(ctx, options, inputs.Count == 0 ? null : inputs[0].Value, local);
        ctx.World.InsertObjectResource(NetSession.Definition, session);
        ctx.World.InsertObjectResource<IStepSource>(CoreResources.StepSource, session);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync(PluginContext ctx, JsonObject config)
    {
        ctx.World.FindObjectResource<NetSession>(NetSession.Definition)?.Dispose();
        return ValueTask.CompletedTask;
    }

    public IReadOnlyList<StartData> Together(PlayTogether game) => LocalRoom.Open(game);
}

/// <summary>The options of <c>icicle.net</c>, all in ticks.</summary>
internal readonly record struct NetOptions(int Ahead, int LeastDelay, int MostDelay);
