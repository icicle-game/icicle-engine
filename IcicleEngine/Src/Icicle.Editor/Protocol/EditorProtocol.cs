using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.UI;

namespace Icicle.Editor.Protocol;

/// <summary>Stable protocol method names registered by the Editor App.</summary>
public static class EditorRpcMethods
{
    public const string State = "editor.state";
    public const string Theme = "editor.theme";
    public const string UiTree = "editor.ui_tree";
    public const string Input = "editor.input";
    public const string Commands = "editor.commands";
    public const string RunCommand = "editor.run_command";
}

public sealed record EditorSelectionState(ImmutableArray<string> Entities, string? Active)
{
    public JsonObject ToJson() => new()
    {
        ["entities"] = JsonUtil.StringArray(Entities),
        ["active"] = Active,
    };
}

public sealed record EditorProjectState(string Path, string Name)
{
    public JsonObject ToJson() => new()
    {
        ["path"] = Path,
        ["name"] = Name,
    };
}

public sealed record EditorRecentProjectState(string Path, string Name, string Opened, bool Exists)
{
    public JsonObject ToJson() => new()
    {
        ["path"] = Path,
        ["name"] = Name,
        ["opened"] = Opened,
        ["exists"] = Exists,
    };
}

public sealed record EditorSceneState(string? Path, bool Dirty)
{
    public JsonObject ToJson() => new()
    {
        ["path"] = Path,
        ["dirty"] = Dirty,
    };
}

public sealed record EditorLayoutState(string Base, bool Preset, bool Modified, ImmutableArray<string> Named)
{
    public JsonObject ToJson() => new()
    {
        ["base"] = Base,
        ["preset"] = Preset,
        ["modified"] = Modified,
        ["named"] = JsonUtil.StringArray(Named),
    };
}

public sealed record EditorSnapAxisState(bool Enabled, double Step)
{
    public JsonObject ToJson() => new()
    {
        ["enabled"] = Enabled,
        ["step"] = Step,
    };
}

public sealed record EditorSnapState(EditorSnapAxisState Move, EditorSnapAxisState Rotate)
{
    public JsonObject ToJson() => new()
    {
        ["move"] = Move.ToJson(),
        ["rotate"] = Rotate.ToJson(),
    };
}

public sealed record EditorShowState(bool Grid, bool Gizmos, bool Outline, bool Stats)
{
    public JsonObject ToJson() => new()
    {
        ["grid"] = Grid,
        ["gizmos"] = Gizmos,
        ["outline"] = Outline,
        ["stats"] = Stats,
    };
}

public sealed record EditorCameraProjectionState(
    string Kind,
    double Near,
    double Far,
    double? FovY = null,
    double? Height = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject { ["kind"] = Kind };
        if (FovY.HasValue) obj["fovY"] = FovY.Value;
        if (Height.HasValue) obj["height"] = Height.Value;
        obj["near"] = Near;
        obj["far"] = Far;
        return obj;
    }
}

public sealed record EditorCameraState(
    ImmutableArray<double> Translation,
    ImmutableArray<double> Rotation,
    EditorCameraProjectionState Projection,
    string? View,
    double Distance,
    double Speed)
{
    public JsonObject ToJson() => new()
    {
        ["transform"] = new JsonObject
        {
            ["translation"] = DoubleArray(Translation),
            ["rotation"] = DoubleArray(Rotation),
        },
        ["projection"] = Projection.ToJson(),
        ["view"] = View,
        ["distance"] = Distance,
        ["speed"] = Speed,
    };

    private static JsonArray DoubleArray(ImmutableArray<double> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create(v));
        return arr;
    }
}

public sealed record EditorViewportState(string App, string Window, string Mode, EditorCameraState? Camera)
{
    public JsonObject ToJson() => new()
    {
        ["app"] = App,
        ["window"] = Window,
        ["mode"] = Mode,
        ["camera"] = Camera?.ToJson(),
    };
}

