using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor;

/// <summary>What <see cref="PublishWindow"/> uses of the editor.</summary>
/// <param name="PickFolder">Asks for a folder, from the one given on; null when none is picked.</param>
/// <param name="Shown">How a path reads on the screen.</param>
internal sealed record PublishWindowOptions(
    Func<CommandContext, string, Task<string?>> PickFolder,
    Func<string, string> Shown,
    Func<DateTimeOffset> Now,
    Action Rebuild);

/// <summary>Asks how to publish the open Project, and then shows how far that is. Closing it leaves the publish going.</summary>
internal sealed class PublishWindow(PublishWindowOptions options)
{
    private const double Width = 560.0;
    private const double Margin = 16.0;
    private const double NameWidth = 220.0;

    private sealed record Running(string Name, DateTimeOffset Started, PublishProgress At);

    private (TaskCompletionSource<JsonObject?> Answer, CommandContext Context)? _asked;
    private string? _project;
    private PublishProjectRequest? _choices;
    private Running? _running;
    private bool _watched;

    public bool IsOpen => _asked is not null || (_running is not null && _watched);

    /// <summary>How far the publish is that is going on, or null without one.</summary>
    public PublishProgress? Progress => _running?.At;

    /// <summary>Opens with what was chosen for this Project before, and gives the arguments of <c>project.publish</c>, or null when the user turns back.</summary>
    public Task<JsonObject?> AskAsync(CommandContext context, string project, string name)
    {
        Answer(publish: false);
        if (_project != project) (_project, _choices) = (project, new() { Profile = PublishProfile.Split, Name = name, OutDir = $"{project}/release" });
        var answer = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked = (answer, context);
        options.Rebuild();
        context.Prompted();
        return answer.Task;
    }

    /// <summary>Starts to tell how far a publish is. The window stays as it is: open after its own question, closed for who asked elsewhere.</summary>
    public void Begin(string name)
    {
        _running = new Running(name, options.Now(), default);
        options.Rebuild();
    }

    public void Report(PublishProgress progress)
    {
        if (_running is null) return;
        _running = _running with { At = progress };
        options.Rebuild();
    }

    public void End()
    {
        (_running, _watched) = (null, false);
        options.Rebuild();
    }

    /// <summary>Shows how far the publish is that is going on.</summary>
    public void Watch()
    {
        _watched = true;
        options.Rebuild();
    }

    /// <summary>Closes the window. A question is answered with no; a publish goes on.</summary>
    public void Close()
    {
        _watched = false;
        Answer(publish: false);
        options.Rebuild();
    }

    private void Answer(bool publish)
    {
        if (_asked is not { } asked || (publish && Problem() is not null)) return;
        _asked = null;
        if (!publish)
        {
            asked.Answer.TrySetResult(null);
            return;
        }
        var chosen = _choices!;
        // The same window goes on with the publish.
        _watched = true;
        Begin(chosen.Name!);
        // What the other platform was given stays chosen, and is not asked for.
        asked.Answer.TrySetResult(PublishProjectRequest.Settings.ArgsOf(chosen.Target == PublishTarget.Web
            ? chosen with { Profile = PublishProfile.Aot, CrashRecordings = true }
            : chosen with { WasmThreads = false }));
    }

    private Func<MessageCatalog, string>? Problem() =>
        ContentPackPatch.IsSafeBundleName(_choices!.Name) ? null : static m => m.Get(I18nKeys.CommandsProjectNameInvalid);

    private void Choose(PublishProjectRequest choices)
    {
        _choices = choices;
        options.Rebuild();
    }

    private async Task PickFolderAsync(CommandContext context)
    {
        if (await options.PickFolder(context, _choices!.OutDir!) is { } folder) Choose(_choices with { OutDir = folder });
    }

