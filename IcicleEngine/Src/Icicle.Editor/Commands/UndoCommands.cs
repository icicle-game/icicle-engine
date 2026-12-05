using Icicle.Editor.Undo;

namespace Icicle.Editor.Commands;

/// <summary>Registers the five <c>edit.*undo/redo</c> commands backed by <see cref="UndoStack"/>.</summary>
public static class UndoCommands
{
    public static void Register(
        EditorCommandRegistry registry,
        UndoStack undo,
        Func<bool> isPlaying,
        Action? onDone = null) =>
        UndoStack.RegisterCommands(registry, undo, isPlaying, onDone);
}
