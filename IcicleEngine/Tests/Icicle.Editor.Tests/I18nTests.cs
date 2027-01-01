using System.Text.Json.Nodes;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Animation;
using Icicle.Particles;
using Icicle.Physics;
using Icicle.Render;
using Icicle.Render.Materials;
using Icicle.UI;

namespace Icicle.Editor.Tests;

public sealed class I18nTests
{
    private static readonly (string Section, int Count)[] ExpectedSections =
    [
        ("shell", 44),
        ("start", 54),
        ("panels", 12),
        ("profiler", 13),
        ("dock", 35),
        ("menus", 10),
        ("commands", 251),
        ("descriptions", 258),
        ("settings", 43),
        ("projectSettings", 30),
        ("publish", 32),
        ("plugins", 20),
        ("pluginHints", 20),
        ("optionHints", 19),
        ("palette", 7),
        ("categories", 18),
        ("themeDiagnostics", 15),
        ("console", 14),
        ("hierarchy", 35),
        ("viewport", 146),
        ("fields", 12),
        ("fieldGallery", 21),
        ("common", 18),
        ("themeEditor", 27),
        ("dnd", 10),
        ("inspector", 102),
        ("timeline", 46),
        ("assets", 63),
        ("assetTypes", 23),
        ("vfx", 33),
        ("vfxNodes", 5),
        ("vfxPins", 5),
        ("vfxParams", 54),
        ("animGraph", 69),
        ("components", 104),
        ("inspectorFields", 509),
        ("inspectorValues", 177),
    ];

