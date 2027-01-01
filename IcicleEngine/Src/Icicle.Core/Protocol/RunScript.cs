using System.Text.Json.Nodes;

namespace Icicle.Core.Protocol;

public sealed record RunScriptStep(
    int Frame,
    string Call,
    JsonObject? Params = null,
    bool HasExpect = false,
    JsonNode? Expect = null);

public sealed record RunScript(
    string Format,
    IReadOnlyList<RunScriptStep> Steps,
    RunRecording? Recording = null)
{
    public const string CurrentFormat = "icicle.run@1";
}

public sealed record ExpectDifference(
    string Path,
    JsonNode? Expected,
    bool HasActual,
    JsonNode? Actual);

public sealed record ExpectOutcome(bool Ok, IReadOnlyList<ExpectDifference>? Diff = null);

public sealed record StepErrorOutcome(
    int Code,
    string Kind,
    string Message,
    string? Hint = null,
    string? Path = null,
    IReadOnlyList<string>? Candidates = null);

public sealed record StepOutcome(
    int Index,
    int Frame,
    string Call,
    JsonNode? Result = null,
    StepErrorOutcome? Error = null,
    ExpectOutcome? Expect = null);

public sealed record RunScriptReport(bool Ok, IReadOnlyList<StepOutcome> Steps);

/// <param name="DrawEvery">Every how many Steps one is drawn. The last one always is, and one before an input: the interface of the game is laid out as it is drawn, and hit where it was.</param>
/// <param name="GoOn">Goes on with a recording when its World comes out different, and leaves it to <see cref="ScriptRunner.Differs"/> to tell.</param>
public sealed record RunScriptOptions(double Dt = 1.0 / 60.0, bool ReadOnly = false, int DrawEvery = 1, bool GoOn = false)
{
    /// <summary>Says when a Step is made and has the function it is given make it; null when nothing but the script drives the App.</summary>
    public Func<MakeStep, Task>? Step { get; init; }
}

public sealed record ScriptRunnerHooks(
    Func<int, ValueTask>? BeforeStep = null,
    Func<int, ValueTask>? AfterStep = null);

