using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Tests;

/// <summary>Holds the Inspection Methods of an App to one answer for a number, however it was written or made.</summary>
internal static class ParamForms
{
    private static readonly (string Name, Func<long, JsonNode> Make)[] Forms =
    [
        ("2", static n => JsonNode.Parse($"{n}")!),
        ("2.0", static n => JsonNode.Parse($"{n}.0")!),
        ("2e0", static n => JsonNode.Parse($"{n}e0")!),
        ("int", static n => JsonValue.Create(checked((int)n))),
        ("long", static n => JsonValue.Create(n)),
        ("uint", static n => JsonValue.Create(checked((uint)n))),
        ("ulong", static n => JsonValue.Create(checked((ulong)n))),
        ("short", static n => JsonValue.Create(checked((short)n))),
        ("byte", static n => JsonValue.Create(checked((byte)n))),
        ("double", static n => JsonValue.Create((double)n)),
        ("float", static n => JsonValue.Create((float)n)),
        ("decimal", static n => JsonValue.Create((decimal)n)),
    ];

    /// <summary><paramref name="sample"/> once per form, with every number of it in that form.</summary>
    public static IEnumerable<(string Form, JsonObject Params)> Of(JsonObject sample) =>
        Forms.Select(form => (form.Name, (JsonObject)WithNumbers(sample, form.Make)!));

    /// <summary>
    /// Calls each method of <paramref name="samples"/> once per form, in a new App each time, with every number of its
    /// params in that form. The samples hold whole numbers from 0 to 255, and cover each method of the App whose params Schema
    /// has a number, or of <paramref name="namespaces"/> when given.
    /// </summary>
    public static async Task AssertOneAnswerAsync(Func<Task<App>> newApp, IReadOnlyDictionary<string, JsonObject> samples, params string[] namespaces)
    {
        await using (var app = await newApp()) AssertCovered(app, samples.Keys, namespaces);
        var wrong = new List<string>();
        foreach (var (method, sample) in samples)
        {
            string? plain = null;
            foreach (var (form, parameters) in Of(sample))
            {
                await using var app = await newApp();
                var answer = await AnswerAsync(app, method, parameters);
                plain ??= answer;
                if (answer != plain) wrong.Add($"{method} with {form}: {answer}, not {plain}");
                else if (answer.StartsWith("error", StringComparison.Ordinal)) wrong.Add($"{method}: its sample is refused: {answer}");
            }
        }
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    /// <summary>Fails for each method of the App, or of <paramref name="namespaces"/> when given, whose params Schema has a number and that is not in <paramref name="sampled"/>.</summary>
    public static void AssertCovered(App app, IEnumerable<string> sampled, params string[] namespaces) =>
        Assert.Empty(app.Inspection!.Methods.Values
            .Where(m => TakesNumber(m.ParamsSchema) && (namespaces.Length == 0 || namespaces.Contains(m.Id.Split('.')[0])))
            .Select(static m => m.Id).Except(sampled));

    /// <summary>The result of a call as text, with every whole number written the same way, or its error.</summary>
    public static async Task<string> AnswerAsync(App app, string method, JsonObject parameters)
    {
        try
        {
            var result = await app.Inspection!.CreateDirectTransport().CallNodeAsync(method, parameters);
            return JsonUtil.ToCompactJson(WithNumbers(result, static n => JsonValue.Create(n)));
        }
        catch (IcicleError ex)
        {
            return $"error {ex.Code} at {ex.Path}: {ex.Message}";
        }
    }

    /// <summary>Whether <paramref name="schema"/> has a number anywhere.</summary>
    public static bool TakesNumber(JsonNode? schema) => schema switch
    {
        JsonObject obj => obj["type"] is { } type && JsonUtil.ToCompactJson(type) is var t && (t.Contains("\"number\"") || t.Contains("\"integer\""))
            || obj.Any(static p => TakesNumber(p.Value)),
        JsonArray arr => arr.Any(TakesNumber),
        _ => false,
    };

    private static JsonNode? WithNumbers(JsonNode? node, Func<long, JsonNode> make) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, WithNumbers(p.Value, make)))),
        JsonArray arr => new JsonArray([.. arr.Select(item => WithNumbers(item, make))]),
        JsonValue value when value.GetValueKind() == JsonValueKind.Number
            && double.Parse(value.ToJsonString(), CultureInfo.InvariantCulture) is var n && Math.Truncate(n) == n => make((long)n),
        _ => node?.DeepClone(),
    };
}