public sealed record EditorLocaleState(string Active, string Preference, ImmutableArray<string> Available)
{
    public JsonObject ToJson() => new()
    {
        ["active"] = Active,
        ["preference"] = Preference,
        ["available"] = JsonUtil.StringArray(Available),
    };
}

public sealed record ProtocolThemeDiagnostic(
    string Severity,
    string Code,
    string Path,
    IReadOnlyDictionary<string, object?> Params,
    string Message)
{
    public JsonObject ToJson()
    {
        var p = new JsonObject();
        foreach (var (k, v) in Params)
        {
            p[k] = v switch
            {
                string s => JsonValue.Create(s),
                int i => JsonValue.Create(i),
                long l => JsonValue.Create(l),
                double d => JsonValue.Create(d),
                float f => JsonValue.Create(f),
                bool b => JsonValue.Create(b),
                null => null,
                IFormattable fmt => JsonValue.Create(fmt.ToString(null, CultureInfo.InvariantCulture)),
                _ => JsonValue.Create(v.ToString()),
            };
        }
        return new JsonObject
        {
            ["severity"] = Severity,
            ["code"] = Code,
            ["path"] = Path,
            ["params"] = p,
            ["message"] = Message,
        };
    }
}

public sealed record AvailableThemeInfo(
    string Id,
    string Name,
    string? Mode,
    string Source,
    string? Path,
    string Status,
    ImmutableArray<ProtocolThemeDiagnostic> Diagnostics)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["id"] = Id,
            ["name"] = Name,
        };
        if (Mode is not null) obj["mode"] = Mode;
        obj["source"] = Source;
        if (Path is not null) obj["path"] = Path;
        obj["status"] = Status;
        var diags = new JsonArray();
        foreach (var d in Diagnostics) diags.Add((JsonNode)d.ToJson());
        obj["diagnostics"] = diags;
        return obj;
    }
}

public sealed record EditorThemeState(
    string Active,
    string Density,
    double UiScale,
    bool ReduceMotion,
    ImmutableArray<AvailableThemeInfo> Available)
{
    public JsonObject ToJson()
    {
        var avail = new JsonArray();
        foreach (var item in Available) avail.Add((JsonNode)item.ToJson());
        return new JsonObject
        {
            ["active"] = Active,
            ["density"] = Density,
            ["uiScale"] = UiScale,
            ["reduceMotion"] = ReduceMotion,
            ["available"] = avail,
        };
    }
}

public sealed record EditorFocusState(string? Panel, string? Popup)
{
    public JsonObject ToJson() => new()
    {
        ["panel"] = Panel,
        ["popup"] = Popup,
    };
}

public sealed record EditorUndoState(
    bool CanUndo,
    bool CanRedo,
    int Depth,
    string? UndoLabel = null,
    string? RedoLabel = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["canUndo"] = CanUndo,
            ["canRedo"] = CanRedo,
        };
        if (UndoLabel is not null) obj["undoLabel"] = UndoLabel;
        if (RedoLabel is not null) obj["redoLabel"] = RedoLabel;
        obj["depth"] = Depth;
        return obj;
    }
}

public sealed record EditorToastState(
    string Id,
    string Kind,
    string Text,
    ImmutableArray<string> Actions,
    string? Detail = null,
    int? Count = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["id"] = Id,
            ["kind"] = Kind,
            ["text"] = Text,
        };
        if (Detail is not null) obj["detail"] = Detail;
        obj["actions"] = JsonUtil.StringArray(Actions);
        if (Count.HasValue && Count.Value > 1) obj["count"] = Count.Value;
        return obj;
    }
}

public sealed record EditorDockGroupState(string Id, ImmutableArray<string> Panels, string Active)
{
    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["panels"] = JsonUtil.StringArray(Panels),
        ["active"] = Active,
    };
}

public sealed record EditorProfilerState(bool Recording, bool PassTiming, int Frames, int? SelectedStep)
{
    public JsonObject ToJson() => new()
    {
        ["recording"] = Recording,
        ["passTiming"] = PassTiming,
        ["frames"] = Frames,
        ["selectedStep"] = SelectedStep,
    };
}