/// <summary>TOML codec and expectation matcher for <c>icicle.run@1</c> verification scripts.</summary>
public static class RunScriptCodec
{
    private static readonly JsonObject RunSchema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["format"] = new JsonObject { ["const"] = RunScript.CurrentFormat },
            ["recording"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["parts"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" } },
                },
            },
            ["steps"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["frame"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                        ["call"] = new JsonObject { ["type"] = "string" },
                        ["params"] = new JsonObject { ["type"] = "object" },
                        ["expect"] = new JsonObject(),
                    },
                    ["required"] = JsonUtil.StringArray(["frame", "call"]),
                    ["additionalProperties"] = false,
                },
            },
        },
        ["required"] = JsonUtil.StringArray(["format"]),
        ["additionalProperties"] = false,
    };

    /// <summary>Parses a TOML <c>icicle.run@1</c> script, restoring <c>{ "$null" = true }</c> markers to JSON <see langword="null"/>.</summary>
    public static RunScript Read(string tomlText)
    {
        ArgumentNullException.ThrowIfNull(tomlText);
        JsonObject parsed;
        try { parsed = TomlParser.Parse(tomlText); }
        catch (TomlSyntaxError ex) { throw new IcicleError(IcicleErrorCodes.InvalidScript, $"Invalid Run Script: {ex.Message}"); }
        return FromJson((JsonObject)UnmarkNulls(parsed)!);
    }

    public static RunScript FromJson(JsonObject doc)
    {
        static IcicleError Invalid(string path, string why) =>
            new(IcicleErrorCodes.InvalidScript, $"Invalid Run Script: {(path.Length == 0 ? "it" : $"\"{path}\"")} {why}.", path: path);

        if (JsonSchemaValidator.Validate(doc, RunSchema) is { } mismatch) throw Invalid(mismatch.Path, mismatch.Message);

        var fmt = doc["format"]!.GetValue<string>();
        // Nobody may have pressed anything in a recording.
        var arr = doc["steps"] as JsonArray ?? (doc.ContainsKey("recording") ? [] : throw Invalid("steps", "is required"));
        var steps = new List<RunScriptStep>(arr.Count);
        for (var i = 0; i < arr.Count; i++)
        {
            var so = (JsonObject)arr[i]!;
            var step = new JsonFields(so, path: $"steps[{i}]", error: Invalid);
            var parameters = so["params"] as JsonObject;
            var hasExpect = so.TryGetPropertyValue("expect", out var expNode);
            if (hasExpect) ValidateExpect(expNode, $"steps[{i}].expect");
            steps.Add(new RunScriptStep(step.Integer("frame"), step.String("call"), parameters is null ? null : (JsonObject)parameters.DeepClone(), hasExpect, expNode?.DeepClone()));
        }
        var recording = doc["recording"] is JsonObject metadata ? RunRecording.Decode(metadata) : null;
        return new RunScript(fmt, steps, recording);
    }

    /// <summary>
    /// Emits canonical TOML text for <paramref name="script"/>, encoding <see langword="null"/> as <c>{ "$null" = true }</c>.
    /// One that <paramref name="continues"/> is the next piece of a recording, to be appended to the text of those before it.
    /// </summary>
    public static string Emit(RunScript script, bool continues = false)
    {
        ArgumentNullException.ThrowIfNull(script);
        var stepsArr = new JsonArray();
        foreach (var s in script.Steps)
        {
            var so = new JsonObject
            {
                ["frame"] = s.Frame,
                ["call"] = s.Call,
            };
            if (s.Params is not null) so["params"] = MarkNulls(s.Params);
            if (s.HasExpect) so["expect"] = MarkNulls(s.Expect);
            stepsArr.Add((JsonNode?)so);
        }
        var doc = new JsonObject();
        if (!continues) doc["format"] = script.Format;
        if (script.Recording is null || stepsArr.Count > 0) doc["steps"] = stepsArr;
        if (script.Recording?.Encode(continues) is { Count: > 0 } recording) doc["recording"] = recording;
        return TomlEmitter.Emit(doc, RunSchema);
    }

    public static void ValidateExpect(JsonNode? node, string path)
    {
        if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++) ValidateExpect(arr[i], $"{path}[{i}]");
            return;
        }
        if (node is not JsonObject obj) return;
        if (TryGetOperator(obj, out var op, out var arg))
        {
            var opPath = string.IsNullOrEmpty(path) ? op : $"{path}.{op}";
            switch (op)
            {
                case "$approx":
                    if (arg is not JsonArray pair || pair.Count != 2 ||
                        !JsonSchemaValidator.TryGetDouble(pair[0], out _) ||
                        !JsonSchemaValidator.TryGetDouble(pair[1], out _))
                    {
                        throw new IcicleError(IcicleErrorCodes.InvalidScript, $"Invalid Run Script: \"{opPath}\" must be [value, tolerance].", path: opPath);
                    }
                    return;
                case "$gte":
                case "$lte":
                    if (!JsonSchemaValidator.TryGetDouble(arg, out _))
                        throw new IcicleError(IcicleErrorCodes.InvalidScript, $"Invalid Run Script: \"{opPath}\" must be a number.", path: opPath);
                    return;
                default:
                    throw new IcicleError(IcicleErrorCodes.InvalidScript, $"Invalid Run Script: \"{opPath}\" is not $approx, $gte or $lte.", path: opPath);
            }
        }
        foreach (var (k, v) in obj)
            ValidateExpect(v, string.IsNullOrEmpty(path) ? k : $"{path}.{k}");
    }

    /// <summary>Matches <paramref name="actual"/> against <paramref name="expected"/> (subset objects, equal-length arrays, <c>$approx</c>/<c>$gte</c>/<c>$lte</c>).</summary>
    public static IReadOnlyList<ExpectDifference> Match(JsonNode? expected, JsonNode? actual, string path = "", bool hasActual = true)
    {
        var diffs = new List<ExpectDifference>();
        MatchInto(expected, actual, hasActual, path, diffs);
        return diffs;
    }

    private static void MatchInto(JsonNode? expected, JsonNode? actual, bool hasActual, string path, List<ExpectDifference> diffs)
    {
        void Miss() => diffs.Add(new ExpectDifference(path, expected?.DeepClone(), hasActual, hasActual ? actual?.DeepClone() : null));

        if (!hasActual)
        {
            Miss();
            return;
        }
        if (expected is JsonArray expArr)
        {
            if (actual is not JsonArray actArr || actArr.Count != expArr.Count)
            {
                Miss();
                return;
            }
            for (var i = 0; i < expArr.Count; i++)
                MatchInto(expArr[i], actArr[i], true, $"{path}[{i}]", diffs);
            return;
        }
        if (expected is not JsonObject expObj)
        {
            if (!JsonSchemaValidator.NodesEqual(expected, actual)) Miss();
            return;
        }
        if (TryGetOperator(expObj, out var op, out var arg))
        {
            if (!JsonSchemaValidator.TryGetDouble(actual, out var num))
            {
                Miss();
                return;
            }
            var ok = op switch
            {
                "$approx" => arg is JsonArray pair &&
                             JsonSchemaValidator.TryGetDouble(pair[0], out var target) &&
                             JsonSchemaValidator.TryGetDouble(pair[1], out var tol) &&
                             Math.Abs(num - target) <= tol,
                "$gte" => JsonSchemaValidator.TryGetDouble(arg, out var min) && num >= min,
                "$lte" => JsonSchemaValidator.TryGetDouble(arg, out var max) && num <= max,
                _ => false,
            };
            if (!ok) Miss();
            return;
        }
        if (actual is not JsonObject actObj)
        {
            Miss();
            return;
        }
        foreach (var (k, v) in expObj)
        {
            var nextPath = string.IsNullOrEmpty(path) ? k : $"{path}.{k}";
            var present = actObj.TryGetPropertyValue(k, out var av);
            MatchInto(v, av, present, nextPath, diffs);
        }
    }

    private static bool TryGetOperator(JsonObject obj, out string key, out JsonNode? arg)
    {
        if (obj.Count == 1)
        {
            foreach (var (k, v) in obj)
            {
                if (k.StartsWith('$'))
                {
                    key = k;
                    arg = v;
                    return true;
                }
            }
        }
        key = string.Empty;
        arg = null;
        return false;
    }

    private static JsonNode? UnmarkNulls(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonArray arr)
        {
            var next = new JsonArray();
            foreach (var item in arr) next.Add(UnmarkNulls(item));
            return next;
        }
        if (node is JsonObject obj)
        {
            if (obj.Count == 1 && obj.TryGetPropertyValue("$null", out var nv) &&
                JsonSchemaValidator.TryGetBool(nv, out var b) && b)
            {
                return null;
            }
            var next = new JsonObject();
            foreach (var (k, v) in obj) next[k] = UnmarkNulls(v);
            return next;
        }
        return node.DeepClone();
    }

    private static JsonNode MarkNulls(JsonNode? node)
    {
        if (node is null) return new JsonObject { ["$null"] = true };
        if (node is JsonArray arr)
        {
            var next = new JsonArray();
            foreach (var item in arr) next.Add(MarkNulls(item));
            return next;
        }
        if (node is JsonObject obj)
        {
            var next = new JsonObject();
            foreach (var (k, v) in obj) next[k] = MarkNulls(v);
            return next;
        }
        return node.DeepClone();
    }
}