    [Fact]
    public void GeneratedI18nKeysMatchEnUsCatalogAndPlaceholderArity()
    {
        var en = MessageCatalog.EnUs;
        Assert.Equal(I18nKeys.TotalCount, en.TotalCount);
        Assert.Equal("shell.mainMenu", I18nKeys.ShellMainMenu);
        Assert.Equal("shell.playing", I18nKeys.ShellPlaying);
        Assert.Equal(0, I18nKeys.PlaceholderCount(I18nKeys.ShellMainMenu));
        Assert.Equal(1, I18nKeys.PlaceholderCount(I18nKeys.ShellPlaying));
        Assert.Equal(2, I18nKeys.PlaceholderCount(I18nKeys.ShellEntities));

        var constants = typeof(I18nKeys)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(static f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(static f => (string)f.GetRawConstantValue()!)
            .ToArray();
        Assert.Equal(en.TotalCount, constants.Length);

        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in en.SectionOrder)
        {
            foreach (var key in en.KeyOrder(section))
            {
                expected.Add($"{section}.{key}");
                Assert.Equal(en.GetPlaceholders(section, key).Length, I18nKeys.PlaceholderCount($"{section}.{key}"));
            }
        }
        Assert.Equal(expected, constants.ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public void EnUsAndZhCnHaveTheExpectedSectionsAndIsomorphicEntries()
    {
        var en = MessageCatalog.EnUs;
        var zh = MessageCatalog.ZhCn;

        Assert.Equal(37, en.Sections.Count);
        Assert.Equal(37, zh.Sections.Count);
        Assert.Equal(ExpectedSections.Sum(section => section.Item2), en.TotalCount);
        Assert.Equal(ExpectedSections.Sum(section => section.Item2), zh.TotalCount);
        Assert.Equal<string>(ExpectedSections.Select(static s => s.Section), en.SectionOrder);
        Assert.Equal<string>(en.SectionOrder, zh.SectionOrder);

        foreach (var (section, expectedCount) in ExpectedSections)
        {
            var enSec = en.Sections[section];
            var zhSec = zh.Sections[section];
            Assert.Equal(expectedCount, enSec.Count);
            Assert.Equal(expectedCount, zhSec.Count);
            Assert.Equal<string>(en.KeyOrder(section), zh.KeyOrder(section));

            foreach (var key in en.KeyOrder(section))
            {
                var enPh = MessageCatalog.ExtractPlaceholders(enSec[key]);
                var zhPh = MessageCatalog.ExtractPlaceholders(zhSec[key]);
                Assert.True(
                    enPh.SequenceEqual(zhPh),
                    $"Placeholder mismatch for {section}.{key}: en=[{string.Join(",", enPh)}] vs zh=[{string.Join(",", zhPh)}]");
                Assert.Equal(en.IsParameterized(section, key), zh.IsParameterized(section, key));
                Assert.False(string.IsNullOrEmpty(enSec[key]), $"Empty en-US string at {section}.{key}");
                Assert.False(string.IsNullOrEmpty(zhSec[key]), $"Empty zh-CN string at {section}.{key}");
            }
        }
    }

    [Fact]
    public void EnUsAndZhCnFormattersMatchExpectedLocaleOutputs()
    {
        var en = MessageCatalog.EnUs;
        var zh = MessageCatalog.ZhCn;

        Assert.Equal("Create Empty Entity", en.Get("commands", "entityCreateEmpty"));
        Assert.Equal("Playing · 00:12.4", en.Format("shell", "playing", ("seconds", 12.4)));
        Assert.Equal("运行中 · 00:12.4", zh.Format("shell", "playing", ("seconds", 12.4)));
        Assert.Equal("Paused · Step 1,204", en.Format("shell", "paused", ("frame", 1204)));
        Assert.Equal("已暂停 · 第 1,204 步", zh.Format("shell", "paused", ("frame", 1204)));
        Assert.Equal("1 entity", en.Format("shell", "entities", ("selected", 0), ("entities", 1)));
        Assert.Equal("3 selected · 12 entities", en.Format("shell", "entities", ("selected", 3), ("entities", 12)));
        Assert.Equal("已选 3 个 · 12 个实体", zh.Format("shell", "entities", ("selected", 3), ("entities", 12)));
        Assert.Equal("Couldn't run Save As.", en.Format("commands", "failed", ("title", "Save As…")));
        Assert.Equal("无法执行“另存为”。", zh.Format("commands", "failed", ("title", "另存为…")));
        Assert.Equal("“Fjord” has 1 error. Fix the theme file to use it.", en.Format("settings", "themeBroken", ("name", "Fjord"), ("errors", 1)));
        Assert.Equal("“Fjord” has 3 errors. Fix the theme file to use it.", en.Format("settings", "themeBroken", ("name", "Fjord"), ("errors", 3)));
        Assert.Equal("必须是字符串。", zh.Format("themeDiagnostics", "wrong-type", ("expected", "string")));
        Assert.Equal("必须是数字。", zh.Format("themeDiagnostics", "wrong-type", ("expected", "number")));
        Assert.Equal("必须是表。", zh.Format("themeDiagnostics", "wrong-type", ("expected", "table")));
        Assert.Equal("That isn't an Animation Clip of this project", en.Format("inspector", "noSuchAsset", ("type", "Animation Clip")));
        Assert.Equal("That isn't a Mesh of this project", en.Format("inspector", "noSuchAsset", ("type", "Mesh")));
        Assert.Equal("2 m", en.Format("viewport", "meters", ("value", 2)));
        Assert.Equal("0.5 m", en.Format("viewport", "meters", ("value", 0.5)));
        Assert.Equal("0.25 m", en.Format("viewport", "meters", ("value", 0.25)));
        Assert.Equal("60 fps · 16.6 ms", en.Format("shell", "frame", ("fps", 60), ("ms", 16.64)));
        Assert.Equal("125%", en.Format("shell", "uiScale", ("ratio", 1.25)));
        Assert.Equal("The 1 pair passes", en.Format("themeEditor", "allPass", ("count", 1)));
        Assert.Equal("All 34 pairs pass", en.Format("themeEditor", "allPass", ("count", 34)));
    }

    [Fact]
    public void LocaleFormattersFormatNumbersQuantitiesClockAndAgo()
    {
        var f = LocaleFormatters.For(EditorLocales.EnUs);
        Assert.Equal("1,204", f.Integer(1204));
        Assert.Equal("8", f.Integer(7.6));
        Assert.Equal("16.6", f.Decimal(16.64, 1));
        Assert.Equal("2.00", f.Decimal(2, 2));
        Assert.Equal("12,345.7", f.Decimal(12345.678, 1));
        Assert.Equal("67%", f.Percent(0.666));
        Assert.Equal("125%", f.Percent(1.25));
        Assert.Equal("16.6 ms", f.Quantity(16.62, LocaleUnits.Milliseconds, 1));
        Assert.Equal("60 fps", f.Quantity(60, LocaleUnits.Fps));
        Assert.Equal("1,500 m", f.Quantity(1500, LocaleUnits.Meters));
        Assert.Equal("90°", f.Quantity(90, LocaleUnits.Degrees));
        Assert.Equal("50%", f.Quantity(50, LocaleUnits.Percent));

        var forms = new PluralForms("# assets selected", One: "# asset selected");
        Assert.Equal("1 asset selected", f.Plural(1, forms));
        Assert.Equal("0 assets selected", f.Plural(0, forms));
        Assert.Equal("1,204 assets selected", f.Plural(1204, forms));
        Assert.Equal("1 items", f.Plural(1, new PluralForms("# items")));

        Assert.Equal("00:12.4", f.Clock(12.4));
        Assert.Equal("00:02.3", f.Clock(2.3));
        Assert.Equal("00:00.0", f.Clock(0.09));
        Assert.Equal("12:34.9", f.Clock(754.99));

        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal("2h ago", f.Ago(now - 2 * 3_600_000L, now));
        Assert.Equal("3d ago", f.Ago(now - 72 * 3_600_000L, now));
        Assert.Equal("5m ago", f.Ago(now - 5 * 60_000L, now));
        Assert.Equal("1m ago", f.Ago(now - 5_000L, now));
        var older = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal("Nov 12, 2026", f.Ago(older, now));

        var zh = LocaleFormatters.For(EditorLocales.ZhCn);
        Assert.Equal("2小时前", zh.Ago(now - 2 * 3_600_000L, now));
        Assert.Equal("2026年11月12日", zh.Ago(older, now));
    }

    [Fact]
    public void PseudoLocalizerAccentsPadsWrapsAndDetectsUntranslated()
    {
        Assert.Equal("［Íðļé汉汉］", PseudoLocalizer.LocalizeString("Idle"));
        Assert.Equal("［Šñáƥ ţó Ĝŕíð汉汉汉汉］", PseudoLocalizer.LocalizeString("Snap to Grid"));
        Assert.Equal("［Importing 3 of 12汉汉汉汉汉汉］", PseudoLocalizer.Wrap("Importing 3 of 12"));

        var xa = MessageCatalog.EnXa;
        Assert.Equal("［Íðļé汉汉］", xa.Get("shell", "idle"));
        Assert.Equal("［Importing 3 of 12汉汉汉汉汉汉］", xa.Format("shell", "importing", ("done", 3), ("total", 12)));
        Assert.Equal(ExpectedSections.Sum(section => section.Item2), xa.TotalCount);

        // Zero-arg function messages are wrapped without accenting, matching catalog semantics.
        var invalidMode = xa.Format("themeDiagnostics", "invalid-mode");
        Assert.StartsWith("［Must be \"dark\" or \"light\".", invalidMode);
        Assert.EndsWith("］", invalidMode);

        var tree = new TextInspectNode(
            Children:
            [
                new TextInspectNode(Text: new InspectableText("［Íðļé汉汉］")),
                new TextInspectNode(Text: new InspectableText("Hard-coded")),
                new TextInspectNode(Placeholder: "Filter entities"),
                new TextInspectNode(Children: [new TextInspectNode(Text: new InspectableText("Nested"))]),
                new TextInspectNode(Text: PseudoLocalizer.Verbatim("main.scene")),
                new TextInspectNode(Text: new InspectableText("Camera")),
            ]);
        Assert.Equal<string>(["Hard-coded", "Filter entities", "Nested", "Camera"], PseudoLocalizer.Untranslated(tree));
    }

    [Fact]
    public void LocaleResolverMatchesExactAndLanguageScriptTags()
    {
        Assert.Equal("en-US", LocaleResolver.MatchLocale(["en-US"]));
        Assert.Equal("en-XA", LocaleResolver.MatchLocale(["EN-xa"]));
        Assert.Equal("en-US", LocaleResolver.MatchLocale(["en-XB"]));
        Assert.Equal("en-US", LocaleResolver.MatchLocale(["en"]));
        Assert.Equal("en-US", LocaleResolver.MatchLocale(["en-GB"]));
        Assert.Equal("en-US", LocaleResolver.MatchLocale(["en-Latn-AU"]));

        Assert.Equal("zh-CN", LocaleResolver.MatchLocale(["zh"]));
        Assert.Equal("zh-CN", LocaleResolver.MatchLocale(["zh-SG"]));
        Assert.Equal("zh-CN", LocaleResolver.MatchLocale(["zh-Hans-HK"]));
        Assert.Equal("zh-CN", LocaleResolver.MatchLocale(["ZH-cn"]));
        Assert.Equal("en-US", LocaleResolver.MatchLocale(["zh-TW", "en-GB"]));
        Assert.Equal("zh-CN", LocaleResolver.MatchLocale(["zh-HK", "zh"]));

        Assert.Equal("en-XA", LocaleResolver.MatchLocale(["fr-FR", "en-XA"]));
        Assert.Equal("en-XA", LocaleResolver.MatchLocale(["en-Cyrl", "en-XA"]));
        Assert.Equal("en-XA", LocaleResolver.MatchLocale(["not a tag", "en-XA"]));
        Assert.Equal("en-US", LocaleResolver.MatchLocale(["fr-FR", "de"]));
        Assert.Equal("en-US", LocaleResolver.MatchLocale([]));

        Assert.Equal("zh-CN", LocaleResolver.ResolvePreference("system", ["zh-SG"]));
        Assert.Equal("zh-CN", LocaleResolver.ResolvePreference("zh-CN", ["en-US"]));
        Assert.Equal("en-XA", LocaleResolver.ResolvePreference("en-XA", ["zh-CN"]));
        Assert.Equal("English (US)", EditorLocales.LanguageNames["en-US"]);
        Assert.Equal("简体中文", EditorLocales.LanguageNames["zh-CN"]);
    }

    [Fact]
    public void TermsAndCaseCheckBannedTermsAndCapitalization()
    {
        Assert.Equal<string>(["Studio", "Level"], TermsAndCase.FindBannedTerms("Open this Studio Level"));
        Assert.Empty(TermsAndCase.FindBannedTerms("Open this Scene in the Editor"));
        Assert.True(TermsAndCase.IsTitleCase("Save Scene As"));
        Assert.True(TermsAndCase.IsTitleCase("Snap to Grid"));
        Assert.False(TermsAndCase.IsTitleCase("Save scene as"));
        Assert.True(TermsAndCase.IsSentenceCase("Opens the Command Palette for GPU actions."));
    }

    [Fact]
    public void MessageCatalogTypedOverloadsMatchDynamicFormatAcrossLocales()
    {
        foreach (var cat in new[] { MessageCatalog.EnUs, MessageCatalog.ZhCn, MessageCatalog.EnXa })
        {
            Assert.Equal(
                cat.Format("viewport", "statsFrame", ("fps", 59.6), ("ms", 16.77)),
                cat.Format("viewport", "statsFrame", "fps", 59.6, "ms", 16.77));
            Assert.Equal(
                cat.Format("viewport", "statsCpu", ("ms", 4.25)),
                cat.Format("viewport", "statsCpu", "ms", 4.25));
            Assert.Equal(
                cat.Format("viewport", "statsCpu", ("ms", 4.25)),
                cat.Format("viewport", "statsCpu", 4.25));
            Assert.Equal(
                cat.Format("console", "repeated", ("count", 12)),
                cat.Format("console", "repeated", "count", 12));
            Assert.Equal(
                cat.Format("console", "repeated", ("count", 12)),
                cat.Format("console", "repeated", 12));
            Assert.Equal(
                cat.Format("commands", "failed", ("title", "Save As…")),
                cat.Format("commands", "failed", "title", "Save As…"));
            Assert.Equal(
                cat.Format("commands", "failed", ("title", "Save As…")),
                cat.Format("commands", "failed", "Save As…"));
            Assert.Equal(
                cat.Format("settings", "keymapUnknownCommand", ("id", "foo.bar")),
                cat.Format("settings", "keymapUnknownCommand", "id", "foo.bar"));
            Assert.Equal(
                cat.Format("settings", "keymapUnknownCommand", ("id", "foo.bar")),
                cat.Format("settings", "keymapUnknownCommand", "foo.bar"));
        }

        // Unmatched placeholders remain verbatim in compiled template rendering.
        Assert.Contains("{id}", MessageCatalog.EnUs.Format("settings", "keymapUnknownCommand", "other", "x"), StringComparison.Ordinal);
        // Duplicate tuple args honor last-write-wins without allocating a dictionary.
        Assert.Equal(
            MessageCatalog.EnUs.Format("settings", "keymapUnknownCommand", ("id", "second")),
            MessageCatalog.EnUs.Format("settings", "keymapUnknownCommand", ("id", "first"), ("id", "second")));
        // Single-value overload rejects multi-placeholder keys.
        Assert.Throws<InvalidOperationException>(() => MessageCatalog.EnUs.Format("viewport", "statsFrame", 60.0));
    }

    [Fact]
    public void MessageCatalogSingleKeyOverloadsMatchSectionKeyOverloadsAcrossLocales()
    {
        foreach (var cat in new[] { MessageCatalog.EnUs, MessageCatalog.ZhCn, MessageCatalog.EnXa })
        {
            Assert.Equal(cat.Get("shell", "mainMenu"), cat.Get(I18nKeys.ShellMainMenu));
            Assert.True(cat.TryGet(I18nKeys.CommandsEntityCreateEmpty, out var found));
            Assert.Equal(cat.Get("commands", "entityCreateEmpty"), found);
            Assert.False(cat.TryGet("missing.key", out _));
            Assert.Equal(cat.Format("shell", "playing", ("seconds", 12.4)), cat.Format(I18nKeys.ShellPlaying, ("seconds", 12.4)));
            Assert.Equal(cat.Format("viewport", "statsCpu", 4.25), cat.Format(I18nKeys.ViewportStatsCpu, 4.25));
            Assert.Equal(cat.Format("console", "repeated", 12), cat.Format(I18nKeys.ConsoleRepeated, 12));
            Assert.Equal(
                cat.Format("viewport", "statsFrame", "fps", 59.6, "ms", 16.77),
                cat.Format(I18nKeys.ViewportStatsFrame, "fps", 59.6, "ms", 16.77));
            Assert.Equal(
                cat.Format("themeDiagnostics", "invalid-mode"),
                cat.Format(I18nKeys.ThemeDiagnosticsInvalidMode));
            var dict = new Dictionary<string, object?> { ["name"] = "Fjord", ["errors"] = 3 };
            Assert.Equal(
                cat.Format("settings", "themeBroken", dict),
                cat.Format(I18nKeys.SettingsThemeBroken, dict));
        }

        Assert.Throws<KeyNotFoundException>(() => MessageCatalog.EnUs.Get("missing.key"));
    }

    [Fact]
    public void TheEnglishNameOfAValueIsItsWordExceptForAFew()
    {
        var special = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sfx"] = "SFX", ["ui"] = "UI", ["ccd"] = "CCD", ["hdri"] = "HDRI", ["globalSdf"] = "Global SDF",
            ["pbrNeutral"] = "PBR Neutral", ["aces"] = "ACES", ["agx"] = "AgX", ["exp2"] = "Exponential Squared",
            ["pixelsPerUnit"] = "Pixels per Unit", ["fixedToWorld"] = "Fixed to World",
            ["icicle.forwardPlus"] = "3D · Forward+", ["icicle.deferred"] = "3D · Deferred", ["icicle.2d"] = "2D", ["icicle.ui"] = "Interface",
            ["icicle.render.none"] = "Off", ["icicle.render.tsr"] = "TSR", ["icicle.render.wgsl-fsr"] = "FSR", ["icicle.render.wgsl-fsr1"] = "FSR1",
            ["includesDirect"] = "Includes Direct Light",
        };
        var en = MessageCatalog.EnUs;
        Assert.All(en.KeyOrder("inspectorValues"), key =>
            Assert.Equal(special.GetValueOrDefault(key) ?? InspectorSchema.Humanize(key[(key.LastIndexOf('.') + 1)..]), en.Get("inspectorValues", key)));
    }

    [Fact]
    public void EveryChoiceOfAGraphHasAChineseName()
    {
        IEnumerable<string> words =
        [
            .. VfxAsset.ShapeKinds, .. VfxAsset.LocalForceKinds, .. VfxAsset.CollisionModes, .. VfxAsset.RenderModes, .. VfxAsset.BlendModes, .. VfxAsset.SortModes,
            .. VfxAsset.RibbonUvModes, .. Enum.GetValues<AnimationParameterType>().Select(static type => type.ToWireName()), .. Enum.GetNames<LogicOp>(), .. Enum.GetNames<LogicType>(),
        ];
        Assert.All(words, static word =>
        {
            _ = InspectorSchema.ValueLabel("icicle.none", word, MessageCatalog.ZhCn, out var named);
            Assert.True(named, word);
        });
    }

    /// <summary>What the engine declares, all of it.</summary>
    internal static AssembledApp AssembleEngine() => App.Assemble(
    [
        InspectionPlugin.Instance, .. RealAppRig.EngineModules, UiPlugin.Plugin, AudioPlugin.Instance,
        new PluginDefinition("test.backend", provides: PhysicsContracts.BackendContractId), PhysicsPlugin.Instance,
    ]);

    /// <summary>The words that a field can have, also each element of a list.</summary>
    private static IEnumerable<string> ValuesOf(FieldShape shape) => shape switch
    {
        EnumFieldShape choice => choice.Options,
        FlagsFieldShape flags => flags.Flags.Select(static flag => flag.Name),
        GroupFieldShape group => group.Fields.SelectMany(static field => ValuesOf(field.Shape)),
        _ => [],
    };

    [Fact]
    public void BuiltInInspectorComponentsAndFieldsLocalizeWithoutBannedTermsAndFallBackForCustom()
    {
        var en = MessageCatalog.EnUs;
        var zh = MessageCatalog.ZhCn;
        var xa = MessageCatalog.EnXa;

        foreach (var sec in new[] { "start", "projectSettings", "plugins", "pluginHints", "optionHints", "components", "inspectorFields", "inspectorValues", "animGraph" })
        {
            foreach (var key in en.KeyOrder(sec))
            {
                var enText = en.Get(sec, key);
                var banned = TermsAndCase.FindBannedTerms(enText);
                Assert.True(banned.IsEmpty, $"Banned term(s) [{string.Join(", ", banned)}] in {sec}.{key} = \"{enText}\"");
            }
        }

        // Verify all registered built-in visible components, state resources, and shading-model fields resolve as localized.
        var app = AssembleEngine();
        void AllValuesAreNamed(string owner, Inspector.SchemaField field)
        {
            foreach (var value in ValuesOf(field.Shape))
            {
                _ = InspectorSchema.ValueLabel(owner, value, zh, out var valueLoc);
                Assert.True(valueLoc, $"Missing value localization for {owner}.{field.Key}: {value}");
            }
        }
        var hidden = new HashSet<string>(StringComparer.Ordinal) { "icicle.SceneId", "icicle.ChildOf", "icicle.Visibility" };

        foreach (var entry in app.Registry.GetEntries(ComponentDefinition.Kind))
        {
            var def = entry.Value;
            if (def.IsObject) continue;
            // A condition of a State Tree also asks for what the engine writes and the Inspector leaves out.
            foreach (var field in InspectorSchema.FieldsOf(def.ToJsonSchema(app.Registry))) AllValuesAreNamed(def.Id, field);
            if (def.IsDerived || hidden.Contains(def.Id)) continue;
            var enTitle = InspectorSchema.ComponentTitle(def.Id, en, out var enLoc);
            var zhTitle = InspectorSchema.ComponentTitle(def.Id, zh, out var zhLoc);
            var xaTitle = InspectorSchema.ComponentTitle(def.Id, xa, out var xaLoc);
            Assert.True(enLoc && zhLoc && xaLoc, $"Missing component localization for {def.Id}");
            Assert.NotEmpty(enTitle);
            Assert.NotEmpty(zhTitle);
            Assert.StartsWith("［", xaTitle);

            foreach (var field in InspectorSchema.FieldsOf(def.ToJsonSchema(app.Registry)))
            {
                _ = InspectorSchema.FieldLabel(def.Id, field, zh, out var fLoc);
                Assert.True(fLoc, $"Missing field localization for {def.Id}.{field.Key}");
            }
        }

        foreach (var entry in app.Registry.GetEntries(ResourceDefinition.Kind))
        {
            var def = entry.Value;
            if (def.IsObject || !def.IsState) continue;
            _ = InspectorSchema.ComponentTitle(def.Id, zh, out var resLoc);
            Assert.True(resLoc, $"Missing resource localization for {def.Id}");
            foreach (var field in InspectorSchema.FieldsOf(def.Schema.ToJsonSchema(def.Id, app.Registry)))
            {
                _ = InspectorSchema.FieldLabel(def.Id, field, zh, out var fLoc);
                Assert.True(fLoc, $"Missing resource field localization for {def.Id}.{field.Key}");
                AllValuesAreNamed(def.Id, field);
            }
        }

        foreach (var model in BuiltInShadingModels.All)
        {
            var schema = MaterialCodec.JsonSchemaOf(model);
            var props = schema["properties"]!.AsObject();
            if (props["params"] is JsonObject paramsSchema)
            {
                foreach (var field in InspectorSchema.FieldsOf(paramsSchema))
                {
                    _ = InspectorSchema.FieldLabel(model.Id, field, zh, out var fLoc);
                    Assert.True(fLoc, $"Missing material param localization for {model.Id}.{field.Key}");
                    AllValuesAreNamed(model.Id, field);
                }
            }
            if (props["renderState"] is JsonObject rsSchema)
            {
                foreach (var field in InspectorSchema.FieldsOf(rsSchema))
                {
                    _ = InspectorSchema.FieldLabel(model.Id, field, zh, out var fLoc);
                    Assert.True(fLoc, $"Missing renderState localization for {model.Id}.{field.Key}");
                    AllValuesAreNamed(model.Id, field);
                }
            }
        }

        // Custom game components and fields fall back to humanized English with localized == false.
        Assert.Equal("Custom Comp", InspectorSchema.ComponentTitle("game.CustomComp", zh, out var customCompLoc));
        Assert.False(customCompLoc);
        var customField = new Inspector.SchemaField("myCustomProp", "My Custom Prop", null, new NumberFieldShape(Fields.NumberSpec.Default));
        Assert.Equal("My Custom Prop", InspectorSchema.FieldLabel("game.CustomComp", customField, zh, out var customFieldLoc));
        Assert.False(customFieldLoc);
    }
}
