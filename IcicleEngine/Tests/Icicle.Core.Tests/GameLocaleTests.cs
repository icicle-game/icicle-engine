using Icicle.Core;
using System.Text.Json.Nodes;

namespace Icicle.Core.Tests;

public sealed class GameLocaleTests
{
    private const string Messages = """
        format = "icicle.locale@1"
        fallback = "en"

        [languages.en]
        font = "ui"
        plural = "one-other"
        [languages.en.text]
        play = "Play"
        hello = "Hello, {name}!"
        items = { one = "{count} light", other = "{count} lights" }
        escaped = "{{a}} {name} {name}"
        [languages.zh]
        font = "han"
        plural = "other"
        [languages.zh.text]
        hello = "你好，{name}！"
        items = "点亮了 {count} 盏灯"
        """;

    [Fact]
    public void FallbackFormattingAndPluralChoiceAreIndependentOfTheSystemCulture()
    {
        var catalog = GameCatalog.Parse(TomlCodec.Parse(Messages));
        var locale = new GameLocale(catalog, "ZH-Hans-CN");
        Assert.Equal("zh", locale.Language);
        Assert.Equal("han", locale.Font);
        Assert.Equal("Play", locale.Text("play"));
        Assert.Equal("你好，e\u0301！", locale.Text("hello", ("name", "e\u0301")));
        Assert.Equal("点亮了 2 盏灯", locale.Count("items", 2));
        Assert.Equal("[absent]", locale.Text("absent"));
        Assert.True(locale.Select("en-US"));
        Assert.Equal("1 light", locale.Count("items", 1));
        Assert.Equal("0 lights", locale.Count("items", 0));
        Assert.Equal("{a} {name} {name}", locale.Text("escaped", ("name", "{name}")));
        Assert.Throws<FormatException>(() => locale.Text("hello"));
        Assert.Throws<ArgumentException>(() => locale.Text("hello", ("name", "A"), ("name", "B")));
        Assert.Equal("en", new GameLocale(catalog, "zz").Language);
    }

    [Fact]
    public async Task SettingsAndPseudoLanguageSurviveReloadWithoutTouchingOtherPlayers()
    {
        var memory = new MemoryStorage();
        var profile = new PlayerStorage(memory, "first");
        var catalog = GameCatalog.Parse(TomlCodec.Parse(Messages));
        var locale = new GameLocale(catalog);
        int changes = 0;
        locale.Changed += () => changes++;
        Assert.False(locale.Select("en"));
        Assert.True(locale.Select("en-XA"));
        var name = "N\u0303 {score}";
        var output = locale.Text("hello", ("name", name));
        Assert.Contains(name, output);
        Assert.StartsWith("[", output);
        Assert.EndsWith("]", output);
        Assert.True(output.Length > "Hello, !".Length + name.Length);
        Assert.False(locale.Select("en-XA"));
        Assert.Equal(1, changes);
        await locale.SaveAsync(profile);
        var reopened = new GameLocale(GameCatalog.Parse(TomlCodec.Parse(TomlCodec.Emit(catalog.ToJson()))));
        await reopened.RestoreAsync(new PlayerStorage(memory, "first"));
        Assert.Equal("en-XA", reopened.Language);
        await reopened.RestoreAsync(new PlayerStorage(memory, "second"));
        Assert.Equal("en", reopened.Language);
    }

    [Fact]
    public async Task LoadedResourceChangesAreObservableAndInvalidPlaceholdersAreRejected()
    {
        var source = MemoryAssetSource.FromText("game.files", new Dictionary<string, string> { ["Assets/Test.locale"] = Messages });
        await using var app = App.Create(new AppOptions(Plugins: [new PluginDefinition("game.localization", register: [source])]));
        await app.StartAsync();
        uint handle = app.Assets.Load("icicle.locale:Assets/Test.locale");
        await app.Assets.SettledAsync();
        app.Step(0);
        var catalog = Assert.IsType<GameCatalog>(app.Assets.GetData(handle));
        var locale = new GameLocale(catalog);
        int changes = 0;
        locale.Changed += () => changes++;
        locale.Replace(catalog);
        locale.Replace(GameCatalog.Parse(TomlCodec.Parse(Messages.Replace("Play", "Go"))));
        Assert.Equal(1, changes);
        Assert.Equal("Go", locale.Text("play"));
        Assert.Throws<FormatException>(() => GameCatalog.Parse(TomlCodec.Parse(Messages.Replace("{name}！", "{user}！"))));
        Assert.Throws<FormatException>(() => GameCatalog.Parse(TomlCodec.Parse(Messages.Replace("{name}！", "{user！"))));
        Assert.Throws<FormatException>(() => GameCatalog.Parse(TomlCodec.Parse(Messages.Replace("one-other", "unknown"))));
    }
}
