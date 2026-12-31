using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;

namespace Icicle.Editor.Timeline;

/// <summary>
/// The Cutscene that is looked at. The Timeline edits it, the Inspector shows the fields of what is selected in it, and the
/// Viewport shows its picture and its shots. <see cref="Version"/> changes with everything they show of it.
/// </summary>
public sealed partial class CutsceneSession
{
    public const string Component = "icicle.Cutscene";
    public const string ShotComponent = "icicle.Shot";
    public const string PlayerComponent = "icicle.AnimationPlayer";
    public const string SoundKind = "icicle.audio";

    private readonly AppSession _main;
    private readonly AssetCatalogue _assets;
    private readonly Func<string, AppSession> _appOf;
    private readonly Action _rebuild;
    private readonly AppPoll _stateRead;
    private readonly AppPoll _lengthsRead;
    // Seconds by reference; null while the Asset is loading, or when it cannot be.
    private readonly Dictionary<string, float?> _lengths = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loading = new(StringComparer.Ordinal);
    private ImmutableArray<ulong?> _cast = [];
    private EntityIndex? _index;
    private string? _reference;
    // What _reference was when Open was found by it.
    private string? _openedAs;
    private string? _cursor;
    private bool _stale;
    private bool _reading;

    /// <param name="appOf">The App that a Selection id names.</param>
    public CutsceneSession(AppSession main, AssetCatalogue assets, Func<string, AppSession> appOf, Action<EditorToast> toast, Action rebuild)
    {
        (_main, _assets, _appOf, _rebuild) = (main, assets, appOf, rebuild);
        Documents = CutsceneEditor.Documents(main, toast, Bump);
        _stateRead = main.Poll("cutscene.state", 200.0, ReadStateAsync, ShowState);
        _lengthsRead = main.Poll("cutscene.lengths", 100.0, ReadLengthsAsync, ShowLengths);
        assets.OnChanged(changed =>
        {
            if (Open is { } open) Documents.Changed([open.Path]);
            _loading.UnionWith(_lengths.Keys.Where(reference => _assets.PathOf(reference) is { } path && changed.Contains(Paths.FileOf(path))));
            Resolve();
            Bump();
        });
        main.OnReplaced(() =>
        {
            (_cursor, IsPreviewed) = (null, false);
            _stale = true;
        });
    }

    public AssetDocuments<CutsceneData> Documents { get; }

    /// <summary>Counts what changed here; a Panel that shows some of it adds it to its own revision.</summary>
    public int Version { get; private set; }

    /// <summary>Whether a Cutscene is looked at, also one of an Entity that has no file yet.</summary>
    public bool IsOpen => Player is not null || _reference is not null;

    /// <summary>Goes up when another file or none is looked at. One that gets another name is the same as before.</summary>
    public int Turns { get; private set; }

    /// <summary>Whether the Entity names a file that is not there.</summary>
    public bool IsGone => Open is null && _reference is not null;

    /// <summary>The Selection id of the Entity that plays it; null for a file that was opened and that nobody plays here.</summary>
    public string? Player { get; private set; }

    /// <summary>The file, or null when the Entity has none, or when it is gone.</summary>
    public AssetDocument<CutsceneData>? Open { get; private set; }

    public CutsceneData? Data => Open?.Doc;

    public ImmutableArray<CutscenePart> Selected { get; private set; } = [];

    /// <summary>Whether the App shows it at the second of the playhead.</summary>
    public bool IsPreviewed
    {
        get;
        internal set
        {
            if (field == value) return;
            field = value;
            Bump();
        }
    }

    /// <summary>Whether the Viewport is to show what the Cutscene shows, instead of what the author's own camera sees.</summary>
    public bool Through
    {
        get;
        internal set
        {
            if (field == value) return;
            field = value;
            Bump();
        }
    }

    /// <summary>Why it cannot be played, in the words of the App.</summary>
    public string? Problem => _state?.Problem ?? Open?.LoadError;

    /// <summary>The place in the file of the shot that is shown, while it is previewed.</summary>
    public int? Shot => IsPreviewed ? _state?.Shot : null;

    private (string? Problem, int? Shot)? _state;

    /// <summary>Looks at the Cutscene of an Entity.</summary>
    public void Show(string player)
    {
        if (Player == player) return;
        Close();
        Player = player;
        _stale = true;
        Bump();
    }

    /// <summary>Looks at a file that no Entity here plays.</summary>
    public void ShowFile(string path)
    {
        Close();
        _reference = _assets.RefOf(CutsceneData.KindId, path);
        Resolve();
        Bump();
    }

