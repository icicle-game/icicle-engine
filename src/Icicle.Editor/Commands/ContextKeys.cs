using System.Collections.Immutable;

namespace Icicle.Editor.Commands;

/// <summary>All 16 Editor context keys exposed to When Clauses.</summary>
public static class ContextKeyNames
{
    public const string FocusedPanel = "focusedPanel";
    public const string TextInputFocus = "textInputFocus";
    public const string ListFocus = "listFocus";
    public const string PopupOpen = "popupOpen";
    public const string ModalOpen = "modalOpen";
    public const string Gesture = "gesture";
    public const string ProjectOpen = "projectOpen";
    public const string SceneOpen = "sceneOpen";
    public const string SceneDirty = "sceneDirty";
    public const string PlayState = "playState";
    public const string InputToGame = "inputToGame";
    public const string SelectionCount = "selectionCount";
    public const string Flying = "flying";
    public const string ViewportTool = "viewportTool";
    public const string CanUndo = "canUndo";
    public const string CanRedo = "canRedo";

    public static readonly ImmutableArray<string> All =
    [
        FocusedPanel,
        TextInputFocus,
        ListFocus,
        PopupOpen,
        ModalOpen,
        Gesture,
        ProjectOpen,
        SceneOpen,
        SceneDirty,
        PlayState,
        InputToGame,
        SelectionCount,
        Flying,
        ViewportTool,
        CanUndo,
        CanRedo,
    ];
}

public enum ContextValueKind
{
    Boolean,
    Number,
    String,
}

/// <summary>Discriminated value (<c>bool | double | string</c>) held in a context key snapshot.</summary>
public readonly record struct ContextValue
{
    public ContextValueKind Kind { get; }
    public bool BoolValue { get; }
    public double NumberValue { get; }
    public string? StringValue { get; }

    private ContextValue(ContextValueKind kind, bool boolValue, double numberValue, string? stringValue)
    {
        Kind = kind;
        BoolValue = boolValue;
        NumberValue = numberValue;
        StringValue = stringValue;
    }

    public static ContextValue FromBool(bool value) => new(ContextValueKind.Boolean, value, 0.0, null);
    public static ContextValue FromNumber(double value) => new(ContextValueKind.Number, false, value, null);
    public static ContextValue FromString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(ContextValueKind.String, false, 0.0, value);
    }

    public bool IsTruthy() => Kind switch
    {
        ContextValueKind.Boolean => BoolValue,
        ContextValueKind.Number => NumberValue != 0.0 && !double.IsNaN(NumberValue),
        ContextValueKind.String => !string.IsNullOrEmpty(StringValue),
        _ => false,
    };

    public bool TryGetString(out string value)
    {
        if (Kind == ContextValueKind.String && StringValue is not null)
        {
            value = StringValue;
            return true;
        }
        value = string.Empty;
        return false;
    }

    public bool TryGetNumber(out double value)
    {
        if (Kind == ContextValueKind.Number)
        {
            value = NumberValue;
            return true;
        }
        value = 0.0;
        return false;
    }

    public static implicit operator ContextValue(bool value) => FromBool(value);
    public static implicit operator ContextValue(int value) => FromNumber(value);
    public static implicit operator ContextValue(double value) => FromNumber(value);
    public static implicit operator ContextValue(string value) => FromString(value);
}

/// <summary>Typed snapshot of all 16 Editor context keys.</summary>
public readonly record struct EditorContextSnapshot(
    string FocusedPanel = "none",
    bool TextInputFocus = false,
    bool ListFocus = false,
    bool PopupOpen = false,
    bool ModalOpen = false,
    bool Gesture = false,
    bool ProjectOpen = false,
    bool SceneOpen = false,
    bool SceneDirty = false,
    string PlayState = "stopped",
    bool InputToGame = false,
    int SelectionCount = 0,
    bool Flying = false,
    string ViewportTool = "move",
    bool CanUndo = false,
    bool CanRedo = false)
{
    public EditorContextSnapshot() : this(FocusedPanel: "none") { }

    public Dictionary<string, ContextValue> ToDictionary() => new(16, StringComparer.Ordinal)
    {
        [ContextKeyNames.FocusedPanel] = FocusedPanel ?? string.Empty,
        [ContextKeyNames.TextInputFocus] = TextInputFocus,
        [ContextKeyNames.ListFocus] = ListFocus,
        [ContextKeyNames.PopupOpen] = PopupOpen,
        [ContextKeyNames.ModalOpen] = ModalOpen,
        [ContextKeyNames.Gesture] = Gesture,
        [ContextKeyNames.ProjectOpen] = ProjectOpen,
        [ContextKeyNames.SceneOpen] = SceneOpen,
        [ContextKeyNames.SceneDirty] = SceneDirty,
        [ContextKeyNames.PlayState] = PlayState ?? string.Empty,
        [ContextKeyNames.InputToGame] = InputToGame,
        [ContextKeyNames.SelectionCount] = SelectionCount,
        [ContextKeyNames.Flying] = Flying,
        [ContextKeyNames.ViewportTool] = ViewportTool ?? string.Empty,
        [ContextKeyNames.CanUndo] = CanUndo,
        [ContextKeyNames.CanRedo] = CanRedo,
    };
}
