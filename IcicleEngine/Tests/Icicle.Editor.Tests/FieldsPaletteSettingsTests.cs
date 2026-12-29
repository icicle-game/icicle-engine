using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Dnd;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Palette;
using Icicle.Editor.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Settings;
using Icicle.Editor.Undo;
using Icicle.Editor.Viewport;
using Icicle.Gpu;
using Icicle.Render;
using Icicle.Render.Extract;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using Xunit;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

public sealed class FieldsPaletteSettingsTests
{
    private sealed class StubServices(ISelectionStore selection) : IEditorServices
    {
        public ISelectionStore Selection => selection;
        public string World => "default";
        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            Task.FromResult<JsonNode?>(new JsonObject());
        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec) =>
            Task.FromResult((false, default(T)));
        public Task<string?> InputBoxAsync(InputBoxSpec spec) => Task.FromResult<string?>(null);
        public void Status(Func<MessageCatalog, string> receipt) { }
        public void Toast(EditorToast toast) { }
    }

    private sealed class DoubleTarget(UndoStack undo) : IFieldTarget<double, double, double>
    {
        public double Current { get; set; } = 10.0;
        public int Previews { get; private set; }
        public int Writes { get; private set; }
        public int Reverts { get; private set; }

        public string Key => "pos.x";
        public UndoLabel Label => _ => "Move X";
        public UndoStack Undo => undo;
        public double Start() => Current;
        public double Next(double from, Func<double, double> apply) => apply(from);
        public Task PreviewAsync(double next, IUndoRecorder group)
        {
            Previews++;
            var before = Current;
            Current = next;
            group.Record(UndoWrite.FromInverse([new JsonObject { ["v"] = before }]));
            return Task.CompletedTask;
        }
        public Task WriteAsync(double next, IUndoRecorder group)
        {
            Writes++;
            var before = Current;
            Current = next;
            group.Record(UndoWrite.FromInverse([new JsonObject { ["v"] = before }]));
            return Task.CompletedTask;
        }
        public Task RevertAsync() { Reverts++; return Task.CompletedTask; }
    }

    private sealed class StubPaletteHost(EditorCommandRegistry registry) : IPaletteHost
    {
        public List<string> Ran { get; } = [];
        public int Rebuilds { get; private set; }
        public List<QuickPickItem<Action>> AssetItems { get; } = [];
        public List<QuickPickItem<Action>> EntityItems { get; } = [];

        public EditorCommandRegistry Registry => registry;
        public ImmutableArray<string> KeysOf(EditorCommand command) => command.Keys;
        public IReadOnlyList<string> Recent() => [];
        public void Run(string commandId) => Ran.Add(commandId);
        public void Rebuild() => Rebuilds++;
        public void Reveal(int index) { }
        public double? WidthOf(string nodeId) => 360.0;
        public void Focus(string nodeId) { }
        public IReadOnlyList<QuickPickItem<Action>> Prefixed(PalettePrefix prefix) =>
            prefix == PalettePrefix.Asset ? AssetItems : EntityItems;
    }

    private sealed class StubMenuController : IMenuController
    {
        public string? Popup => null;
        public void Open(MenuSpec spec) { }
        public void Close() { }
        public void Context(IReadOnlyList<MenuEntry> entries, double x, double y, bool keyboard = false) { }
        public MenuButtonHandlers Button(Func<IReadOnlyList<MenuEntry>> entries) =>
            new(_ => { }, _ => { }, _ => { }, _ => { });
        public void Frame() { }
        public IReadOnlyList<UiNode> Nodes(BuildContext ctx) => [];
    }

    private sealed class StubFeed : IStatusFeedSnapshot
    {
        public int Errors => 0;
        public int Warnings => 0;
        public string? Problem => null;
        public JobProgress? Jobs => null;
        public double? Fps => 60.0;
        public GpuStatusInfo? Gpu => new("RTX 4080", "high", false);
        public ActiveUpscalerInfo? Upscaler => new("tsr", 0.75);
        public WindowUpscalingInfo? Upscaling => new(true, "tsr", "quality", 0.75);
        public string? MissingUpscaler => null;
    }

    private sealed class StubSettingsHost(
        EditorCommandRegistry registry,
        AppearanceController appearance,
        Dictionary<string, ImmutableArray<string>> bindings,
        IStatusFeedSnapshot? feed = null) : ISettingsHost
    {
        public int Rebuilds { get; private set; }
        public string? LastError { get; set; }
        public EditorCommandRegistry Registry => registry;
        public IMenuController Menus { get; } = new StubMenuController();
        public AppearanceController Appearance => appearance;
        public UiSurface? Surface() => null;
        public ImmutableArray<string> KeysOf(EditorCommand command) =>
            bindings.TryGetValue(command.Id, out var k) ? k : [];
        public bool Rebound(string id) => bindings.ContainsKey(id);
        public ViewportSettingsSnapshot Viewport() => new(
            Viewports: [new EditorViewportState("main", "main", "lit", new EditorCameraState([0, 0, 5], [0, 0, 0, 1], new EditorCameraProjectionState("perspective", 0.1, 1000, FovY: 60), null, 5, 4))],
            FocusedCell: 0,
            Snap: new EditorSnapState(new EditorSnapAxisState(true, 0.5), new EditorSnapAxisState(false, 15.0)),
            Show: new EditorShowState(true, true, true, false));
        public bool FocusGameView() => true;
        public IStatusFeedSnapshot Feed { get; } = feed ?? new StubFeed();
        public string? UpscalingError() => LastError;
        public void Rebuild() => Rebuilds++;
    }

    private static BuildContext MakeCtx()
    {
        var tokens = DesignTokens.Resolve(UiThemes.BuiltinTheme(UiThemes.DefaultThemeId)!, Density.Default);
        return new BuildContext(tokens, MessageCatalog.EnUs, id => new UiTooltip(id));
    }

    private static UiNode? FindByKey(UiNode root, string key)
    {
        if (root.Key == key) return root;
        if (root.Children is null) return null;
        foreach (var child in root.Children)
        {
            var found = FindByKey(child, key);
            if (found is not null) return found;
        }
        return null;
    }

    [Fact]
    public void NumberFieldMathEvaluatesExpressionsScrubsClampsAndFormats()
    {
        Assert.Equal(7.0, NumberFieldMath.Evaluate("1 + 2 * 3").Value, 6);
        Assert.Equal(Math.PI, NumberFieldMath.Evaluate("pi").Value, 6);
        Assert.Equal(90.0, NumberFieldMath.Evaluate("(pi / 2) rad", unit: "°").Value, 3);
        Assert.Equal(15.0, NumberFieldMath.Evaluate("+= 5", current: 10.0).Value, 6);
        Assert.NotNull(NumberFieldMath.Evaluate("1 +").Error);

        var softSpec = new NumberSpec(Min: -100, Max: 100, SoftMin: 0, SoftMax: 10);
        Assert.Equal(10.0, NumberFieldMath.ScrubValue(softSpec, 8.0, 50.0, 0.1));
        Assert.Equal(42.0, NumberFieldMath.TypedValue(softSpec, 42.0));
        Assert.Equal(100.0, NumberFieldMath.TypedValue(softSpec, 250.0));

        Assert.Equal(10.0, NumberFieldMath.ModifierFactor(InputModifier.Shift));
        Assert.Equal(0.1, NumberFieldMath.ModifierFactor(InputModifier.Control), 6);
        Assert.Equal("5", NumberFieldMath.FormatNumber(5.2, new NumberSpec(Integer: true)));
        Assert.Equal("0", NumberFieldMath.FormatNumber(-0.0, new NumberSpec(Integer: true)));
    }

    [Fact]
    public async Task FieldGesturesMergesBurstStepsAndHandlesDragCancel()
    {
        var now = 0.0;
        var selection = new SelectionModel();
        double? lastUndoValue = null;
        var undo = new UndoStack(ops =>
        {
            lastUndoValue = ops[^1]["v"]?.GetValue<double>();
            return Task.FromResult<IReadOnlyList<JsonObject>>([]);
        }, selection);
        var target = new DoubleTarget(undo);
        var gestures = new FieldGestures(() => now, _ => { }, () => 400.0);

        // Two rapid steps within 400ms merge into one Undo entry
        await gestures.EditAsync(target, new FieldEdit<double>(FieldPhase.Step, v => v + 1));
        now = 100.0;
        await gestures.EditAsync(target, new FieldEdit<double>(FieldPhase.Step, v => v + 1));
        Assert.Equal(12.0, target.Current);
        Assert.Equal(1, undo.Depth);

        // Drag preview + cancel restores before value
        await gestures.EditAsync(target, new FieldEdit<double>(FieldPhase.Drag, v => v + 5));
        Assert.True(gestures.Active);
        Assert.Equal(17.0, target.Current);
        await gestures.EditAsync(target, new FieldEdit<double>(FieldPhase.Cancel, v => v));
        Assert.False(gestures.Active);
        Assert.Equal(1, target.Reverts);
        Assert.Equal(12.0, lastUndoValue);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ARowOfAVectorIsAsHighAsItsNumbersAtEveryWidth(int count)
    {
        var ctx = MakeCtx();
        var fields = new EditorFields(new FieldsOptions(() => { }, () => null));
        var tree = new UiTree(
            new UiNode
            {
                Key = "root",
                Style = new UiStyle { FlexDirection = FlexDirection.Column, Width = DimensionValue.Percent(100), AlignItems = AlignItems.Stretch },
                Children = [fields.Vector(ctx, new VectorFieldSpec("v", "Radii", new FieldValue<double>[count], _ => { }, DefaultValue: new double[count]))],
            },
            height: 400);
        for (var width = 200.0; width <= 500.0; width++)
        {
            tree.Width = width;
            tree.Invalidate();
            tree.Layout(null);
            var row = tree.FindKey("v")!;
            for (var i = 0; i < count; i++)
            {
                var number = tree.FindKey($"v.{i}")!;
                Assert.True(number.Y >= row.Y && number.Y + number.Height <= row.Y + row.Height, $"Number {i} is outside of its row at {width}");
            }
            // None of four is alone in a line.
            if (count == 4) Assert.Equal(tree.FindKey("v.2")!.Y, tree.FindKey("v.3")!.Y);
        }
    }

    [Fact]
    public void EditorFieldsRendersAllWidgetsHandlesQuatRoundTripAndRatioLock()
    {
        var ctx = MakeCtx();
        var fields = new EditorFields(new FieldsOptions(() => { }, () => null));

        // Quaternion <-> Euler round-trip
        var q = EditorFields.EulerDegToQuat([30.0, -45.0, 60.0]);
        var euler = EditorFields.QuatToEulerDeg(q);
        Assert.Equal(30.0, euler[0], 2);
        Assert.Equal(-45.0, euler[1], 2);
        Assert.Equal(60.0, euler[2], 2);

        // Vec3 with ratio lock scales other axes proportionally
        double[]? updated = null;
        var vecNode = fields.Vec3(ctx, new VectorFieldSpec(
            "scale", "Scale", [2.0, 4.0, 6.0],
            e => updated = e.Apply([2.0, 4.0, 6.0]),
            DefaultValue: [1.0, 1.0, 1.0],
            Lock: new VectorLockSpec(true, () => { })));
        Assert.NotNull(FindByKey(vecNode, "lock"));
        Assert.NotNull(FindByKey(vecNode, "reset"));
        var xCell = FindByKey(vecNode, "scale.0")!;
        xCell.OnKeyDown!(new UiKeyEvent("c", "ArrowUp", "ArrowUp", InputModifier.None, false, "Up", () => { }));
        Assert.NotNull(updated);
        Assert.True(updated![0] > 2.0);
        Assert.Equal(2.0, updated[1] / updated[0], 2);
        Assert.Equal(3.0, updated[2] / updated[0], 2);

        // Render every remaining widget variant (verifies zero missing i18n keys)
        Assert.NotNull(fields.Text(ctx, new TextFieldSpec("name", "Name", "Hero", _ => { }, DefaultValue: "Default")));
        Assert.NotNull(fields.Int(ctx, new NumberFieldSpec("count", "Count", FieldValue<double>.Mixed, _ => { })));
        Assert.NotNull(fields.Float(ctx, new NumberFieldSpec("mass", "Mass", 1.5, _ => { }, DefaultValue: 1.0)));
        Assert.NotNull(fields.Quat(ctx, "rot", "Rotation", q, _ => { }));
        Assert.NotNull(fields.Checkbox(ctx, new FieldSpec<bool>("vis", "Visible", true, _ => { }, HasDefault: true, DefaultValue: false)));
        Assert.NotNull(fields.Toggle(ctx, new FieldSpec<bool>("cast", "Cast Shadows", false, _ => { })));
        Assert.NotNull(fields.Dropdown(ctx, new DropdownFieldSpec("mode", "Mode", "a", [new("a", "Alpha"), new("b", "Beta")], _ => { })));
        Assert.NotNull(fields.Slider(ctx, new SliderFieldSpec("rough", "Roughness", 0.5, 0, 1, _ => { })));
        Assert.NotNull(fields.Color(ctx, new ColorFieldSpec("albedo", "Albedo", new UiColor(0.2, 0.5, 0.8, 1.0), _ => { }, ColorFormat.Hex)));
        Assert.NotNull(fields.Color(ctx, new ColorFieldSpec("tint", "Tint", new UiColor(0.2, 0.5, 0.8, 1.0), _ => { }, ColorFormat.Oklch)));

        string? droppedAsset = null;
        var assetNode = fields.Asset(ctx, new AssetFieldSpec(
            "mesh", "Mesh", "icicle.mesh:a.glb", "icicle.mesh",
            new AssetKindLook(IconName.Mesh, UiColor.White, "Mesh"),
            new ShownAsset("a.glb"), _ => { },
            e => droppedAsset = e.Apply(null),
            HasDefault: true));
        var assetBtn = FindByKey(assetNode, "asset")!;
        var meshPayload = DragPayloads.Assets(["hero.glb"], ["icicle.mesh"], "hero.glb");
        Assert.Equal(UiDropEffect.Link, assetBtn.Drop!.Accept(meshPayload, (0, 0))?.Effect);
        assetBtn.Drop.OnDrop(meshPayload, (0, 0), UiDropEffect.Link);
        Assert.Equal("icicle.mesh:hero.glb", droppedAsset);

        string? droppedEntity = null;
        var entityNode = fields.EntityRef(ctx, new EntityFieldSpec(
            "target", "Target", FieldValue<string?>.Of(null), _ => { },
            e => droppedEntity = e.Apply(null)));
        var entityBtn = FindByKey(entityNode, "entity")!;
        var entPayload = DragPayloads.Entities(["hero"], "hero");
        Assert.Equal(UiDropEffect.Link, entityBtn.Drop!.Accept(entPayload, (0, 0))?.Effect);
        entityBtn.Drop.OnDrop(entPayload, (0, 0), UiDropEffect.Link);
        Assert.Equal("hero", droppedEntity);

        Assert.NotNull(fields.Flags(ctx, new FlagsFieldSpec("layers", "Layers", 0b01, [new("Default", 1), new("UI", 2)], _ => { })));
        var curveNode = fields.Curve(ctx, new CurveFieldSpec("size", "Size", new CurvePoint[] { new(0, 0), new(1, 1) }, _ => { }));
        var canvas = FindByKey(curveNode, "curve")!;
        Assert.Single(canvas.VectorPaths!);
    }

    [Fact]
    public void EditorFieldsResponsiveLabelWidthClampsAcrossWidthsWhilePreservingFixedLabelWidth()
    {
        var ctx = MakeCtx();
        var responsive = new EditorFields(new FieldsOptions(
            () => { },
            () => null,
            LabelPercent: 38.0,
            MinLabelWidth: 108.0,
            MaxLabelWidth: 168.0));
        var fixedFields = new EditorFields(new FieldsOptions(
            () => { },
            () => null,
            LabelWidth: 200.0));

        double LayoutLabelWidth(EditorFields f, double containerWidth)
        {
            var tree = new UiTree(
                _ => new UiNode
                {
                    Key = "root",
                    Style = new UiStyle { Width = DimensionValue.Percent(100), Height = 60, FlexDirection = FlexDirection.Column },
                    Children =
                    [
                        f.Number(ctx, new NumberFieldSpec("radius", "Debug Probe Radius", 0.15, _ => { })),
                    ],
                },
                width: containerWidth,
                height: 60);
            tree.Build();
            tree.Layout();
            var labelLayout = tree.FindKey("label")!;
            return labelLayout.Width;
        }

        // Narrow: 38% of 240 = 91.2 -> clamped to min 108
        Assert.Equal(108.0, LayoutLabelWidth(responsive, 240.0), 1);
        // Medium: 38% of 360 = 136.8 -> proportional between 108 and 168
        Assert.Equal(136.8, LayoutLabelWidth(responsive, 360.0), 1);
        // Wide: 38% of 520 = 197.6 -> clamped to max 168
        Assert.Equal(168.0, LayoutLabelWidth(responsive, 520.0), 1);

        // Fixed callers (e.g. SettingsModal with LabelWidth: 200) keep exact pixel width regardless of container width.
        Assert.Equal(200.0, LayoutLabelWidth(fixedFields, 240.0), 1);
        Assert.Equal(200.0, LayoutLabelWidth(fixedFields, 520.0), 1);
    }

    [Fact]
    public void EditorFieldsLabelTooltipAttachesToLabelAndTriggersOnHover()
    {
        var ctx = MakeCtx();
        var tip = new UiTooltip("Probe Relocation", Description: "Shifts probes out of geometry.", Data: ["relocationEnabled"]);
        UiSurface? surf = null;
        var fields = new EditorFields(new FieldsOptions(() => { }, () => surf));

        var tree = new UiTree(
            _ => new UiNode
            {
                Key = "root",
                Style = new UiStyle { Width = 360, Height = 60, FlexDirection = FlexDirection.Column },
                Children =
                [
                    fields.Checkbox(ctx, new FieldSpec<bool>(
                        "relocationEnabled",
                        "Probe Relocation",
                        true,
                        _ => { },
                        LabelTooltip: tip,
                        LabelVerbatim: true)),
                ],
            },
            width: 360,
            height: 60);
        surf = new UiSurface(tree, new UiSurfaceOptions(Now: () => 0.0));
        tree.Build();
        tree.Layout();

        var labelBox = tree.FindKey("label")!;
        var textBox = tree.FindKey("text")!;
        Assert.Equal(tip, labelBox.Node.Tooltip);
        Assert.True(textBox.Node.Text!.Verbatim);

        // Hovering over the label text resolves the tooltip anchored on "label".
        surf.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, textBox.X + 4.0, textBox.Y + textBox.Height * 0.5, 0, 0));
        Assert.Equal(labelBox.Id, surf.State.TooltipId);

        // Hovering over empty space inside "label" also resolves the same tooltip.
        surf.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, labelBox.X + labelBox.Width - 2.0, labelBox.Y + labelBox.Height * 0.5, 0, 0));
        Assert.Equal(labelBox.Id, surf.State.TooltipId);
    }

    [Fact]
    public async Task AReferencePickerFindsAnAssetByItsIdItsReferenceAndItsPathAndOneThatIsNotListedYet()
    {
        static string Effect(string id) => $"id = \"{id}\"\n{Vfx.VfxGraphModel.ToToml(Vfx.VfxGraphModel.DefaultDocument())}";
        await using var rig = new RealAppRig(new Dictionary<string, string> { ["fx/smoke.vfx"] = Effect("k3v9t2m8qx"), ["fx/fire.vfx"] = Effect("p7w4n6r2hz") });
        await rig.StartAsync();
        QuickPickSpec<string?>? asked = null;
        rig.Services.OnQuickPick = spec =>
        {
            asked = (QuickPickSpec<string?>)spec;
            return (false, null);
        };
        await rig.DoAsync(() => rig.Assets.PickAsync(rig.Registry.CreateContext(CommandSource.Button, interactive: true), "icicle.vfx", null, null));
        var palette = new CommandPalette(new StubPaletteHost(rig.Registry));
        rig.Run(() => _ = palette.QuickPickAsync(asked!));
        string? Typed(string text)
        {
            rig.Run(() => FindByKey(palette.Node(MakeCtx())!, "field")!.TextInput!.OnChange!(text));
            palette.Node(MakeCtx());
            return palette.Highlight;
        }

        const string smoke = "icicle.vfx:k3v9t2m8qx";
        foreach (var text in new[] { "smo", "k3v9t2m8qx", smoke, "fx/smoke.vfx", "smoke.vfx" }) Assert.Equal(smoke, Typed(text));
        // The kind, which every row has in its reference, tells none from another.
        Assert.Null(Typed("vfx"));

        rig.Files.SetText("fx/late.vfx", Effect("c5d8f3g7jk"));
        rig.Files.NotifyChanged("fx/late.vfx");
        Typed("fx/late.vfx");
        await rig.UntilAsync(() =>
        {
            palette.Node(MakeCtx());
            return palette.Highlight == "icicle.vfx:c5d8f3g7jk";
        });
        Assert.Null(Typed("late"));
    }

    [Fact]
    public async Task CommandPaletteSupportsRankingPrefixesQuickPickAndInputBox()
    {
        var selection = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var services = new StubServices(selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        registry.Register(new EditorCommand("scene.save", _ => "Save Scene", (_, _) => Task.FromResult<JsonNode?>(null)));
        registry.Register(new EditorCommand("edit.undo", _ => "Undo", (_, _) => Task.FromResult<JsonNode?>(null)));

        var host = new StubPaletteHost(registry);
        var assetPicked = false;
        host.AssetItems.Add(new QuickPickItem<Action>("assets/hero.glb", () => assetPicked = true, _ => "hero.glb", IconName.Mesh));

        var palette = new CommandPalette(host);
        Assert.Equal("shell/palette/box/list", CommandPalette.PaletteList);
        Assert.Null(palette.Popup);

        var ctx = MakeCtx();
        palette.Open("save", new Dictionary<string, ContextValue>(StringComparer.Ordinal));
        palette.Node(ctx);
        Assert.Null(palette.Highlight);

        palette.Open("save", new Dictionary<string, ContextValue>(StringComparer.Ordinal) { ["sceneOpen"] = ContextValue.FromBool(true) });
        Assert.Equal("palette", palette.Popup);
        var ui = palette.Node(ctx);
        Assert.NotNull(ui);
        Assert.Equal("scene.save", palette.Highlight);

        // '#' prefix lists assets
        palette.Open("#hero", new Dictionary<string, ContextValue>());
        var assetUi = palette.Node(ctx)!;
        var inputField = FindByKey(assetUi, "field")!;
        inputField.TextInput!.OnSubmit!("#hero");
        Assert.True(assetPicked);
        Assert.Null(palette.Popup);

        // QuickPick resolves with active selection and cancel reverts
        var cancelled = false;
        var qpTask = palette.QuickPickAsync(new QuickPickSpec<string>(
            Placeholder: _ => "Pick",
            Items: [new("a", "valA", _ => "Alpha"), new("b", "valB", _ => "Beta")],
            ActiveId: "b",
            OnCancel: () => cancelled = true));
        Assert.Equal("quick-pick", palette.Popup);
        palette.Node(ctx);
        Assert.Equal("b", palette.Highlight);
        palette.Dismiss();
        var (picked, _) = await qpTask;
        Assert.False(picked);
        Assert.True(cancelled);

        // InputBox rejects invalid value and submits valid value
        var inputTask = palette.InputBoxAsync(new InputBoxSpec(
            Placeholder: _ => "Name",
            Value: "",
            Validate: s => s.Length >= 3 ? null : _ => "Too short"));
        var inputNode = palette.Node(ctx)!;
        var field = FindByKey(inputNode, "field")!;
        field.TextInput!.OnSubmit!("ab");
        Assert.False(inputTask.IsCompleted);
        field.TextInput.OnChange!("valid");
        palette.Node(ctx);
        field.TextInput.OnSubmit!("valid");
        Assert.Equal("valid", await inputTask);
    }

    [Fact]
    public async Task SettingsModalBuildsFourPagesHandlesKeymapConflictAndEscapePriority()
    {
        Assert.Equal(["appearance", "keymap", "viewport", "upscaling"], SettingsModal.SettingsPages.ToArray());
        Assert.Contains("tsr", SettingsModal.UpscalerChoices);
        Assert.Contains("quality", SettingsModal.UpscaleQualities);

        var selection = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var services = new StubServices(selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        var bindings = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal)
        {
            ["scene.save"] = ["Ctrl+S"],
            ["edit.undo"] = ["Ctrl+Z"],
        };
        var setCalls = new List<(string Id, string[] Keys)>();
        registry.Register(new EditorCommand("scene.save", _ => "Save Scene", (_, _) => Task.FromResult<JsonNode?>(null)));
        registry.Register(new EditorCommand("edit.undo", _ => "Undo", (_, _) => Task.FromResult<JsonNode?>(null)));
        registry.Register(new EditorCommand("keymap.set", _ => "Set Key", (_, args) =>
        {
            var obj = (JsonObject)args!;
            var id = obj["command"]!.GetValue<string>();
            var keys = obj["keys"]!.AsArray().Select(k => k!.GetValue<string>()).ToArray();
            bindings[id] = [.. keys];
            setCalls.Add((id, keys));
            return Task.FromResult<JsonNode?>(null);
        })
        { Palette = false });

        var appearance = new AppearanceController(new AppearanceOptions(
            Save: (_, _, _, _) => Task.FromResult(true),
            Toast: _ => { },
            Changed: () => { }));
        appearance.Register(registry);

        var host = new StubSettingsHost(registry, appearance, bindings) { LastError = "FSR3 unavailable" };
        var modal = new SettingsModal(host);
        modal.Register(registry);

        var ctx = MakeCtx();
        Assert.Null(modal.Node(ctx));

        foreach (var page in SettingsModal.SettingsPages)
        {
            var outcome = await registry.RunAsync("settings.open", new JsonObject { ["page"] = page });
            Assert.True(outcome.Ok);
            Assert.True(modal.IsOpen);
            Assert.Equal(page, modal.ActivePage);
            var ui = modal.Node(ctx);
            Assert.NotNull(ui);
            Assert.NotNull(FindByKey(ui!, page));
        }

        // Start recording on edit.undo and press conflicting Ctrl+S
        modal.Open("keymap");
        var keymapUi = modal.Node(ctx)!;
        var undoRow = FindByKey(keymapUi, "edit.undo")!;
        undoRow.OnClick!(new UiPointerEvent("r", "r", null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));
        Assert.Equal("edit.undo", modal.RecordingCommandId);

        // Esc cancels recording without closing modal
        modal.Cancel();
        Assert.Null(modal.RecordingCommandId);
        Assert.True(modal.IsOpen);

        // Record Ctrl+S -> pending conflict -> Bind and Remove steals from scene.save
        undoRow = FindByKey(modal.Node(ctx)!, "edit.undo")!;
        undoRow.OnClick!(new UiPointerEvent("r", "r", null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));
        undoRow = FindByKey(modal.Node(ctx)!, "edit.undo")!;
        undoRow.OnKeyDown!(new UiKeyEvent("r", "r", "s", InputModifier.Control, false, "Ctrl+S", () => { }));
        Assert.Equal("Ctrl+S", modal.PendingConflictChord);

        var stealBtn = FindByKey(modal.Node(ctx)!, "bind-and-remove")!;
        stealBtn.OnClick!(new UiPointerEvent("b", "b", null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));
        Assert.Null(modal.PendingConflictChord);
        Assert.Empty(bindings["scene.save"]);
        Assert.Equal(["Ctrl+S"], bindings["edit.undo"].ToArray());

        // Final Esc closes modal
        modal.Cancel();
        Assert.False(modal.IsOpen);
    }

    private sealed class WindowTexture : IGpuTexture
    {
        public string Label { get; set; } = "main";
        public uint Width => 300;
        public uint Height => 150;
        public uint DepthOrArrayLayers => 1;
        public uint MipLevelCount => 1;
        public uint SampleCount => 1;
        public GpuTextureDimension Dimension => GpuTextureDimension.D2;
        public GpuTextureFormat Format => GpuTextureFormat.Rgba8Unorm;
        public GpuTextureUsage Usage => GpuTextureUsage.RenderAttachment;
        public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) => throw new NotSupportedException();
        public void Destroy() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task TheUpscalingSwitchDrivesTheRealRenderMethodsAndTheStatusBarAndWarningFollow()
    {
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderViewsPlugin.Plugin]));
        await app.StartAsync();
        app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!.Targets = new ViewTargets(
            new Dictionary<string, IGpuTexture>(StringComparer.Ordinal) { ["main"] = new WindowTexture() },
            [new RenderPath("icicle.2d", []), new RenderPath("icicle.forwardPlus", [])]);
        var camera = app.World.Spawn([.. CameraComponents.Camera2d(new Dictionary<string, object?> { ["path"] = "icicle.forwardPlus" })]);
        app.Step(1.0 / 60.0);

        var now = 0.0;
        var selection = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", _ => app.Inspection!.CreateHandler(), selection, () => now));
        var feed = new StatusFeed(main);
        var services = new CorePanelTestHarness.StubServices(selection, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        var viewport = new ViewportPanel(new ViewportPanelOptions(
            Play: CorePanelTestHarness.Play(main, main),
            Selection: selection,
            Surface: () => null,
            Rebuild: () => { },
            RequestFrame: () => { },
            Feed: feed,
            PullFeed: feed.PullAsync));
        viewport.Register(registry);
        var appearance = new AppearanceController(new AppearanceOptions((_, _, _, _) => Task.FromResult(true), _ => { }, () => { }));
        var modal = new SettingsModal(new StubSettingsHost(registry, appearance, [], feed));
        var ctx = MakeCtx();
        UiNode Switch() => FindByKey(FindByKey(modal.Node(ctx)!, "enabled")!, "switch")!;
        UiNode? StatusItem() => FindByKey(StatusBarView.Build(ctx, new StatusBarViewModel(PlayState.Stopped, null, feed, 0, 0, 1.0, (_, _) => { })), "upscaler");
        async Task ClickSwitchAsync(bool turnsOn)
        {
            Switch().OnClick!(new UiPointerEvent("s", "s", null, 0, 0, 0, InputModifier.None, 1, () => { }, _ => { }));
            await WaitUntilAsync(() => feed.Upscaling?.Enabled == turnsOn);
        }

        // Nothing was requested yet: the page still offers the switch, off.
        await feed.PullAsync();
        modal.Open("upscaling");
        Assert.Equal(new WindowUpscalingInfo(false, "auto", "quality", null), feed.Upscaling);
        Assert.Equal(UiCheckedState.Unchecked, Switch().States!.Checked);
        Assert.Null(StatusItem());

        await ClickSwitchAsync(turnsOn: true);
        Assert.Equal(new WindowUpscalingInfo(true, "auto", "quality", null), feed.Upscaling);
        Assert.Equal(UiCheckedState.Checked, Switch().States!.Checked);
        Assert.Equal("tsr", feed.Upscaler!.Backend);
        Assert.Equal(1.0 / 1.5, feed.Upscaler.RenderScale, 3);
        Assert.NotNull(StatusItem());
        Assert.Null(feed.MissingUpscaler);

        // A quality chosen next keeps the rest, and the panel reads back the name it sent.
        Assert.True((await registry.RunAsync("viewport.upscaling", new JsonObject { ["quality"] = "ultraPerformance", ["renderScale"] = 0.5 }, CommandSource.Protocol)).Ok);
        Assert.Equal(new WindowUpscalingInfo(true, "auto", "ultraPerformance", 0.5), feed.Upscaling);

        // The 2D path runs no upscaler, so what was asked for is missing.
        app.World.Insert(camera, CameraComponents.Camera.Init(("path", "icicle.2d")));
        app.Step(1.0 / 60.0);
        now += 1000.0;
        await feed.PullAsync();
        Assert.Null(StatusItem());
        Assert.Equal("auto", feed.MissingUpscaler);

        await ClickSwitchAsync(turnsOn: false);
        Assert.Equal(UiCheckedState.Unchecked, Switch().States!.Checked);
        Assert.Null(feed.MissingUpscaler);
    }
}