    /// <summary>The window, or null while it is closed.</summary>
    public UiNode? Node(BuildContext ctx, double windowWidth)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!IsOpen) return null;
        var (t, msg) = (ctx.Tokens, ctx.Messages);
        var asked = _asked;
        var title = asked is null ? msg.Format(I18nKeys.PublishPublishing, ("name", _running!.Name)) : msg.Get(I18nKeys.PublishTitle);
        UiNode[] footer = asked is null
            ? [EditorControls.Button(t, new ButtonSpec("background", msg.Get(I18nKeys.PublishInBackground), _ => Close()))]
            :
            [
                EditorControls.Button(t, new ButtonSpec("cancel", msg.Get(I18nKeys.CommonCancel), _ => Close())),
                EditorControls.Button(t, new ButtonSpec(
                    "publish",
                    msg.Get(I18nKeys.PublishPublish),
                    _ => Answer(publish: true),
                    Variant: ButtonVariant.Primary,
                    Tooltip: Problem() is { } problem ? new UiTooltip(msg.Get(I18nKeys.PublishPublish), Reason: problem(msg)) : null)) with { AutoFocus = true },
            ];
        return Overlays.Modal(t, new ModalSpec(
            Key: "publish-window",
            Title: title,
            Dismissable: asked is null,
            OnCancel: Close,
            Children:
            [
                new UiNode
                {
                    Key = "frame",
                    Style = new UiStyle { Width = Math.Max(0.0, Math.Min(Width, windowWidth - 2.0 * Margin)), FlexDirection = FlexDirection.Column, Gap = t.Space[4], Padding = t.Space[5] },
                    Children =
                    [
                        Line("title", t.Type.Title, title, t.Color.Text.Primary),
                        asked is { } open ? Questions(ctx, open.Context) : Steps(ctx, _running!),
                        new UiNode
                        {
                            Key = "footer",
                            Style = new UiStyle { FlexDirection = FlexDirection.Row, JustifyContent = JustifyContent.End, Gap = t.Space[2] },
                            Children = footer,
                        },
                    ],
                },
            ]));
    }

    private static string Elapsed(TimeSpan time) => $"{(int)time.TotalMinutes}:{time.Seconds:00}";

    private static UiNode Line(string key, TypeToken type, string text, UiColor color, bool grows = false) => new()
    {
        Key = key,
        Text = new UiText(text, EditorControls.TextStyleOf(type, ["tnum"]), MaxLines: 1),
        Style = new UiStyle { Color = color, MinWidth = 0.0, FlexGrow = grows ? 1.0 : null },
    };

    private UiNode Questions(BuildContext ctx, CommandContext asking)
    {
        var (t, msg) = (ctx.Tokens, ctx.Messages);
        var chosen = _choices!;
        var (web, split) = (chosen.Target == PublishTarget.Web, chosen.Profile == PublishProfile.Split);

        UiNode Pick(string key, string title, string hint, string value, Action<string> change, params SegmentedOption[] picks) =>
            EditorControls.CardRow(t, new CardRowSpec(key, title, hint), EditorControls.Segmented(t, new SegmentedSpec("pick", title, value, picks, change)));

        UiNode Turn(string key, string title, string hint, bool on, Action<bool> change) =>
            EditorControls.CardRow(t, new CardRowSpec(key, title, hint), EditorControls.Switch(t, new ToggleSpec("switch", title, on, change)));

        return new UiNode
        {
            Key = "questions",
            Style = new UiStyle { FlexDirection = FlexDirection.Column, Gap = t.Space[3] },
            Children =
            [
                EditorControls.Card(t, "what",
                [
                    Pick("target", msg.Get(I18nKeys.PublishPlatform), msg.Get(web ? I18nKeys.PublishWebHint : I18nKeys.PublishDesktopHint), web ? "web" : "desktop",
                        value => Choose(_choices! with { Target = value == "web" ? PublishTarget.Web : PublishTarget.Desktop }),
                        new("desktop", msg.Get(I18nKeys.PublishDesktop)), new("web", msg.Get(I18nKeys.PublishWeb))),
                    web
                        ? Turn("threads", msg.Get(I18nKeys.PublishThreads), msg.Get(I18nKeys.PublishThreadsHint), chosen.WasmThreads, on => Choose(_choices! with { WasmThreads = on }))
                        : Pick("profile", msg.Get(I18nKeys.PublishPackaging), msg.Get(split ? I18nKeys.PublishSplitHint : I18nKeys.PublishAotHint), split ? "split" : "aot",
                            value => Choose(_choices! with { Profile = value == "split" ? PublishProfile.Split : PublishProfile.Aot }),
                            new("split", msg.Get(I18nKeys.PublishSplit)), new("aot", msg.Get(I18nKeys.PublishAot))),
                    EditorControls.CardRow(t, new CardRowSpec("name", msg.Get(I18nKeys.PublishName)), NameField(t, msg, chosen)),
                    EditorControls.CardRow(
                        t,
                        new CardRowSpec("folder", msg.Get(I18nKeys.PublishFolder), options.Shown(chosen.OutDir!), HintVerbatim: true, Tooltip: new UiTooltip(chosen.OutDir!)),
                        EditorControls.Button(t, new ButtonSpec("choose", msg.Get(I18nKeys.PublishChoose), _ => EditorAsync.Track(PickFolderAsync(asking), "publish.pick_folder")))),
                ]),
                EditorControls.Card(t, "extras",
                [
                    Turn("splash", msg.Get(I18nKeys.PublishSplash), msg.Get(I18nKeys.PublishSplashHint), chosen.Splash, on => Choose(_choices! with { Splash = on })),
                    Turn("console", msg.Get(I18nKeys.PublishDevConsole), msg.Get(I18nKeys.PublishDevConsoleHint), chosen.DevConsole, on => Choose(_choices! with { DevConsole = on })),
                    .. web
                        ? (UiNode[])[]
                        : [Turn("recordings", msg.Get(I18nKeys.PublishCrashRecordings), msg.Get(I18nKeys.PublishCrashRecordingsHint), chosen.CrashRecordings, on => Choose(_choices! with { CrashRecordings = on }))],
                ]),
            ],
        };
    }

    private UiNode NameField(DesignTokens t, MessageCatalog msg, PublishProjectRequest chosen) => new()
    {
        Key = "field",
        Role = UiRole.Textbox,
        Name = msg.Get(I18nKeys.PublishName),
        TextInput = new UiTextInput
        {
            Value = chosen.Name!,
            Style = EditorControls.TextStyleOf(t.Type.Body),
            SelectionColor = t.Color.Selection.Focused,
            OnChange = text => Choose(_choices! with { Name = text }),
            OnSubmit = _ => Answer(publish: true),
        },
        Style = new UiStyle
        {
            Width = NameWidth,
            Height = t.Size.Control,
            FlexShrink = 0.0,
            Padding = Edges.Symmetric(0.0, t.Space[2]),
            AlignItems = AlignItems.Center,
            Radius = t.Radius.Sm,
            Color = t.Color.Text.Primary,
            Background = t.Color.Surface.Input,
            Border = new UiBorder(t.Stroke.Hairline, Problem() is null ? t.Color.Border.Default : t.Color.Status.Danger),
        },
        Variants = new UiVariants { FocusVisible = EditorControls.FocusRing(t) },
    };

    private UiNode Steps(BuildContext ctx, Running running)
    {
        var (t, msg) = (ctx.Tokens, ctx.Messages);
        var at = running.At;

        UiNode Step(PublishStep step, string name)
        {
            var (done, now) = (step < at.Step, step == at.Step);
            UiNode mark = done
                ? EditorControls.IconNode("mark", IconName.Check, t.Size.IconSm, new UiStyle { Color = t.Color.Accent.Base })
                : new UiNode
                {
                    Key = "mark",
                    Style = new UiStyle { Width = 6.0, Height = 6.0, Radius = 3.0, Background = now ? t.Color.Accent.Base : null, Border = now ? null : new UiBorder(t.Stroke.Hairline, t.Color.Text.Tertiary) },
                };
            return new UiNode
            {
                Key = step.ToString(),
                Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = t.Space[2], Height = 24.0 },
                Children =
                [
                    new UiNode { Key = "lead", Style = new UiStyle { Width = 16.0, Height = 16.0, FlexShrink = 0.0, FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, JustifyContent = JustifyContent.Center }, Children = [mark] },
                    Line("name", now ? t.Type.BodyStrong : t.Type.Body, name, now ? t.Color.Text.Primary : done ? t.Color.Text.Secondary : t.Color.Text.Tertiary, grows: true),
                    .. now && at.Total > 0
                        ? (UiNode[])[Line("parts", t.Type.Caption, $"{ctx.Formatters.Integer(at.Done)} / {ctx.Formatters.Integer(at.Total)}", t.Color.Text.Secondary)]
                        : [],
                ],
            };
        }

        return new UiNode
        {
            Key = "steps",
            Style = new UiStyle { FlexDirection = FlexDirection.Column, Gap = t.Space[4] },
            Children =
            [
                new UiNode
                {
                    Key = "whole",
                    Style = new UiStyle { FlexDirection = FlexDirection.Column, Gap = t.Space[2] },
                    Children =
                    [
                        EditorControls.ProgressBar(t, "bar", ctx.Formatters.Percent(at.Share), at.Share, glides: true),
                        new UiNode
                        {
                            Key = "numbers",
                            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center },
                            Children =
                            [
                                Line("share", t.Type.Caption, ctx.Formatters.Percent(at.Share), t.Color.Text.Secondary, grows: true),
                                Line("time", t.Type.Caption, Elapsed(options.Now() - running.Started), t.Color.Text.Secondary),
                            ],
                        },
                    ],
                },
                new UiNode
                {
                    Key = "list",
                    Style = new UiStyle { FlexDirection = FlexDirection.Column },
                    Children =
                    [
                        Step(PublishStep.Check, msg.Get(I18nKeys.PublishStepCheck)),
                        Step(PublishStep.Content, msg.Get(I18nKeys.PublishStepContent)),
                        Step(PublishStep.Code, msg.Get(I18nKeys.PublishStepCode)),
                        Step(PublishStep.Native, msg.Get(I18nKeys.PublishStepNative)),
                        Step(PublishStep.Bundle, msg.Get(I18nKeys.PublishStepBundle)),
                    ],
                },
            ],
        };
    }
}
