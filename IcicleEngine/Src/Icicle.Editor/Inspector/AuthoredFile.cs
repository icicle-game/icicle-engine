using System.Text.Json.Nodes;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Fields;
using Icicle.Editor.Undo;
using Icicle.Text;
using Icicle.UI;

namespace Icicle.Editor.Inspector;

public sealed partial class InspectorPanel
{
    /// <summary>One kind of authored file in the Inspector: when it is read, what its fields hold, how a change gets into it, and what is shown of it.</summary>
    private abstract class AuthoredFile
    {
        /// <summary>The field of a Component that names a file which is shown together with the one selected Entity.</summary>
        public (string Component, string Field)? Link { get; init; }

        /// <summary>Whether it is shown in cards, and not in rows.</summary>
        public bool HasCards { get; init; }

        /// <summary>Whether <paramref name="path"/> is a file of this kind.</summary>
        public abstract bool Has(string path);

        /// <summary>Once per frame, with the file of this kind that is shown, if any.</summary>
        public abstract void Frame(string? shown);

        /// <summary>What the fields of a file are in.</summary>
        public abstract JsonNode? Json(string path);

        /// <summary>Gives a field of a file another value.</summary>
        public abstract Task EditAsync(BoundField bound, FieldShape shape, FieldEdit<JsonNode?> edit, UndoLabel label, IUndoRecorder? into);

        /// <summary>The rows or the cards of a file, and what is wrong with it.</summary>
        public abstract IReadOnlyList<UiNode> Build(BuildContext ctx, string path);

        /// <summary>What has the fields of a file that <paramref name="schemaId"/> names.</summary>
        public FieldOwner Owner(string path, string schemaId) => new(path, [], schemaId, this);
    }

    /// <param name="build">The rows or the cards of a file that can be read.</param>
    /// <param name="changing">What a <see cref="Change"/> is called; null when only its <see cref="Fields"/> are changed.</param>
    private sealed class AuthoredFile<T>(
        InspectorPanel panel, AssetDocuments<T> documents, Func<BuildContext, string, T, IEnumerable<UiNode>> build, UndoLabel? changing = null) : AuthoredFile where T : class
    {
        private (T? Of, JsonObject? Json) _json;

        /// <summary>
        /// What its fields are in, given the one that is about to change if any, and the file with one of them changed. Null when all that is shown of it
        /// makes a <see cref="Change"/>.
        /// </summary>
        public (Func<T, BoundField?, JsonObject> Read, Func<T, BoundField, JsonObject, T> Write)? Fields { get; init; }

        /// <summary>What else there is to do once per frame.</summary>
        public Action<string?>? Framed { get; init; }

        public override bool Has(string path) => documents.Has(path);

        public override void Frame(string? shown)
        {
            if (shown is not null) documents.At(shown).Frame();
            Framed?.Invoke(shown);
        }

        public override JsonNode? Json(string path)
        {
            var data = documents.At(path).Doc;
            if (!ReferenceEquals(data, _json.Of)) _json = (data, data is null ? null : Fields!.Value.Read(data, null));
            return _json.Json;
        }

        public override IReadOnlyList<UiNode> Build(BuildContext ctx, string path)
        {
            var doc = documents.At(path);
            UiNode[] wrong = (doc.Doc is null ? doc.Error : doc.LoadError) is { } why ? [Wrong(ctx, "file-error", why)] : [];
            return [.. HasCards && wrong.Length > 0 ? [Body(wrong)] : wrong, .. doc.Doc is { } data ? build(ctx, path, data) : []];
        }

        /// <summary>Changes the file in one Undo step. What its format refuses is told, and leaves it as it is.</summary>
        public void Change(string path, Func<T, T> change)
        {
            var doc = documents.At(path);
            if (doc.File is not { } file) return;
            T next;
            try
            {
                next = change(file);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                panel.Toast(EditorToast.Failed(changing!.Invoke, ex.Message));
                panel.Invalidate();
                return;
            }
            if (!ReferenceEquals(next, file))
                EditorAsync.Track(panel._options.Main.Undo.GroupAsync(changing!, group => doc.CommitAsync(next, group)), "inspector.change_file");
        }

        public override Task EditAsync(BoundField bound, FieldShape shape, FieldEdit<JsonNode?> edit, UndoLabel label, IUndoRecorder? into)
        {
            var doc = documents.At(bound.Owner.Id);
            var (read, write) = Fields!.Value;
            if (doc.File is null) return Task.CompletedTask;
            var edited = panel._gestures.EditAsync(new DelegateFieldTarget<JsonNode?, JsonNode?, T>(
                key: bound.Key,
                label: label,
                undo: panel._options.Main.Undo,
                start: () => ToDisplay(shape, GetIn(read(doc.File, bound), bound.Path) ?? bound.Default),
                next: (from, apply) =>
                {
                    try
                    {
                        return write(doc.File, bound, (JsonObject)SetIn(read(doc.File, bound), bound.Path, ToWire(shape, apply(from?.DeepClone())))!);
                    }
                    catch (FormatException) when (edit.Phase is FieldPhase.Drag or FieldPhase.End && doc.Doc is not null)
                    {
                        // A drag stops at the last value that the file can have.
                        return doc.Doc;
                    }
                },
                preview: (next, _) =>
                {
                    doc.Preview(next);
                    return Task.CompletedTask;
                },
                write: (next, group) => doc.CommitAsync(next, group),
                revert: doc.RevertAsync), edit, into);
            panel.Invalidate();
            return edited;
        }
    }

    /// <summary>The file of this kind that is shown: the inspected Asset, or what a Component of the one selected Entity names.</summary>
    private string? Shown(AuthoredFile file)
    {
        if (InspectedAsset() is { } asset) return file.Has(asset) ? asset : null;
        return file.Link is (var component, var field) && Target().Ids is [var only] && _data.GetValueOrDefault(only)?.GetValueOrDefault(component) is JsonObject held &&
            JsonNodeHelpers.TryGetString(held[field], out var reference) && _options.Assets.PathOf(reference) is { } path && file.Has(path) ? path : null;
    }

    /// <summary>Whether the Inspector is where the file at <paramref name="path"/> is edited.</summary>
    public bool Edits(string path) => _files.Any(file => file.Has(path));

    /// <summary>What is wrong, in as many lines as it takes.</summary>
    private static UiNode Wrong(BuildContext ctx, string key, string problem) => new()
    {
        Key = $"{key}-row",
        Style = new UiStyle { Padding = new Edges(4.0, 0.0, 4.0, 0.0), MinWidth = 0.0 },
        Children =
        [
            new UiNode
            {
                Key = key,
                Style = new UiStyle { Color = ctx.Tokens.Color.Status.Danger, MinWidth = 0.0 },
                Text = new UiText(problem, EditorControls.TextStyleOf(ctx.Tokens.Type.Caption), Verbatim: true, Wrap: TextWrap.Word),
            },
        ],
    };
}