public sealed record EditorTimelineState(string? Clip, double Time, bool Playing, bool Loop)
{
    public JsonObject ToJson() => new()
    {
        ["clip"] = Clip,
        ["time"] = Time,
        ["playing"] = Playing,
        ["loop"] = Loop,
    };
}

public sealed record EditorVfxState(string? Path, ImmutableArray<string> Nodes)
{
    public JsonObject ToJson() => new()
    {
        ["path"] = Path,
        ["nodes"] = JsonUtil.StringArray(Nodes),
    };
}

public sealed record EditorAnimGraphState(
    string? Path,
    int ActiveLayer,
    ImmutableArray<string> States,
    int SelectedTransition)
{
    public JsonObject ToJson() => new()
    {
        ["path"] = Path,
        ["activeLayer"] = ActiveLayer,
        ["states"] = JsonUtil.StringArray(States),
        ["selectedTransition"] = SelectedTransition,
    };
}

public sealed record EditorAssetsState(string Folder, string View, string Sort)
{
    public JsonObject ToJson() => new()
    {
        ["folder"] = Folder,
        ["view"] = View,
        ["sort"] = Sort,
    };
}

public sealed record EditorGameViewState(string Size, double Scale, bool ShowStats)
{
    public JsonObject ToJson() => new()
    {
        ["size"] = Size,
        ["scale"] = Scale,
        ["showStats"] = ShowStats,
    };
}

/// <summary>Snapshot returned by <c>editor.state</c>; all text fields remain fixed in <c>en-US</c>.</summary>
public sealed record EditorState(
    EditorSelectionState Selection,
    EditorProjectState? Project,
    ImmutableArray<EditorRecentProjectState> RecentProjects,
    EditorSceneState? Scene,
    EditorLayoutState Layout,
    string Play,
    string Tool,
    string Space,
    string Pivot,
    EditorSnapState Snap,
    EditorShowState Show,
    int FocusedCell,
    ImmutableArray<EditorViewportState> Viewports,
    EditorLocaleState Locale,
    EditorThemeState Theme,
    EditorFocusState Focus,
    ImmutableArray<string> AssetSelection,
    EditorUndoState Undo,
    string? Status,
    IReadOnlyDictionary<string, ContextValue> Context,
    ImmutableArray<EditorToastState> Toasts,
    ImmutableArray<EditorDockGroupState> DockGroups,
    bool InspectorLocked,
    bool RecoveryPending,
    EditorProfilerState Profiler,
    EditorTimelineState Timeline,
    EditorVfxState Vfx,
    EditorAssetsState Assets,
    EditorGameViewState GameView,
    EditorAnimGraphState? AnimGraph = null)
{
    public JsonObject ToJson()
    {
        var recent = new JsonArray();
        foreach (var r in RecentProjects) recent.Add((JsonNode)r.ToJson());

        var viewports = new JsonArray();
        foreach (var v in Viewports) viewports.Add((JsonNode)v.ToJson());

        var ctxObj = new JsonObject();
        foreach (var (k, v) in Context)
        {
            ctxObj[k] = v.Kind switch
            {
                ContextValueKind.Boolean => JsonValue.Create(v.BoolValue),
                ContextValueKind.Number => JsonValue.Create(v.NumberValue),
                ContextValueKind.String => JsonValue.Create(v.StringValue),
                _ => null,
            };
        }

        var toasts = new JsonArray();
        foreach (var t in Toasts) toasts.Add((JsonNode)t.ToJson());

        var groups = new JsonArray();
        foreach (var g in DockGroups) groups.Add((JsonNode)g.ToJson());

        return new JsonObject
        {
            ["selection"] = Selection.ToJson(),
            ["project"] = Project?.ToJson(),
            ["recentProjects"] = recent,
            ["scene"] = Scene?.ToJson(),
            ["layout"] = Layout.ToJson(),
            ["play"] = Play,
            ["tool"] = Tool,
            ["space"] = Space,
            ["pivot"] = Pivot,
            ["snap"] = Snap.ToJson(),
            ["show"] = Show.ToJson(),
            ["focusedCell"] = FocusedCell,
            ["viewports"] = viewports,
            ["locale"] = Locale.ToJson(),
            ["theme"] = Theme.ToJson(),
            ["focus"] = Focus.ToJson(),
            ["assetSelection"] = JsonUtil.StringArray(AssetSelection),
            ["undo"] = Undo.ToJson(),
            ["status"] = Status,
            ["context"] = ctxObj,
            ["toasts"] = toasts,
            ["dockGroups"] = groups,
            ["inspectorLocked"] = InspectorLocked,
            ["recoveryPending"] = RecoveryPending,
            ["profiler"] = Profiler.ToJson(),
            ["timeline"] = Timeline.ToJson(),
            ["vfx"] = Vfx.ToJson(),
            ["animGraph"] = AnimGraph?.ToJson(),
            ["assets"] = Assets.ToJson(),
            ["gameView"] = GameView.ToJson(),
        };
    }
}

