using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Core.Protocol;

/// <summary>Side-effect classification of an Inspection Protocol method call.</summary>
public enum InspectionEffect
{
    Read,
    Write,
    Control,
}

public static class InspectionEffectExtensions
{
    public static string ToWireName(this InspectionEffect effect) => effect switch
    {
        InspectionEffect.Read => "read",
        InspectionEffect.Write => "write",
        InspectionEffect.Control => "control",
        _ => throw new ArgumentOutOfRangeException(nameof(effect), effect, null),
    };

    /// <summary>
    /// Computes the effective call class: a <see cref="InspectionEffect.Read"/> method promotes to
    /// <see cref="InspectionEffect.Write"/> when any parameter named in <paramref name="writeParams"/> is supplied.
    /// </summary>
    public static InspectionEffect CallEffect(
        InspectionEffect declared,
        IReadOnlyList<string>? writeParams,
        JsonObject? parameters)
    {
        if (declared != InspectionEffect.Read || writeParams is null || writeParams.Count == 0 || parameters is null)
            return declared;
        foreach (var name in writeParams)
        {
            if (parameters.TryGetPropertyValue(name, out var val) && val is not null)
                return InspectionEffect.Write;
        }
        return InspectionEffect.Read;
    }
}

/// <summary>Client connection capabilities passed into an Inspection Method handler.</summary>
public sealed record InspectionConnection(
    Action<string, JsonObject>? Notify = null,
    CancellationToken CancellationToken = default)
{
    public static InspectionConnection None { get; } = new();
}

/// <summary>Invocation context supplied to an <see cref="InspectionMethodDefinition"/> handler.</summary>
/// <param name="App">The running game: its World, Assets and clock.</param>
/// <param name="Connection">Who called, to send notifications back.</param>
public sealed record InspectionContext(
    App App,
    InspectionConnection Connection)
{
    /// <summary>What the call may do: a call that is no Read is refused while the App is held.</summary>
    internal InspectionEffect Effect { get; init; }

    /// <summary>What the method does to the App. A Read that a param makes a write only writes a file, so it begins no tick.</summary>
    internal InspectionEffect Declared { get; init; }

    /// <summary>
    /// Runs <paramref name="section"/> on the calling thread as a turn on the World, as the handler was until its first
    /// await. An async handler touches the World or Assets after an await only in here, and re-reads anything it
    /// captured before the await.
    /// Throws BadState without running it once the App's disposal began, and for a write or control while the App is
    /// being rebuilt.
    /// </summary>
    public T BetweenSteps<T>(Func<T> section) => TryBetweenSteps(section, out var result)
        ? result
        : throw InspectionServer.Disposing("the call resumed after that and stopped before it touched the World");

    /// <summary>Runs <paramref name="section"/> like <see cref="BetweenSteps{T}"/>, but returns false instead once disposal began.</summary>
    internal bool TryBetweenSteps<T>(Func<T> section, out T result)
    {
        T value = default!;
        var ran = App.TryBetweenSteps(() =>
        {
            if (Effect != InspectionEffect.Read) AppDriver.TryGet(App)?.RefuseWhileHeld();
            if (Declared == InspectionEffect.Write) App.History?.RequirePresent();
            // What this writes is newer than every Change Feed cursor read since the last Step.
            if (Declared != InspectionEffect.Read) App.World.Tick = unchecked(App.World.Tick + 1);
            value = section();
        });
        result = value;
        return ran;
    }

    /// <inheritdoc cref="BetweenSteps{T}(Func{T})"/>
    public void BetweenSteps(Action section) => BetweenSteps(() =>
    {
        section();
        return true;
    });
}

/// <summary>
/// Registered JSON-RPC 2.0 Inspection Method (<c>icicle.inspection_method</c>).
/// Replacement is contract-locked: <see cref="Effect"/>, <see cref="WriteParams"/>,
/// <see cref="ParamsSchema"/>, and <see cref="ResultSchema"/> cannot change.
/// The handler gets params that passed <see cref="ParamsSchema"/>; one left out reads as the default the Schema gives it
/// (<see cref="JsonSchemaValidator.WithDefault"/>), which is also what <c>rpc.discover</c> shows.
/// </summary>
public sealed partial class InspectionMethodDefinition : IDefinedEntry
{
    [GeneratedRegex(@"^[a-z][a-z0-9]*\.[a-z][a-z0-9_]*$")]
    public static partial Regex MethodIdRegex();

