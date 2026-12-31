using System.Collections.Generic;
using System.Threading.Tasks;
using Icicle.Core;
using Icicle.Net;
using Icicle.Text;
using Icicle.UI;

/// <summary>
/// The start screen and what is written over the picture. All of it belongs to this machine only: it reads the World, and changes it
/// by nothing but the <see cref="Pad"/>.
/// </summary>
public sealed class Menu : IResource<Menu>
{
    public static ResourceDefinition<Menu> Definition { get; } = ResourceDefinition.DefineObject<Menu>("lake.Menu", state: false);

    private static readonly UiColor Cream = new(0.96, 0.94, 0.88, 1);
    private static readonly UiColor Quiet = new(0.96, 0.94, 0.88, 0.62);
    private static readonly UiColor Amber = new(1, 0.74, 0.38, 1);
    private static readonly UiColor Rose = new(1, 0.62, 0.55, 1);
    private static readonly UiColor Night = new(0.02, 0.045, 0.1, 0.72);
    private static readonly UiColor Line = new(0.75, 0.85, 1, 0.16);

    private readonly HostStorage _kept;
    private string _word;
    private string _address;
    private bool _go;
    private bool _wereTwo;
    private string? _problem;
    private float _saidAt = float.NegativeInfinity;

    private Menu(HostStorage kept, string word, string address) => (_kept, _word, _address) = (kept, word, address);

    /// <summary>With what was typed last: the game begins anew, and this too, whenever one comes into a room or leaves it.</summary>
    public static async ValueTask<Menu> LoadAsync(World world)
    {
        var kept = world.GetObjectResource(CoreResources.Storage) ?? new MemoryStorage();
        return new Menu(kept, await kept.GetAsync("lake.word") ?? "", await kept.GetAsync("lake.relay") ?? "ws://127.0.0.1:7777");
    }

    /// <summary>Whether the start screen is shown: until the game has begun, with others or alone.</summary>
    public bool IsOpen { get; private set; } = true;

    /// <summary>Whether a button has been pressed since this was asked last.</summary>
    public bool TakeGo()
    {
        var go = _go;
        _go = false;
        return go;
    }

    public static readonly SystemDefinition ShowSystem = SystemDefinition.Define(
        "lake.menu",
        // Here it also runs while the game stands still because the connection is gone.
        on: CoreSchedules.Extract,
        edit: EditPolicy.Skip,
        run: static (Menu menu, NetSession session, LocalPlayer me, InputStateStore input, TimeData time, Round round, Players<Pad> players, UiRuntime ui) =>
        {
            if (input.JustPressed("leave") && !(menu.IsOpen && session.State == NetState.Alone)) session.Leave();
            ui.SetWindowUi("main", menu.Build(session, me.Number, time.Elapsed, round, players.Here.Count));
        });

