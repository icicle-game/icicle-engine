using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Vfx;
using Icicle.Render.Particles;

namespace Icicle.Editor.Tests;

public sealed class VfxGraphModelTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "IcicleEngine.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate IcicleEngine.slnx.");
    }

    [Fact]
    public void RealExampleVfxFilesRoundTripLosslesslyThroughTomlAndGraph()
    {
        var vfxDir = Path.Combine(FindRepoRoot(), "Examples", "FeatureGallery", "Assets", "Particles", "Vfx");
        var files = Directory.GetFiles(vfxDir, "*.vfx").OrderBy(static f => f, StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            var raw = File.ReadAllText(file);
            var doc = VfxGraphModel.ParseToml(raw);
            var graph = VfxGraphModel.BuildGraph(doc);
            Assert.NotEmpty(graph.Nodes);
            Assert.NotEmpty(graph.Wires);

            var emitted = VfxGraphModel.ToToml(doc);
            Assert.Contains("[[emitters]]", emitted, StringComparison.Ordinal);
            var reparsed = VfxGraphModel.ParseToml(emitted);

            Assert.True(
                JsonUtil.DeepEquals(doc, reparsed),
                $"TOML round-trip mismatch for {Path.GetFileName(file)}");

            var reGraph = VfxGraphModel.BuildGraph(reparsed);
            Assert.Equal(graph.Nodes.Length, reGraph.Nodes.Length);
            Assert.Equal<string>(graph.Wires.Select(static w => w.Id), reGraph.Wires.Select(static w => w.Id));
        }

        // Verify fountain.vfx specifically has collision nodes and both onCollision + onDeath sub-emitter event wires.
        var fountainDoc = VfxGraphModel.ParseToml(File.ReadAllText(Path.Combine(vfxDir, "fountain.vfx")));
        var fountainGraph = VfxGraphModel.BuildGraph(fountainDoc);
        Assert.Equal(6, VfxGraphModel.EmittersOf(fountainDoc).Length);
        Assert.Contains(fountainGraph.Nodes, static n => n.Id == "0:collision");
        Assert.Contains(fountainGraph.Nodes, static n => n.Id == "5:collision");
        Assert.DoesNotContain(fountainGraph.Nodes, static n => n.Id == "1:collision");

        var eventWires = fountainGraph.Wires.Where(static w => w.Type == VfxPinType.Event).ToArray();
        Assert.Equal(2, eventWires.Length);
        Assert.Contains(eventWires, static w => w.From == new VfxPinRef("0:collision", "collision") && w.To == new VfxPinRef("1:spawn", "trigger"));
        Assert.Contains(eventWires, static w => w.From == new VfxPinRef("0:forces", "death") && w.To == new VfxPinRef("2:spawn", "trigger"));
    }

    [Fact]
    public void GraphEditsEnforceConnectProblemsCycleDetectionAndReindexOnDelete()
    {
        var doc = new JsonObject
        {
            ["format"] = "icicle.vfx@1",
            ["emitters"] = new JsonArray(
                new JsonObject { ["name"] = "a" },
                new JsonObject { ["name"] = "b" }),
        };
        doc = VfxGraphModel.WithEmitter(doc);
        Assert.Equal(3, VfxGraphModel.EmittersOf(doc).Length);
        Assert.Equal("emitter_2", VfxGraphModel.EmittersOf(doc)[2]["name"]!.GetValue<string>());

        var graph = VfxGraphModel.BuildGraph(doc);
        VfxPinInfo Pin(string nodeId, string pinName) =>
            graph.Nodes.First(n => n.Id == nodeId).Pins.First(p => p.Pin == pinName);

        Assert.Equal(VfxConnectProblem.Direction, VfxGraphModel.ConnectProblem(doc, Pin("0:forces", "death"), Pin("1:forces", "death")));
        Assert.Equal(VfxConnectProblem.Type, VfxGraphModel.ConnectProblem(doc, Pin("0:spawn", "out"), Pin("1:spawn", "trigger")));
        Assert.Equal(VfxConnectProblem.Fixed, VfxGraphModel.ConnectProblem(doc, Pin("0:spawn", "out"), Pin("1:shape", "in")));
        Assert.Equal(VfxConnectProblem.Self, VfxGraphModel.ConnectProblem(doc, Pin("0:forces", "death"), Pin("0:spawn", "trigger")));
        Assert.Null(VfxGraphModel.ConnectProblem(doc, Pin("0:forces", "death"), Pin("1:spawn", "trigger")));

        // Wire 0 -> 1 -> 2; then 2 -> 0 must be rejected as cycle.
        var wired = VfxGraphModel.Connect(doc, Pin("0:forces", "death"), Pin("1:spawn", "trigger"));
        wired = VfxGraphModel.Connect(wired, Pin("1:forces", "death"), Pin("2:spawn", "trigger"));
        Assert.Equal(VfxConnectProblem.Cycle, VfxGraphModel.ConnectProblem(wired, Pin("2:forces", "death"), Pin("0:spawn", "trigger")));
        // Original doc must remain unmutated.
        Assert.Null(VfxGraphModel.ValueAt(VfxGraphModel.EmittersOf(doc)[1], "spawn", "subEmitter"));

        // Deleting emitter 0's spawn drops wire into emitter 1 and reindexes emitter 2's source from 1 to 0.
        var afterDelete = VfxGraphModel.WithoutNodes(wired, ["0:spawn"]);
        var kept = VfxGraphModel.EmittersOf(afterDelete);
        Assert.Equal(2, kept.Length);
        Assert.Null(VfxGraphModel.ValueAt(kept[0], "spawn", "subEmitter"));
        Assert.Equal(0L, VfxGraphModel.ValueAt(kept[1], "spawn", "subEmitter", "source")!.GetValue<long>());

        // Trying to delete every spawn keeps emitter 0 (minimum index).
        var keepOne = VfxGraphModel.WithoutNodes(afterDelete, ["0:spawn", "1:spawn"]);
        Assert.Single(VfxGraphModel.EmittersOf(keepOne));

        // Adding then deleting a collision node sets mode to "none" and clears onCollision sub-emitters.
        var withCol = VfxGraphModel.WithCollision(doc, 0);
        var colGraph = VfxGraphModel.BuildGraph(withCol);
        var colOut = colGraph.Nodes.First(n => n.Id == "0:collision").Pins.First(p => p.Pin == "collision");
        var trigIn = colGraph.Nodes.First(n => n.Id == "1:spawn").Pins.First(p => p.Pin == "trigger");
        withCol = VfxGraphModel.Connect(withCol, colOut, trigIn);
        var droppedCol = VfxGraphModel.WithoutNodes(withCol, ["0:collision"]);
        Assert.Equal("none", VfxGraphModel.ValueAt(VfxGraphModel.EmittersOf(droppedCol)[0], "update", "collision", "mode")!.GetValue<string>());
        Assert.Null(VfxGraphModel.ValueAt(VfxGraphModel.EmittersOf(droppedCol)[1], "spawn", "subEmitter"));

        // Disconnect clears trigger wire.
        var disconnected = VfxGraphModel.Disconnect(wired, 1);
        Assert.Null(VfxGraphModel.ValueAt(VfxGraphModel.EmittersOf(disconnected)[1], "spawn", "subEmitter"));
    }

    [Fact]
    public void ConnectRejectsAFifthSubEmitterOnOneSourceEmitter()
    {
        var doc = new JsonObject
        {
            ["format"] = "icicle.vfx@1",
            ["emitters"] = new JsonArray([.. Enumerable.Range(0, 6).Select(i => (JsonNode)new JsonObject { ["name"] = $"e{i}" })]),
        };
        VfxPinInfo Pin(JsonObject d, string nodeId, string pinName) =>
            VfxGraphModel.BuildGraph(d).Nodes.First(n => n.Id == nodeId).Pins.First(p => p.Pin == pinName);

        for (var i = 1; i <= 4; i++)
        {
            Assert.Null(VfxGraphModel.ConnectProblem(doc, Pin(doc, "0:forces", "death"), Pin(doc, $"{i}:spawn", "trigger")));
            doc = VfxGraphModel.Connect(doc, Pin(doc, "0:forces", "death"), Pin(doc, $"{i}:spawn", "trigger"));
        }

        Assert.Equal(
            VfxConnectProblem.TooManySubEmitters,
            VfxGraphModel.ConnectProblem(doc, Pin(doc, "0:forces", "death"), Pin(doc, "5:spawn", "trigger")));
        // Re-wiring one of the four existing sub-emitters to the same source stays allowed.
        Assert.Null(VfxGraphModel.ConnectProblem(doc, Pin(doc, "0:forces", "death"), Pin(doc, "4:spawn", "trigger")));
    }

    [Fact]
    public void GeometryHelpersTransformZoomFrameAndHitTest()
    {
        var view = new VfxView(100, 50, 1.0);
        var screenPt = new VfxVec2(200, 150);
        var before = VfxGraphModel.ToGraph(view, screenPt);
        var zoomed = VfxGraphModel.ZoomAt(view, screenPt, 4.0); // clamped to 2.0
        Assert.Equal(VfxGraphModel.MaxZoom, zoomed.Zoom);
        var after = VfxGraphModel.ToGraph(zoomed, screenPt);
        Assert.Equal(before.X, after.X, 6);
        Assert.Equal(before.Y, after.Y, 6);

        var curve = VfxGraphModel.WireCurve(new VfxVec2(0, 0), new VfxVec2(200, 0));
        Assert.Equal(5, curve.Length);
        Assert.Equal("w1", VfxGraphModel.WireAt([("w1", curve)], new VfxVec2(100, 2), tolerance: 5.0));
        Assert.Null(VfxGraphModel.WireAt([("w1", curve)], new VfxVec2(100, 20), tolerance: 5.0));
    }

    [Fact]
    public void DefaultDocumentRoundTripsThroughTomlVfxAssetAndBuildsValidGraph()
    {
        var doc = VfxGraphModel.DefaultDocument();
        Assert.Equal(VfxAsset.FormatV1, doc["format"]?.GetValue<string>());
        var emitters = VfxGraphModel.EmittersOf(doc);
        var emitter = Assert.Single(emitters);
        Assert.Equal("emitter_0", emitter["name"]?.GetValue<string>());

        var toml = VfxGraphModel.ToToml(doc);
        Assert.Contains("format = \"icicle.vfx@1\"", toml, StringComparison.Ordinal);
        Assert.Contains("[[emitters]]", toml, StringComparison.Ordinal);

        var reparsed = VfxGraphModel.ParseToml(toml);
        Assert.True(JsonUtil.DeepEquals(doc, reparsed));

        var effect = VfxAsset.ParseToml(toml);
        Assert.Equal(VfxAsset.FormatV1, effect.Format);
        Assert.Single(effect.Emitters);
        Assert.Equal("emitter_0", effect.Emitters[0].Name);

        var graph = VfxGraphModel.BuildGraph(reparsed);
        Assert.Equal(["0:spawn", "0:shape", "0:forces", "0:output"], graph.Nodes.Select(static n => n.Id).ToArray());
        Assert.Equal(3, graph.Wires.Length);
    }
}
