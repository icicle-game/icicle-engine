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

    private NetPlugin() { }

    public string Name => "icicle.net";

    public IReadOnlyList<PluginRef> Requires => [InputPlugin.Instance];

    public JsonObject Defaults => new() { ["leastDelay"] = 2, ["mostDelay"] = 15 };

    public JsonObject ConfigSchema { get; } = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
    {
        ["leastDelay"] = Ticks(2, "The fewest ticks until what a player does counts, each a 60th of a second. More hides an uneven connection."),
        ["mostDelay"] = Ticks(15, "The most ticks until what a player does counts. On a worse connection it comes late, for that player alone."),
    });

    private static JsonObject Ticks(int fallback, string description) =>
        new() { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 30, ["default"] = fallback, ["description"] = description };

    public void Build(IAppBuilder app, JsonObject config) => app.Register(NetSession.Definition, LocalInput.Definition, SealSystem);

    public ValueTask StartAsync(PluginContext ctx, JsonObject config, CancellationToken cancellationToken = default)
    {
        var inputs = ctx.Registry.GetEntries(InputDefinition.Kind);
        List<BuildIssue> issues = [.. SharedWorld.Check(ctx.Registry)];
        if (inputs.Count > 1)
            issues.Add(new("net/inputs", $"The game has the inputs \"{inputs[0].Id}\" and \"{inputs[1].Id}\", and a player has one.", inputs[1].Plugin, inputs[1].Id, InputDefinition.Kind.Id, Hint: "Put the fields of both into one."));
        var fields = new JsonFields(config);
        var (least, most) = (fields.Integer("leastDelay"), fields.Integer("mostDelay"));
        if (least > most)
            issues.Add(new("net/delay", $"The leastDelay of \"icicle.net\" is {least}, and its mostDelay only {most}.", Name, Name, "plugin"));
        if (issues.Count > 0) throw new AppBuildError(issues);

        var local = new LocalInput();
        ctx.World.InsertObjectResource(LocalInput.Definition, local);
        var session = new NetSession(ctx, (least, most), inputs.Count == 0 ? null : inputs[0].Value, local);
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
