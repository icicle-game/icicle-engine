using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Tests;

internal static class Rpc
{
    /// <summary>
    /// Calls an Inspection Method the way a client outside the App does: both ways as JSON text, with parameters the
    /// method's Schema accepts. The result must be one its Schema describes. There is no timeout; the test steps the App.
    /// </summary>
    public static async Task<JsonNode?> CallRpcAsync(App app, string method, JsonObject? parameters = null)
    {
        var server = app.Inspection!;
        var result = await new ProtocolClient(server.CreateHandler(), Timeout.InfiniteTimeSpan).CallAsync(method, parameters);
        if (JsonSchemaValidator.Validate(result, server.Methods[method].ResultSchema) is { } mismatch)
            Assert.Fail($"The result of \"{method}\" does not match its Schema at \"{mismatch.Path}\": {mismatch.Message}");
        return result;
    }
}
