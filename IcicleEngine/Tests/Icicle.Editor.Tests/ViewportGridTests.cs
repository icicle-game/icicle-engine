using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Dock;
using Icicle.Editor.Viewport;

namespace Icicle.Editor.Tests;

/// <summary>The plane the Viewport asks the App to draw the Ground Grid in.</summary>
public sealed class ViewportGridTests
{
    private static JsonObject View(string path, JsonArray projection) => new()
    {
        ["views"] = new JsonArray(new JsonObject
        {
            ["window"] = "main",
            ["path"] = path,
            ["transform"] = new JsonArray([.. TransformMath.GlobalMatrix(new TransformData(
                new Vector3(0, 0, 10), Vector4.UnitW, Vector3.One)).Select(static v => (JsonNode)v)]),
            ["projection"] = projection,
        }),
    };

    private static async Task<RealAppRig> StartAsync(string path, JsonArray projection)
    {
        var apps = new RealAppRig();
        apps.Faked["render.view_info"] = _ => View(path, (JsonArray)projection.DeepClone());
        var panel = new ViewportPanel(new ViewportPanelOptions(
            apps.Play, apps.Selection, () => apps.Surface, () => { }, () => { }, new CorePanelTestHarness.StubFeed()));
        await apps.StartAsync();
        apps.Show((PanelIds.Viewport, panel));
        await apps.UntilAsync(() => panel.State().Viewports[0].Camera is not null);
        return apps;
    }

    private static async Task<string> PlaneAsync(RealAppRig apps, string? view)
    {
        if (view is not null) await apps.RunAsync("viewport.view", new JsonObject { ["view"] = view });
        await apps.SettleAsync();
        return apps.Sent("render.set_grid")[^1]["grid"]!["plane"]!.GetValue<string>();
    }

    private static JsonArray Perspective => [1, 0, 0, 0, 0, 1.732, 0, 0, 0, 0, 0.0002, -1, 0, 0, 0.1, 0];
    private static JsonArray Orthographic => [0.2, 0, 0, 0, 0, 0.2, 0, 0, 0, 0, 0.0005, 0, 0, 0, 0.5, 1];

    [Fact]
    public async Task TheGridLiesInThePlaneThePresetViewFacesAndOnTheGroundOtherwise()
    {
        await using var apps = await StartAsync("icicle.forwardPlus", Perspective);

        var planes = new List<string> { await PlaneAsync(apps, null) };
        foreach (var view in new[] { "front", "back", "right", "left", "top", "bottom", "perspective" }) planes.Add(await PlaneAsync(apps, view));

        Assert.Equal(["xz", "xy", "xy", "yz", "yz", "xz", "xz", "xz"], planes);
    }

    [Fact]
    public async Task TheGridOfATwoDimensionalSceneLiesInItsPlane()
    {
        await using var apps = await StartAsync("icicle.2d", Orthographic);

        Assert.Equal(["xy", "xy", "xz"], [await PlaneAsync(apps, null), await PlaneAsync(apps, "perspective"), await PlaneAsync(apps, "top")]);
    }
}
