using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Extract;
using Icicle.Tests;

namespace Icicle.UI.Tests;

/// <summary>What the <c>ui.*</c> methods make of the values they are given.</summary>
public sealed class UiParamsTests
{
    /// <summary>An App without a GPU that has a UI on image 2.</summary>
    private static async Task<App> NewAppAsync()
    {
        var app = App.Create(new AppOptions([InspectionPlugin.Instance, RenderPlugins.Default, UiPlugin.Plugin], ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!
            .SetImageUi(2, new UiTree(new UiNode { Key = "root", Role = UiRole.Group, Children = [new UiNode { Key = "child", Role = UiRole.Button }] }, 64, 64));
        return app;
    }

    [Fact]
    public Task EveryMethodGivesOneAnswerForEveryFormOfANumber() => ParamForms.AssertOneAnswerAsync(NewAppAsync, new Dictionary<string, JsonObject>
    {
        ["ui.tree"] = new() { ["image"] = 2, ["depth"] = 1 },
    }, "ui");
}