public sealed record EditorThemeSeedsInfo(
    string Mode,
    double Hue,
    double Chroma,
    string Accent,
    string Highlight,
    double Contrast)
{
    public JsonObject ToJson() => new()
    {
        ["mode"] = Mode,
        ["base"] = new JsonObject
        {
            ["hue"] = Hue,
            ["chroma"] = Chroma,
        },
        ["accent"] = Accent,
        ["highlight"] = Highlight,
        ["contrast"] = Contrast,
    };
}

public sealed record EditorThemeContrastInfo(string Fg, string Bg, double Ratio, double Floor, bool Pass)
{
    public JsonObject ToJson() => new()
    {
        ["fg"] = Fg,
        ["bg"] = Bg,
        ["ratio"] = Ratio,
        ["floor"] = Floor,
        ["pass"] = Pass,
    };
}

/// <summary>Full resolved theme payload returned by <c>editor.theme</c>.</summary>
public sealed record EditorThemeInfo(
    string Id,
    string Name,
    string Source,
    string Status,
    ImmutableArray<ProtocolThemeDiagnostic> Diagnostics,
    string? Path = null,
    bool? Unsaved = null,
    EditorThemeSeedsInfo? Seeds = null,
    IReadOnlyDictionary<string, string>? Overrides = null,
    IReadOnlyDictionary<string, string>? Tokens = null,
    ImmutableArray<EditorThemeContrastInfo>? Contrast = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["id"] = Id,
            ["name"] = Name,
            ["source"] = Source,
        };
        if (Path is not null) obj["path"] = Path;
        obj["status"] = Status;
        var diags = new JsonArray();
        foreach (var d in Diagnostics) diags.Add((JsonNode)d.ToJson());
        obj["diagnostics"] = diags;
        if (Unsaved == true) obj["unsaved"] = true;
        if (Seeds is not null) obj["seeds"] = Seeds.ToJson();
        if (Overrides is not null) obj["overrides"] = StringMap(Overrides);
        if (Tokens is not null) obj["tokens"] = StringMap(Tokens);
        if (Contrast is { } list)
        {
            var arr = new JsonArray();
            foreach (var c in list) arr.Add((JsonNode)c.ToJson());
            obj["contrast"] = arr;
        }
        return obj;
    }

    private static JsonObject StringMap(IReadOnlyDictionary<string, string> map)
    {
        var obj = new JsonObject();
        foreach (var (k, v) in map) obj[k] = v;
        return obj;
    }
}