    public static RegistryKind<InspectionMethodDefinition> Kind { get; } = new(
        "icicle.inspection_method",
        [Verb.Add, Verb.Replace],
        check: static m =>
        {
            if (!MethodIdRegex().IsMatch(m.Id))
                return "method names look like <Namespace>.<snake_case>, such as world.get_components";
            if (!JsonSchemaValidator.TryGetString(m.ParamsSchema["type"], out var t) || t != "object")
                return "its params must be an object Schema";
            var props = m.ParamsSchema["properties"] as JsonObject;
            if (m.WriteParams is not null)
            {
                foreach (var wp in m.WriteParams)
                {
                    if (props is null || !props.ContainsKey(wp))
                        return $"its write param \"{wp}\" is not one of its params";
                }
            }
            foreach (var (name, node) in props ?? [])
            {
                if (node is JsonObject schema && schema.TryGetPropertyValue("default", out var value) && JsonSchemaValidator.Validate(value, schema) is { } miss)
                    return $"the default of its param \"{name}\" {miss.Message}";
            }
            return null;
        },
        checkReplace: static (old, next) =>
        {
            if (next.Effect != old.Effect)
                return $"its effect must stay {old.Effect.ToWireName()}";
            var oldWp = old.WriteParams is null ? string.Empty : string.Join('\0', old.WriteParams);
            var nextWp = next.WriteParams is null ? string.Empty : string.Join('\0', next.WriteParams);
            if (!string.Equals(oldWp, nextWp, StringComparison.Ordinal))
                return $"its write params must stay {(old.WriteParams is { Count: > 0 } ? string.Join(", ", old.WriteParams) : "none")}";
            if (!string.Equals(JsonUtil.ToCompactJson(old.ParamsSchema), JsonUtil.ToCompactJson(next.ParamsSchema), StringComparison.Ordinal) ||
                !string.Equals(JsonUtil.ToCompactJson(old.ResultSchema), JsonUtil.ToCompactJson(next.ResultSchema), StringComparison.Ordinal))
            {
                return "its params and result Schemas must stay the same";
            }
            return null;
        });

    private readonly Func<JsonFields, InspectionContext, JsonNode?>? _syncHandler;
    private readonly Func<JsonFields, InspectionContext, ValueTask<JsonNode?>> _asyncHandler;

    private InspectionMethodDefinition(
        string id,
        string summary,
        InspectionEffect effect,
        JsonObject paramsSchema,
        JsonObject resultSchema,
        IReadOnlyList<string>? writeParams,
        Func<JsonFields, InspectionContext, JsonNode?>? syncHandler,
        Func<JsonFields, InspectionContext, ValueTask<JsonNode?>> asyncHandler)
    {
        Id = id;
        Summary = summary;
        Effect = effect;
        ParamsSchema = (JsonObject)paramsSchema.DeepClone();
        ResultSchema = (JsonObject)resultSchema.DeepClone();
        WriteParams = writeParams is null ? null : [.. writeParams];
        _syncHandler = syncHandler;
        _asyncHandler = asyncHandler;
    }

    public string Id { get; }
    public string Summary { get; }
    public InspectionEffect Effect { get; }
    public IReadOnlyList<string>? WriteParams { get; }
    public JsonObject ParamsSchema { get; }
    public JsonObject ResultSchema { get; }
    public bool IsSynchronous => _syncHandler is not null;

    public ValueTask<JsonNode?> InvokeAsync(JsonObject parameters, InspectionContext context) =>
        _asyncHandler(new JsonFields(parameters, ParamsSchema), context);

    public JsonNode? InvokeSync(JsonObject parameters, InspectionContext context) =>
        _syncHandler is not null
            ? _syncHandler(new JsonFields(parameters, ParamsSchema), context)
            : throw new InvalidOperationException($"Inspection method \"{Id}\" is asynchronous and cannot be polled synchronously.");

    IRegistryKind IDefinedEntry.Kind => Kind;
    public void Apply(IAppBuilder app) => app.Add(Kind, this);

    /// <summary>
    /// A method of the game that the Editor, <c>icicle rpc</c> and an MCP client call by name between two Steps, to read the game
    /// or to change it.
    /// </summary>
    /// <param name="id">Its name, with a namespace: <c>game.restart</c>.</param>
    /// <param name="summary">What it does, for whoever looks for a method.</param>
    /// <param name="effect">Whether it only reads or also changes something.</param>
    /// <param name="paramsSchema">The JSON Schema of the parameters; a call that does not match it is refused before the handler runs.</param>
    /// <param name="resultSchema">The JSON Schema of the result.</param>
    /// <param name="handler">Does the work and returns the result.</param>
    public static InspectionMethodDefinition DefineSync(
        string id,
        string summary,
        InspectionEffect effect,
        JsonObject paramsSchema,
        JsonObject resultSchema,
        Func<JsonFields, InspectionContext, JsonNode?> handler,
        IReadOnlyList<string>? writeParams = null) =>
        new(id, summary, effect, paramsSchema, resultSchema, writeParams, handler,
            (p, ctx) => ValueTask.FromResult(handler(p, ctx)));

    public static InspectionMethodDefinition DefineAsync(
        string id,
        string summary,
        InspectionEffect effect,
        JsonObject paramsSchema,
        JsonObject resultSchema,
        Func<JsonFields, InspectionContext, ValueTask<JsonNode?>> handler,
        IReadOnlyList<string>? writeParams = null) =>
        new(id, summary, effect, paramsSchema, resultSchema, writeParams, null, handler);

    public InspectionMethodDefinition WithHandler(Func<JsonFields, InspectionContext, JsonNode?> handler) =>
        DefineSync(Id, Summary, Effect, ParamsSchema, ResultSchema, handler, WriteParams);

    public InspectionMethodDefinition WithAsyncHandler(Func<JsonFields, InspectionContext, ValueTask<JsonNode?>> handler) =>
        DefineAsync(Id, Summary, Effect, ParamsSchema, ResultSchema, handler, WriteParams);
}