/// <summary>
/// Frame-by-frame deterministic runner for a validated <see cref="RunScript"/>.
/// Settles <see cref="App.Assets"/> before every Step so World hashes stay deterministic.
/// </summary>
public sealed class ScriptRunner
{
    private readonly App _app;
    private readonly ProtocolSend _send;
    private readonly double _dt;
    private readonly int _drawEvery;
    private readonly Func<MakeStep, Task>? _step;
    private readonly RecordedSteps? _recorded;
    private readonly (int Index, RunScriptStep Step)[] _ordered;
    private readonly StepOutcome?[] _outcomes;
    private int _next;
    private int _done;

    public ScriptRunner(App app, RunScript script, RunScriptOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(script);
        if (script.Format != RunScript.CurrentFormat)
            throw new IcicleError(IcicleErrorCodes.InvalidScript, $"Invalid Run Script: \"format\" must be \"{RunScript.CurrentFormat}\".", path: "format");
        for (var i = 0; i < script.Steps.Count; i++)
        {
            var st = script.Steps[i];
            if (st.Frame < 0)
                throw new IcicleError(IcicleErrorCodes.InvalidScript, $"Invalid Run Script: \"steps[{i}].frame\" must be >= 0.", path: $"steps[{i}].frame");
            if (st.HasExpect) RunScriptCodec.ValidateExpect(st.Expect, $"steps[{i}].expect");
        }

        var opts = options ?? new RunScriptOptions();
        _app = app;
        (_dt, _drawEvery, _step) = (opts.Dt, opts.DrawEvery, opts.Step);
        _recorded = script.Recording is { } recording ? new(app, recording, opts.GoOn) : null;
        _send = app.Inspection.CreateHandler(new InspectionServeOptions(ReadOnly: opts.ReadOnly));
        _ordered = script.Steps
            .Select(static (s, i) => (Index: i, Step: s))
            .OrderBy(static x => x.Step.Frame)
            .ThenBy(static x => x.Index)
            .ToArray();
        _outcomes = new StepOutcome?[script.Steps.Count];
        _done = (int)app.World.GetResource(CoreResources.Time).Frame;

        if (_ordered.Length > 0 && _ordered[0].Step.Frame < _done)
        {
            var late = _ordered[0];
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                $"steps[{late.Index}] runs at frame {late.Step.Frame}, but the App has already run {_done} Steps.");
        }
    }

    public int Frame => _done;

    /// <inheritdoc cref="RecordedSteps.Differs"/>
    public int? Differs => _recorded?.Differs;

    /// <inheritdoc cref="RecordedSteps.LeftOut"/>
    internal IReadOnlyList<string> LeftOut => _recorded is not null && _done <= _recorded.Count ? _recorded.LeftOut : [];

    private async Task RunCallsAtAsync(int target, CancellationToken cancellationToken)
    {
        while (_next < _ordered.Length && _ordered[_next].Step.Frame == target)
        {
            var (index, step) = _ordered[_next++];
            var req = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = index,
                ["method"] = step.Call,
                ["params"] = step.Params?.DeepClone() ?? new JsonObject(),
            };
            var rawResp = await _send(JsonUtil.ToCompactJson(req), cancellationToken).ConfigureAwait(false);
            // A call that was broken off has an answer too, which says nothing about the game.
            cancellationToken.ThrowIfCancellationRequested();
            var resp = JsonNode.Parse(rawResp!)!.AsObject();
            if (resp["error"] is JsonObject eo)
            {
                var err = ProtocolClient.ParseErrorObject(eo);
                var errOut = new StepErrorOutcome(err.JsonRpcCode, err.Code, err.Message, err.Hint, err.Path, err.Candidates);
                var expOut = step.HasExpect ? new ExpectOutcome(false) : null;
                _outcomes[index] = new StepOutcome(index, step.Frame, step.Call, Error: errOut, Expect: expOut);
            }
            else
            {
                var result = resp["result"];
                ExpectOutcome? expOut = null;
                if (step.HasExpect)
                {
                    var diff = RunScriptCodec.Match(step.Expect, result);
                    expOut = diff.Count > 0 ? new ExpectOutcome(false, diff) : new ExpectOutcome(true);
                }
                _outcomes[index] = new StepOutcome(index, step.Frame, step.Call, Result: result?.DeepClone(), Expect: expOut);
            }
        }
    }

    public async Task<int> StepFrameAsync(ScriptRunnerHooks? hooks = null, CancellationToken cancellationToken = default)
    {
        await RunCallsAtAsync(_done, cancellationToken).ConfigureAwait(false);
        await _app.Assets.SettledAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (hooks?.BeforeStep is not null) await hooks.BeforeStep(_done).ConfigureAwait(false);
        var recorded = _recorded is not null && _done < _recorded.Count;
        var draw = (_done + 1) % _drawEvery == 0 || _done + 1 == _recorded?.Count || (_next < _ordered.Length && _ordered[_next].Step.Frame == _done + 1);
        if (recorded) _recorded!.Step(_done, draw);
        else if (_step is not null) await _step(plan => _app.Step(plan with { Draw = draw })).ConfigureAwait(false);
        else _app.Step(new StepPlan(_dt, draw));
        _done++;
        if (hooks?.AfterStep is not null) await hooks.AfterStep(_done).ConfigureAwait(false);
        await RunCallsAtAsync(_done, cancellationToken).ConfigureAwait(false);
        return _done;
    }

    public async Task<RunScriptReport> RunToAsync(int frames, ScriptRunnerHooks? hooks = null, CancellationToken cancellationToken = default)
    {
        await RunCallsAtAsync(_done, cancellationToken).ConfigureAwait(false);
        while (_done < frames) await StepFrameAsync(hooks, cancellationToken).ConfigureAwait(false);
        return GetReport();
    }

    public RunScriptReport GetReport()
    {
        var steps = _outcomes.Where(static s => s is not null).Cast<StepOutcome>().ToArray();
        var ok = steps.All(static s => s.Error is null && s.Expect?.Ok != false);
        return new RunScriptReport(ok, steps);
    }
}