/// <summary>One registered command as returned by <c>editor.commands</c> (fixed <c>en-US</c> text).</summary>
public sealed record EditorCommandInfo(
    string Id,
    string Title,
    string Category,
    ImmutableArray<string> Keys,
    bool Enabled,
    string? Description = null,
    string? When = null,
    string? DisabledReason = null,
    bool? Checked = null,
    JsonObject? Params = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["id"] = Id,
            ["title"] = Title,
        };
        if (Description is not null) obj["description"] = Description;
        obj["category"] = Category;
        obj["keys"] = JsonUtil.StringArray(Keys);
        if (When is not null) obj["when"] = When;
        obj["enabled"] = Enabled;
        if (DisabledReason is not null) obj["disabledReason"] = DisabledReason;
        if (Checked.HasValue) obj["checked"] = Checked.Value;
        if (Params is not null) obj["params"] = Params.DeepClone();
        return obj;
    }
}

public sealed record EditorUiTooltip(
    string Title,
    string? Shortcut = null,
    string? Description = null,
    ImmutableArray<string>? Data = null,
    string? Reason = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject { ["title"] = Title };
        if (Shortcut is not null) obj["shortcut"] = Shortcut;
        if (Description is not null) obj["description"] = Description;
        if (Data is { } d) obj["data"] = JsonUtil.StringArray(d);
        if (Reason is not null) obj["reason"] = Reason;
        return obj;
    }
}

/// <summary>Projected laid-out UI node returned by <c>editor.ui_tree</c>.</summary>
public sealed record EditorUiNode(
    string Id,
    string Role,
    LayoutRect Rect,
    ImmutableArray<string> States,
    string Layer,
    string? Name = null,
    EditorUiTooltip? Tooltip = null,
    ImmutableArray<EditorUiNode>? Children = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["id"] = Id,
            ["role"] = Role,
        };
        if (Name is not null) obj["name"] = Name;
        obj["rect"] = new JsonObject
        {
            ["x"] = Rect.X,
            ["y"] = Rect.Y,
            ["width"] = Rect.Width,
            ["height"] = Rect.Height,
        };
        obj["states"] = JsonUtil.StringArray(States);
        if (Tooltip is not null) obj["tooltip"] = Tooltip.ToJson();
        obj["layer"] = Layer;
        if (Children is { Length: > 0 } kids)
        {
            var arr = new JsonArray();
            foreach (var k in kids) arr.Add((JsonNode)k.ToJson());
            obj["children"] = arr;
        }
        return obj;
    }
}

/// <summary>Payload returned by <c>editor.ui_tree</c>; <c>editor.input</c> coordinates multiply by <see cref="Scale"/>.</summary>
public sealed record EditorUiTree(double Scale, ImmutableArray<EditorUiNode> Nodes)
{
    public JsonObject ToJson()
    {
        var arr = new JsonArray();
        foreach (var n in Nodes) arr.Add((JsonNode)n.ToJson());
        return new JsonObject
        {
            ["scale"] = Scale,
            ["nodes"] = arr,
        };
    }

    public static EditorUiTree? FromSurface(UiSurface surface, string? root = null, int? depth = null)
    {
        var raw = UiTreeInfo.DescribeUiTree(surface, root, depth);
        if (raw is null) return null;
        return new EditorUiTree(surface.Tree.Scale, ConvertList(raw));
    }

    private static ImmutableArray<EditorUiNode> ConvertList(IReadOnlyList<UiNodeInfo> list)
    {
        var builder = ImmutableArray.CreateBuilder<EditorUiNode>(list.Count);
        foreach (var info in list)
        {
            var states = ImmutableArray.CreateBuilder<string>(info.States.Count);
            foreach (var s in info.States)
            {
                states.Add(s switch
                {
                    UiNodeState.Hovered => "hovered",
                    UiNodeState.Pressed => "pressed",
                    UiNodeState.Focused => "focused",
                    UiNodeState.FocusVisible => "focusVisible",
                    UiNodeState.Selected => "selected",
                    UiNodeState.Checked => "checked",
                    UiNodeState.Expanded => "expanded",
                    UiNodeState.Disabled => "disabled",
                    _ => string.Empty,
                });
            }
            var tip = info.Tooltip is { } t
                ? new EditorUiTooltip(t.Title, t.Shortcut, t.Description, t.Data is null ? null : [.. t.Data], t.Reason)
                : null;
            builder.Add(new EditorUiNode(
                Id: info.Id,
                Role: info.Role.ToString().ToLowerInvariant(),
                Rect: info.Rect,
                States: states.MoveToImmutable(),
                Layer: info.Layer.ToString().ToLowerInvariant(),
                Name: info.Name,
                Tooltip: tip,
                Children: info.Children is { Count: > 0 } c ? ConvertList(c) : null));
        }
        return builder.MoveToImmutable();
    }
}

