using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.UI;

namespace Icicle.Editor.Inspector;

/// <summary>One shading model descriptor returned by <c>render.shading_models</c>.</summary>
public sealed record ShadingModelInfo(string Id, JsonObject Schema);

/// <summary>Rendered material preview sphere thumbnail keyed by its pixel hash.</summary>
public sealed record MaterialThumbnail(RgbaImage Pixels, string Key)
{
    public UiImageSource ToImageSource() => UiImageSource.FromPixels(Pixels, $"material/{Key}");
}

/// <summary>Configuration options for <see cref="MaterialFiles"/>.</summary>
public sealed record MaterialFilesOptions(
    AppSession Main,
    Func<string, string> NameOf,
    Action<EditorToast> Toast,
    Action Rebuild,
    Func<double> Now);

/// <summary>
/// Manages editable <c>.material</c> <see cref="AssetDocument{T}"/> instances, shading-model switches,
/// and debounced preview sphere rendering via <c>render.thumbnail</c>.
/// </summary>
public sealed class MaterialFiles
{
    public const double ThumbnailDebounceMs = 150.0;
    public const int PreviewSize = 128;

    private readonly MaterialFilesOptions _options;
    private readonly AssetDocuments<JsonObject> _documents;
    private ImmutableArray<ShadingModelInfo> _models = [];
    private AssetDocument<JsonObject>? _shown;
    private JsonObject? _drawnDoc;
    private double? _dueAt;
    private bool _drawing;
    private MaterialThumbnail? _thumbnail;

    public MaterialFiles(MaterialFilesOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _documents = new AssetDocuments<JsonObject>(new AssetDocumentsOptions<JsonObject>(
            Main: options.Main,
            Kind: "icicle.material",
            Extension: AssetSuffixes.Material,
            Decode: async (_, json) =>
            {
                var resp = await options.Main.OnceAsync("render.shading_models") as JsonObject;
                _models = ParseModels(resp?["models"]);
                return json is not null ? (JsonObject)json.DeepClone() : new JsonObject();
            },
            NameOf: options.NameOf,
            Encode: static doc => doc,
            Toast: options.Toast,
            Rebuild: options.Rebuild));
    }

    /// <summary>Whether <paramref name="path"/> names a standalone authored <c>.material</c> file.</summary>
    public static bool IsMaterialFile(string path) =>
        AssetId.EndsIn(path, AssetSuffixes.Material) && !path.Contains('#', StringComparison.Ordinal);

    /// <summary>
    /// Converts <paramref name="doc"/> to <paramref name="model"/>, keeping compatible
    /// <c>params</c>, <c>renderState</c>, and <c>switches</c> entries (including enum membership checks).
    /// </summary>
    public static JsonObject WithShadingModel(JsonObject doc, ShadingModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(model);
        var props = model.Schema["properties"] as JsonObject;
        var next = new JsonObject { ["shadingModel"] = model.Id };

        void CopySection(string section)
        {
            if (doc[section] is not JsonObject values) return;
            if (props?[section] is not JsonObject sectionSchema ||
                sectionSchema["properties"] is not JsonObject allowed)
            {
                return;
            }
            var kept = new JsonObject();
            foreach (var (name, value) in values)
            {
                if (allowed[name] is not JsonObject fieldSchema) continue;
                if (fieldSchema["enum"] is JsonArray enumOpts)
                {
                    var match = false;
                    var sig = JsonUtil.ToCompactJson(value);
                    foreach (var opt in enumOpts)
                    {
                        if (string.Equals(JsonUtil.ToCompactJson(opt), sig, StringComparison.Ordinal))
                        {
                            match = true;
                            break;
                        }
                    }
                    if (!match) continue;
                }
                kept[name] = value?.DeepClone();
            }
            if (kept.Count > 0) next[section] = kept;
        }

        CopySection("params");
        CopySection("renderState");
        CopySection("switches");
        return next;
    }

    public AssetDocument<JsonObject> At(string path) => _documents.At(path);

    public void Changed(IEnumerable<string> paths) => _documents.Changed(paths);

    public MaterialThumbnail? Thumbnail(string path) =>
        string.Equals(path, _shown?.Path, StringComparison.Ordinal) ? _thumbnail : null;

    public IReadOnlyList<ShadingModelInfo> Models => _models;

    /// <summary>Once per frame: refreshes the displayed material document and debounces sphere preview draws.</summary>
    public void Frame(string? path)
    {
        if (!string.Equals(path, _shown?.Path, StringComparison.Ordinal))
        {
            _shown = path is null ? null : _documents.At(path);
            _thumbnail = null;
            _drawnDoc = null;
            _dueAt = null;
        }
        if (_shown is null) return;
        _shown.Frame();
        var doc = _shown.Doc;
        if (doc is null) return;
        if (!ReferenceEquals(doc, _drawnDoc))
        {
            _dueAt = _options.Now() + (_drawnDoc is not null ? ThumbnailDebounceMs : 0.0);
            _drawnDoc = doc;
        }
        if (!_dueAt.HasValue || _options.Now() < _dueAt.Value || _drawing) return;
        _dueAt = null;
        EditorAsync.Track(DrawAsync(_shown), "material.thumbnail");
    }

    private async Task DrawAsync(AssetDocument<JsonObject> document)
    {
        _drawing = true;
        try
        {
            var result = await _options.Main.CallAsync("render.thumbnail", new JsonObject
            {
                ["ref"] = document.Ref,
                ["size"] = PreviewSize * 2,
                ["inline"] = "preview",
                ["file"] = false,
            }) as JsonObject;
            if (!ReferenceEquals(document, _shown) ||
                result?["preview"] is not JsonObject preview ||
                !JsonNodeHelpers.TryGetString(preview["base64"], out var base64))
            {
                return;
            }
            var hash = JsonNodeHelpers.TryGetString(result["pixelHash"], out var ph) ? ph : string.Empty;
            _thumbnail = new MaterialThumbnail(PngCodec.Decode(Convert.FromBase64String(base64)), hash);
            _options.Rebuild();
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("material.thumbnail", ex);
            if (ReferenceEquals(document, _shown))
                _dueAt = _options.Now() + ThumbnailDebounceMs;
        }
        finally
        {
            _drawing = false;
        }
    }

    private static ImmutableArray<ShadingModelInfo> ParseModels(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count == 0) return [];
        var builder = ImmutableArray.CreateBuilder<ShadingModelInfo>(arr.Count);
        foreach (var item in arr)
        {
            if (item is JsonObject mo &&
                JsonNodeHelpers.TryGetString(mo["id"], out var id) &&
                mo["schema"] is JsonObject schema)
            {
                builder.Add(new ShadingModelInfo(id, (JsonObject)schema.DeepClone()));
            }
        }
        return builder.MoveToImmutable();
    }
}
