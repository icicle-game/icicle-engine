using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Tests;

namespace Icicle.Audio.Tests;

/// <summary>What the <c>audio.*</c> methods make of the values they are given.</summary>
public sealed class AudioParamsTests
{
    /// <summary>An App with one loaded clip and an Entity 0 that plays it.</summary>
    private static async Task<App> NewAppAsync(AppMode mode = AppMode.Play)
    {
        var files = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var app = App.Create(new AppOptions([InspectionPlugin.Instance, new PluginDefinition("test.files", register: [files]), AudioPlugin.Instance],
            ExecutorMode: ExecutorMode.Single,
            Mode: mode));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        app.World.Spawn(AudioComponents.AudioSource.Init(("clip", clip), ("state", "playing")));
        app.Step(0.1);
        return app;
    }

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    [Fact]
    public Task EveryMethodGivesOneAnswerForEveryFormOfANumber() => ParamForms.AssertOneAnswerAsync(static () => NewAppAsync(AppMode.Edit), new Dictionary<string, JsonObject>
    {
        ["audio.set_bus"] = Json("""{"bus":"sfx","gain":2}"""),
        ["audio.play"] = Json("""{"entity":0,"gain":2,"pitch":2,"offset":1}"""),
        ["audio.listen"] = Json("""{"position":[1,2,3],"rotation":[0,0,0,1]}"""),
        ["audio.pause"] = Json("""{"entity":0}"""),
        ["audio.resume"] = Json("""{"entity":0}"""),
        ["audio.stop"] = Json("""{"voiceId":1}"""),
    }, "audio");

    [Fact]
    public async Task PlayGivesTheSourceTheValuesOfEveryNumberType()
    {
        await using var app = await NewAppAsync();
        await app.Inspection.CreateDirectTransport().CallNodeAsync("audio.play",
            new JsonObject { ["entity"] = 0, ["gain"] = JsonValue.Create((byte)2), ["pitch"] = JsonValue.Create((short)3) });
        var source = app.World.Get<AudioSource>(new Entity(0));
        Assert.Equal((2f, 3f), (source.Gain, source.Pitch));
    }

    [Theory]
    [InlineData("audio.set_bus", """{"bus":"sfx","gain":-0.1}""", "gain")]
    [InlineData("audio.set_bus", """{"bus":"sfx","gain":1e300}""", "gain")]
    [InlineData("audio.play", """{"entity":0,"pitch":1e300}""", "pitch")]
    [InlineData("audio.play", """{"clip":"icicle.scene:foo.scene"}""", "clip")]
    [InlineData("audio.play", """{"clip":"../a.wav"}""", "clip")]
    [InlineData("audio.listen", """{"position":[0,0],"rotation":[0,0,0,1]}""", "position")]
    [InlineData("audio.listen", """{"position":[0,0,0]}""", "rotation")]
    public async Task AValueAMethodCannotHoldIsRefusedByItsKey(string method, string parameters, string path)
    {
        await using var app = await NewAppAsync(AppMode.Edit);
        var error = await Assert.ThrowsAsync<IcicleError>(() => new ProtocolClient(app.Inspection.CreateHandler()).CallAsync(method, Json(parameters)));
        Assert.Equal((IcicleErrorCodes.InvalidParams, path), (error.Code, error.Path));
    }
}