    public void Close()
    {
        if (!IsOpen) return;
        (Player, Open, _reference, _index, _cast, _cursor, _state) = (null, null, null, null, [], null, null);
        (Selected, IsPreviewed, Through, _stale) = ([], false, false, false);
        Turns++;
        _stateRead.Forget();
        Bump();
    }

    public void Select(params ImmutableArray<CutscenePart> parts)
    {
        Selected = parts;
        Bump();
    }

    /// <summary>Components of the World changed; null when it may be all of them.</summary>
    public void WorldChanged(IReadOnlySet<string>? components)
    {
        if (components is null || components.Overlaps([Component, ShotComponent, PlayerComponent, "icicle.SceneId", "icicle.ChildOf", "icicle.SceneInstance"])) _stale = true;
    }

    /// <summary>Once per frame: reads again what may have changed.</summary>
    public void Frame(double now)
    {
        if (!IsOpen) return;
        if (_stale && !_reading && Player is { } player) EditorAsync.Track(ReadPlayerAsync(player), "cutscene.player");
        if (Player is not null) _stateRead.Tick(now);
        if (_loading.Count > 0) _lengthsRead.Tick(now);
        Open?.Frame();
        // What was selected may have gone with a change that somebody else made, or with Undo.
        if (Data is { } data && Selected.Any(part => !CutsceneEditor.Has(data, part))) Select([.. Selected.Where(part => CutsceneEditor.Has(data, part))]);
    }

    /// <summary>The Selection id of an Entity that plays the file at <paramref name="path"/>, or null.</summary>
    public async Task<string?> PlayerOfAsync(string path)
    {
        var index = await _main.IndexAsync();
        foreach (var entity in index.Order.Where(e => index.ComponentsOf(e).Contains(Component)))
        {
            if (await ReadAsync(_main, entity) is { } cutscene && AssetOf(cutscene) is { } asset && _assets.PathOf(asset) == path) return index.IdOf(entity);
        }
        return null;
    }

    private static async Task<JsonObject?> ReadAsync(AppSession app, ulong entity) =>
        (await app.CallAsync("world.get_components", new JsonObject { ["entity"] = entity, ["components"] = JsonUtil.StringArray([Component]) }))?["components"]?[Component] as JsonObject;

    private static string? AssetOf(JsonObject cutscene) => JsonNodeHelpers.TryGetString(cutscene["asset"], out var asset) && asset.Length > 0 ? asset : null;

    private async Task ReadPlayerAsync(string player)
    {
        (_reading, _stale) = (true, false);
        try
        {
            var app = _appOf(player);
            var index = await app.IndexAsync();
            var cutscene = index.EntityOf(player) is { } entity ? await ReadAsync(app, entity) : null;
            if (Player != player) return;
            if (cutscene is null)
            {
                Close();
                return;
            }
            _index = index;
            _cast = [.. (cutscene["cast"] as JsonArray ?? []).Select(static given => ValueCodec.TryDecodeEntityId(given, out var who) && !who.IsNone ? who.Raw : (ulong?)null)];
            _reference = AssetOf(cutscene);
            Resolve();
            Bump();
        }
        catch (Exception ex) when (AppSession.IsTransient(ex))
        {
            _stale = true;
        }
        finally
        {
            _reading = false;
        }
    }

    private void Resolve()
    {
        var path = _reference is null ? null : _assets.PathOf(_reference);
        if (path == Open?.Path) return;
        var renamed = Open is not null && path is not null && (_reference == _openedAs || _assets.AssetOf(Open.Path) is null);
        (Open, _openedAs) = (path is null ? null : Documents.At(path), _reference);
        if (!renamed)
        {
            Selected = [];
            Turns++;
        }
        Open?.Frame();
    }

    private async Task<JsonNode?> ReadStateAsync()
    {
        if (Player is not { } player) return null;
        var asked = new JsonObject { ["entity"] = player };
        if (_cursor is not null) asked["since"] = _cursor;
        return await _appOf(player).CallAsync("cutscene.state", asked);
    }

    private void ShowState(JsonNode? read)
    {
        if (read?["updates"] is not JsonArray { Count: > 0 } updates) return;
        _cursor = JsonNodeHelpers.TryGetString(read["cursor"], out var cursor) ? cursor : null;
        _state = updates[^1] is not JsonObject now ? null : (
            JsonNodeHelpers.TryGetString(now["problem"], out var problem) ? problem : null,
            JsonNodeHelpers.TryGetInt64(now["shot"], out var shot) ? (int)shot : null);
        Bump();
    }

    /// <summary>How many seconds an Animation Clip or a sound takes; null until the App has loaded it.</summary>
    public float? LengthOf(string reference)
    {
        if (_lengths.TryGetValue(reference, out var length)) return length;
        _lengths[reference] = null;
        _loading.Add(reference);
        return null;
    }