/// <summary>Reflection-free parser turning an <c>editor.input</c> JSON object into a <see cref="HostInputEvent"/> (default window <c>"main"</c>).</summary>
public static class EditorInputEvent
{
    public static HostInputEvent Parse(JsonObject obj, string defaultWindow = PanelCatalog.EditedApp)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var window = JsonNodeHelpers.TryGetString(obj["window"], out var w) && w.Length > 0 ? w : defaultWindow;
        var kind = JsonNodeHelpers.TryGetString(obj["kind"], out var k)
            ? k
            : throw IcicleError.InvalidParams("events[].kind", "must be a string");

        var mods = ParseModifiers(obj["modifiers"]);
        return kind switch
        {
            "pointer" => ParsePointer(window, obj, mods),
            "wheel" => new WheelInputEvent(
                Window: window,
                X: GetDouble(obj["x"], 0.0),
                Y: GetDouble(obj["y"], 0.0),
                Dx: GetDouble(obj["dx"], 0.0),
                Dy: GetDouble(obj["dy"], 0.0),
                Modifiers: mods),
            "key" => new KeyInputEvent(
                Window: window,
                Phase: JsonNodeHelpers.TryGetString(obj["phase"], out var kp) && kp == "up" ? KeyPhase.Up : KeyPhase.Down,
                Code: JsonNodeHelpers.TryGetString(obj["code"], out var code) ? code : string.Empty,
                Key: JsonNodeHelpers.TryGetString(obj["key"], out var key) ? key : string.Empty,
                Repeat: JsonNodeHelpers.TryGetBool(obj["repeat"], out var rep) && rep,
                Modifiers: mods),
            "text" => new TextInputEvent(
                Window: window,
                Text: JsonNodeHelpers.TryGetString(obj["text"], out var text) ? text : string.Empty),
            "ime" => new ImeInputEvent(
                Window: window,
                Phase: ParseImePhase(obj["phase"]),
                Text: JsonNodeHelpers.TryGetString(obj["text"], out var itext) ? itext : string.Empty,
                Cursor: JsonNodeHelpers.TryGetInt64(obj["cursor"], out var cur) ? (int)cur : null),
            "drop" => new DropInputEvent(
                Window: window,
                X: GetDouble(obj["x"], 0.0),
                Y: GetDouble(obj["y"], 0.0),
                Paths: ReadStrings(obj["paths"])),
            "focus" => new FocusInputEvent(
                Window: window,
                Focused: !JsonNodeHelpers.TryGetBool(obj["focused"], out var f) || f),
            "touch" => new TouchInputEvent(
                Window: window,
                Phase: ParseTouchPhase(obj["phase"]),
                TouchId: (int)GetLong(obj["touchId"], 0),
                X: GetDouble(obj["x"], 0.0),
                Y: GetDouble(obj["y"], 0.0)),
            "gamepad" => new GamepadInputEvent(
                Window: window,
                GamepadId: (int)GetLong(obj["gamepadId"], 0),
                Connected: !JsonNodeHelpers.TryGetBool(obj["connected"], out var conn) || conn,
                Buttons: (GamepadButton)GetLong(obj["buttons"], 0),
                Axes: ReadFloats(obj["axes"])),
            _ => throw IcicleError.InvalidParams("events[].kind", $"unknown input kind \"{kind}\""),
        };
    }

    private static PointerInputEvent ParsePointer(string window, JsonObject obj, InputModifier mods)
    {
        var phase = ParsePointerPhase(obj["phase"]);
        var button = (int)GetLong(obj["button"], phase == PointerPhase.Move ? -1 : 0);
        var defaultButtons = phase == PointerPhase.Down
            ? button switch
            {
                0 => 1,
                1 => 4,
                2 => 2,
                _ => 1,
            }
            : 0;
        return new PointerInputEvent(
            Window: window,
            Phase: phase,
            PointerId: (int)GetLong(obj["pointerId"], 0),
            X: GetDouble(obj["x"], 0.0),
            Y: GetDouble(obj["y"], 0.0),
            Button: button,
            Buttons: (int)GetLong(obj["buttons"], defaultButtons),
            Modifiers: mods,
            Dx: JsonNodeHelpers.TryGetDouble(obj["dx"], out var dx) ? dx : null,
            Dy: JsonNodeHelpers.TryGetDouble(obj["dy"], out var dy) ? dy : null);
    }

    private static PointerPhase ParsePointerPhase(JsonNode? node) =>
        JsonNodeHelpers.TryGetString(node, out var s)
            ? s switch
            {
                "down" => PointerPhase.Down,
                "up" => PointerPhase.Up,
                "cancel" => PointerPhase.Cancel,
                _ => PointerPhase.Move,
            }
            : PointerPhase.Move;

    private static ImePhase ParseImePhase(JsonNode? node) =>
        JsonNodeHelpers.TryGetString(node, out var s)
            ? s switch
            {
                "start" => ImePhase.Start,
                "update" => ImePhase.Update,
                "cancel" => ImePhase.Cancel,
                _ => ImePhase.Commit,
            }
            : ImePhase.Commit;

    private static TouchPhase ParseTouchPhase(JsonNode? node) =>
        JsonNodeHelpers.TryGetString(node, out var s)
            ? s switch
            {
                "start" => TouchPhase.Start,
                "end" => TouchPhase.End,
                "cancel" => TouchPhase.Cancel,
                _ => TouchPhase.Move,
            }
            : TouchPhase.Move;

    private static InputModifier ParseModifiers(JsonNode? node)
    {
        var result = InputModifier.None;
        if (JsonNodeHelpers.TryGetInt64(node, out var mask))
            return (InputModifier)(mask & 0xF);
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (!JsonNodeHelpers.TryGetString(item, out var m)) continue;
                result |= m.ToLowerInvariant() switch
                {
                    "shift" => InputModifier.Shift,
                    "ctrl" or "control" => InputModifier.Control,
                    "alt" => InputModifier.Alt,
                    "meta" or "cmd" or "super" => InputModifier.Meta,
                    _ => InputModifier.None,
                };
            }
        }
        else if (node is JsonObject mo)
        {
            if (JsonNodeHelpers.TryGetBool(mo["shift"], out var s) && s) result |= InputModifier.Shift;
            if (JsonNodeHelpers.TryGetBool(mo["ctrl"], out var c) && c) result |= InputModifier.Control;
            if (JsonNodeHelpers.TryGetBool(mo["alt"], out var a) && a) result |= InputModifier.Alt;
            if (JsonNodeHelpers.TryGetBool(mo["meta"], out var m) && m) result |= InputModifier.Meta;
        }
        return result;
    }

    private static double GetDouble(JsonNode? n, double fallback) =>
        JsonNodeHelpers.TryGetDouble(n, out var v) ? v : fallback;

    private static long GetLong(JsonNode? n, long fallback) =>
        JsonNodeHelpers.TryGetInt64(n, out var v) ? v : fallback;

    private static string[] ReadStrings(JsonNode? n)
    {
        if (n is not JsonArray arr) return [];
        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (JsonNodeHelpers.TryGetString(item, out var s)) list.Add(s);
        }
        return [.. list];
    }

    private static float[] ReadFloats(JsonNode? n)
    {
        if (n is not JsonArray arr) return new float[6];
        var res = new float[arr.Count];
        for (var i = 0; i < arr.Count; i++)
            res[i] = JsonNodeHelpers.TryGetDouble(arr[i], out var d) ? (float)d : 0f;
        return res;
    }
}