    private UiNode Build(NetSession session, uint me, float now, Round round, int here)
    {
        IsOpen = round.Phase == Phase.Open && session.State is NetState.Alone or NetState.Connecting;
        if ((_wereTwo && here < 2) || _problem != session.ProblemText) _saidAt = now;
        (_wereTwo, _problem) = (here >= 2, session.ProblemText);
        List<UiNode> shown = [];
        if (IsOpen) shown.Add(Start(session));
        else if (me > 2) shown.Add(Middle("third", "Two hold the string", "This game is for two players, and both are here."));
        else if (session.State == NetState.Returning) shown.Add(Middle("returning", "One moment …", "The connection is gone. It is made again for half a minute, and then you go on with the lantern."));
        else
        {
            if (round.Phase == Phase.Open) shown.Add(Middle("wait", $"Room {session.Room}", "Tell somebody the word. They join with it, and off you go.", Button("begin", "Begin with the lantern", Go), Button("leave", "Leave", session.Leave)));
            if (round.Phase == Phase.Ready) shown.Add(Middle("ready", $"{System.Math.Ceiling(round.Left)}", "Sweep up the sparks. Frost puts the string out.\nSkate: W A S D or the left stick\nDraw the string in: Space or A"));
            if (round.Phase == Phase.Playing) shown.AddRange([Score(round), Corner(session, me, here)]);
            if (round.Phase == Phase.Done)
                shown.Add(Middle("done", round.Lit == Game.Lights ? "Every light is on!" : $"{round.Caught} of {Game.Lights} lights", round.Lit == Game.Lights ? "The whole lake can see the tree." : "The night is long. Once more?", Button("again", "Once more", Go), Button("leave", "Leave", session.Leave)));
            if (now - _saidAt < 6 && !_wereTwo) shown.Add(Note(session.ProblemText ?? "The other one has left. The lantern holds the string now."));
        }
        return new UiNode { Key = "lake", Style = new UiStyle { Position = PositionMode.Absolute, Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100), Color = Cream }, Children = shown };
    }

    private void Go() => _go = true;

    private UiNode Start(NetSession session)
    {
        List<UiNode> rows =
        [
            Text("title", "Lake Lights", 46, Cream, 700),
            Text("about", "Two skaters, one string of lights, and a dark tree by the lake.", 16, Quiet),
        ];
        if (session.State == NetState.Connecting)
        {
            rows.Add(Text("asking", $"Looking for the room {session.Room} …", 16, Cream));
            rows.Add(Button("cancel", "Cancel", session.Leave));
        }
        else
        {
            #region start screen
            rows.Add(Button("alone", "Play alone", Go, isFirst: true));
            rows.Add(Text("friend", "Or with a friend. Agree on a word:", 15, Quiet, top: 14));
            rows.Add(Field("word", _word, "such as pinecone", text => _word = text));
            rows.Add(Row(
                Button("create", "Create it", () => session.Create(_address, _word, players: 2)),
                Button("join", "Join it", () => session.Join(_address, _word))));
            rows.Add(Field("relay", _address, "ws://…", text => _address = text, isSmall: true));
            if (session.ProblemText is { } problem) rows.Add(Text("problem", problem, 14, Rose));
            #endregion
        }
        return new UiNode
        {
            Key = "start",
            Style = new UiStyle
            {
                Position = PositionMode.Absolute, Left = DimensionValue.Px(44), Top = DimensionValue.Px(44), Width = DimensionValue.Px(330), Padding = Edges.All(28),
                // In a low window it scrolls.
                MaxWidth = DimensionValue.Percent(82), MaxHeight = DimensionValue.Percent(85), Overflow = OverflowMode.Scroll,
                FlexDirection = FlexDirection.Column, Gap = 11, Background = Night, Border = new UiBorder(1, Line), Radius = 16,
            },
            Children = rows,
        };
    }

    private static UiNode Middle(string key, string title, string text, params UiNode[] buttons) => new()
    {
        Key = key,
        Style = new UiStyle { Position = PositionMode.Absolute, Left = DimensionValue.Px(16), Right = DimensionValue.Px(16), Bottom = DimensionValue.Px(30), FlexDirection = FlexDirection.Row, JustifyContent = JustifyContent.Center },
        Children =
        [
            new UiNode
            {
                Key = "card",
                Style = new UiStyle
                {
                    Width = DimensionValue.Px(440), MaxWidth = DimensionValue.Percent(100), Padding = Edges.All(18),
                    FlexDirection = FlexDirection.Column, AlignItems = AlignItems.Center, Gap = 8, Background = Night, Border = new UiBorder(1, Line), Radius = 16,
                },
                Children =
                [
                    Text("title", title, 34, Amber, 700), Text("text", text, 15, Cream, align: TextAlign.Center),
                    .. buttons.Length == 0 ? [] : new[] { Row(buttons) },
                ],
            },
        ],
    };

    private static UiNode Row(params UiNode[] buttons) => new()
    {
        Key = "row", Style = new UiStyle { Width = DimensionValue.Percent(100), FlexDirection = FlexDirection.Row, Gap = 10 }, Children = buttons,
    };

    private static UiNode Score(Round round) => new()
    {
        Key = "score",
        Style = new UiStyle
        {
            Position = PositionMode.Absolute, Left = DimensionValue.Px(24), Top = DimensionValue.Px(20), Width = DimensionValue.Px(190), Padding = new Edges(12, 16, 14, 16),
            FlexDirection = FlexDirection.Column, Gap = 6, Background = Night, Border = new UiBorder(1, Line), Radius = 14,
        },
        Children =
        [
            new UiNode
            {
                Key = "numbers",
                Style = new UiStyle { FlexDirection = FlexDirection.Row, JustifyContent = JustifyContent.SpaceBetween, AlignItems = AlignItems.Center },
                Children = [Text("lights", $"{round.Caught} / {Game.Lights}", 24, Amber, 700), Text("time", $"{(int)round.Left / 60}:{(int)round.Left % 60:00}", 18, round.Left < 10 ? Rose : Cream, 600)],
            },
            new UiNode
            {
                Key = "bar",
                Style = new UiStyle { Height = DimensionValue.Px(5), Background = Line, Radius = 2.5 },
                Children = [new UiNode { Key = "full", Style = new UiStyle { Width = DimensionValue.Percent(100.0 * round.Caught / Game.Lights), Height = DimensionValue.Px(5), Background = Amber, Radius = 2.5 } }],
            },
        ],
    };

    /// <summary>Who one is, and with whom.</summary>
    private static UiNode Corner(NetSession session, uint me, int here) => new()
    {
        Key = "corner",
        Style = new UiStyle { Position = PositionMode.Absolute, Left = DimensionValue.Px(24), Bottom = DimensionValue.Px(20), Padding = new Edges(8, 14, 8, 14), FlexDirection = FlexDirection.Column, Gap = 1, Background = Night, Radius = 12 },
        Children =
        [
            Text("who", $"You wear {(me == 2 ? "blue" : "red")}{(here >= 2 ? "" : ", and the lantern holds the other end")}", 14, Cream, 600),
            Text("room", session.State switch { NetState.Alone => "Esc leaves", _ => $"Room {session.Room}, Esc leaves" }, 13, Quiet),
        ],
    };

    private static UiNode Note(string text) => new()
    {
        Key = "note",
        Style = new UiStyle
        {
            Position = PositionMode.Absolute, Left = DimensionValue.Px(24), Top = DimensionValue.Px(106), MaxWidth = DimensionValue.Px(300), Padding = new Edges(10, 16, 10, 16),
            Background = Night, Border = new UiBorder(1, Line), Radius = 12,
        },
        Children = [Text("text", text, 14, Cream)],
    };

    private static UiNode Text(string key, string text, double size, UiColor color, double weight = 400, double top = 0, TextAlign align = TextAlign.Start) => new()
    {
        Key = key,
        Style = new UiStyle { Color = color, Margin = new Edges(top, 0, 0, 0) },
        Text = new UiText(text, new TextStyle("ui", size, size * 1.35, weight), Align: align, Wrap: TextWrap.Word),
    };

    private static UiNode Button(string key, string text, System.Action onClick, bool isFirst = false) => new()
    {
        Key = key, Role = UiRole.Button, OnClick = _ => onClick(), AutoFocus = isFirst,
        Style = new UiStyle
        {
            Height = DimensionValue.Px(38), Padding = new Edges(0, 18, 0, 18), AlignItems = AlignItems.Center, JustifyContent = JustifyContent.Center, FlexGrow = 1,
            Background = isFirst ? Amber : new UiColor(0.75, 0.85, 1, 0.12), Color = isFirst ? new UiColor(0.12, 0.07, 0.02, 1) : Cream, Radius = 9,
        },
        Variants = new UiVariants { Hover = new UiPaintStyle { Background = isFirst ? new UiColor(1, 0.82, 0.52, 1) : new UiColor(0.75, 0.85, 1, 0.24) } },
        Children = [new UiNode { Key = "text", Text = new UiText(text, new TextStyle("ui", 15, 20, 600)) }],
    };

    private UiNode Field(string key, string value, string hint, System.Action<string> onChange, bool isSmall = false) => new()
    {
        Key = key, Role = UiRole.Textbox,
        Style = new UiStyle
        {
            Height = DimensionValue.Px(isSmall ? 28 : 38), Padding = new Edges(0, 12, 0, 12), AlignItems = AlignItems.Center,
            Background = new UiColor(0, 0, 0, isSmall ? 0.18 : 0.35), Border = new UiBorder(1, Line), Radius = 9, Color = isSmall ? Quiet : Cream,
        },
        TextInput = new UiTextInput { Value = value, Placeholder = hint, OnChange = text => { onChange(text); _kept.Write($"lake.{key}", text); }, Style = new TextStyle("ui", isSmall ? 12 : 16, isSmall ? 16 : 22) },
    };
}