    private async Task<IReadOnlyList<(string Reference, float? Length)>> ReadLengthsAsync()
    {
        var read = new List<(string, float?)>();
        foreach (var reference in _loading.ToArray())
        {
            try
            {
                var asset = new JsonObject { ["ref"] = reference };
                await _main.CallAsync("asset.load", asset.DeepClone().AsObject());
                var info = await _main.CallAsync("asset.info", asset);
                if (JsonNodeHelpers.TryGetBool(info?["pending"], out var pending) && pending) continue;
                read.Add((reference, JsonNodeHelpers.TryGetDouble(info?["details"]?["duration"], out var length) ? (float)length : null));
            }
            catch (IcicleError ex) when (!AppSession.IsTransient(ex))
            {
                // One that is not there has no length, and what is wrong with it is the problem that the App tells.
                read.Add((reference, null));
            }
        }
        return read;
    }

    private void ShowLengths(IReadOnlyList<(string Reference, float? Length)> read)
    {
        foreach (var (reference, length) in read)
        {
            _loading.Remove(reference);
            _lengths[reference] = length;
        }
        if (read.Count > 0) Bump();
    }

    /// <summary>
    /// Who has a name of the file, by the rule of the game: whom the Entity gives for it, who has it in the same Scene Instance, and then
    /// anyone with that Scene Id.
    /// </summary>
    public ulong? Find(string name)
    {
        if (_index is not { } index || Data is not { } data) return null;
        var part = Array.IndexOf([.. data.Cast], name);
        if (part >= 0 && part < _cast.Length && _cast[part] is { } given) return given;
        var beside = Prefix;
        return (beside.Length > 0 ? index.EntityOf(beside + name) : null) ?? index.EntityOf(name);
    }

    // What the Scene Ids of the Scene Instance begin with that the Entity is in.
    private string Prefix => Player is { } player ? player[..(player.LastIndexOf('/') + 1)] : "";

    /// <summary>What an Entity with this Selection id is called in the file: short, when it is in the same Scene Instance as who plays it.</summary>
    public string NameOf(string id) => id.StartsWith(Prefix, StringComparison.Ordinal) ? id[Prefix.Length..] : id;

    /// <summary>The names that a block can be given: the cast, and then who is in the Scene; with <paramref name="component"/> only who has that, or has it in what is below.</summary>
    public IReadOnlyList<string> Names(string? component = null)
    {
        if (_index is not { } index) return [.. Data?.Cast ?? []];
        bool Fits(ulong entity) => component is null || index.ComponentsOf(entity).Contains(component) || (component == PlayerComponent && index.ChildrenOf(entity).Any(Fits));
        var beside = Prefix;
        return
        [
            .. (Data?.Cast ?? []).Where(name => Find(name) is not { } who || Fits(who))
                .Concat(index.Order.Where(Fits).Select(index.SceneIdOf).OfType<string>().Where(id => beside.Length > 0 && id.StartsWith(beside, StringComparison.Ordinal)).Select(id => id[beside.Length..]))
                .Concat(index.Selectable.Where(id => index.EntityOf(id) is { } who && Fits(who)))
                .Distinct(StringComparer.Ordinal),
        ];
    }

    /// <summary>What is wrong with a block, or null: what the App tells of it, or that nobody has a name in it.</summary>
    public string? ProblemOf(MessageCatalog messages, CutscenePart part)
    {
        if (Data is not { } data || !CutsceneEditor.Has(data, part)) return null;
        var problem = Problem;
        if (problem is not null && CutsceneEditor.AssetOf(data, part) is { } asset && _assets.PathOf(asset) is { } path && (problem.Contains(path, StringComparison.Ordinal) || problem.Contains(asset, StringComparison.Ordinal))) return problem;
        if (problem is not null && BlockRegex().Match(problem) is { Success: true } block &&
            block.Groups[1].Value == CutsceneEditor.NameOf(part.List) && block.Groups[2].Value == (part.Index + 1).ToString(CultureInfo.InvariantCulture)) return problem;
        if (_index is null || CutsceneEditor.NamesIn(data, part).FirstOrDefault(name => Find(name) is null) is not { } missing) return null;
        return problem?.Contains($"\"{missing}\"", StringComparison.Ordinal) == true ? problem : messages.Format(I18nKeys.TimelineNobody, ("name", missing));
    }

    [GeneratedRegex(@"\b(shot|clip|sound|text|event|keys) (\d+)\b")]
    private static partial Regex BlockRegex();

    private void Bump()
    {
        Version++;
        _rebuild();
    }
}
