using System;
using System.Collections.Generic;
using Icicle.Text;
using Icicle.UI;

internal sealed partial class Trail
{
    private static readonly UiColor Ink = new(.08, .14, .23, 1);
    private static readonly UiColor Cream = new(1, .98, .84, 1);
    private static readonly UiColor Gold = new(1, .8, .32, 1);

    private UiNode Build(IUiBuildContext context)
    {
        string T(string key) => _locale.Text(key);
        var nodes = new List<UiNode>();
        var w = Hud.Width;
        var h = Hud.Height;
        var small = w < 610 || h < 420;
        var bob = _pulse % 2 * 2;
        void Add(string key, double x, double y, double width, double height, UiColor? fill = null,
            UiImage? art = null, string? text = null, double size = 16, UiColor? color = null, string? action = null)
        {
            nodes.Add(new UiNode
            {
                Key = key, Image = art, Name = text ?? action,
                Role = action != null ? UiRole.Button : null,
                OnClick = action != null ? _ => Change(() => Act(action)) : null,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute, Left = DimensionValue.Px(x), Top = DimensionValue.Px(y),
                    Width = DimensionValue.Px(width), Height = DimensionValue.Px(height),
                    Background = fill, Color = color ?? Cream, Radius = action != null && text != null ? 5 : 0,
                },
                Variants = action == null || text == null ? null : new UiVariants
                {
                    Hover = new UiPaintStyle { Background = fill == Gold ? Cream : new UiColor(.16, .29, .38, 1) },
                    Press = new UiPaintStyle { Background = fill == Gold ? new UiColor(.95, .64, .24, 1) : Ink },
                },
                Text = text == null ? null : new UiText(text, new TextStyle(_locale.Font, size, height, 600), Align: TextAlign.Center),
            });
        }

        var mode = _now.Mode;
        var playing = mode == TrailMode.Playing;
        var night = mode == TrailMode.Complete || (mode != TrailMode.Menu && _now.Level == 2);
        Add("sky", 0, 0, w, h, art: night ? Art.Peaks : Art.Coast);
        if (playing)
        {
            double tile = Math.Max(1, Math.Floor(Math.Min((w - 18) / 9, (h - 84) / 5)));
            double left = (w - tile * 9) / 2;
            double top = (h - tile * 5 + 36) / 2;
            double width = Math.Max(288, tile * 9);
            ulong walls = Mask(Board.Walls), dark = Mask(Board.Lights) & ~Saved.Taken;
            double hudX = (w - width) / 2;
            double bar = top - 52;
            Add("header", hudX, bar, width, 38, Ink);
            Add("place", hudX + 4, bar, width * .45, 38, text: night ? T("summit") : T("cove"), size: small ? 14 : 18);
            Add("icon", hudX + width * .46, bar + 7, 26, 23, art: Art.Lamp);
            Add("count", hudX + width * .46 + 27, bar, 48, 38, text: _locale.Count("lit", Lit), color: Gold);
            Add("pause", hudX + width - 68, bar + 3, 64, 32, Gold, text: T("pause"), color: Ink, action: "pause", size: 14);
            Add("island", left - 3, top - 3, tile * 9 + 6, tile * 5 + 10, Ink);
            for (int row = 0; row < 5; row++)
            for (int col = 0; col < 9; col++)
            {
                var key = "tile-" + col + "-" + row;
                double x = left + col * tile, y = top + row * tile;
                ulong bit = Bit(col, row);
                bool wall = (walls & bit) != 0;
                bool checker = (col + row) % 2 == 1;
                var ground = night ? (checker ? new UiColor(.5, .68, .74, 1) : new UiColor(.56, .75, .79, 1))
                    : (checker ? new UiColor(.52, .75, .48, 1) : new UiColor(.59, .8, .49, 1));
                Add(key, x, y, tile, tile, wall ? new UiColor(.21, .42, .39, 1) : ground);
                if (wall) Add("pine-" + key, x + tile * .1, y - tile * .05, tile * .8, tile, art: Art.Pine);
                else if ((dark & bit) != 0)
                    Add("light-" + key, x + tile * .1, y + tile * .14 - bob, tile * .8, tile * .72, art: Art.Lamp);
                if (col == 8 && row == 2)
                    Add("beacon", x + tile * .06, y - tile * .1, tile * .88, tile * 1.06, art: Art.Beacon);
                if (col == _now.X && row == _now.Y)
                    Add("keeper", x + tile * .09, y - tile * .05 + bob, tile * .82, tile, art: Art.Keeper);
                if (!wall && Math.Abs(col - _now.X) + Math.Abs(row - _now.Y) == 1)
                    Add("step-" + key, x, y, tile, tile, action: col > _now.X ? "right" : col < _now.X ? "left" : row > _now.Y ? "down" : "up");
            }
        }
        else
        {
            var title = mode switch
            {
                TrailMode.Paused => T("paused"), TrailMode.Settings => T("controls"), TrailMode.Loading => T("loading"),
                TrailMode.Complete => T("complete"), TrailMode.Failed => T("failed"), _ => T("title"),
            };
            (string Text, string Action)[] options = mode switch
            {
                TrailMode.Paused => [(T("resume"), "accept"), (T("restart"), "retry"), (T("controls"), "options"), (T("menu"), "menu")],
                TrailMode.Settings => [(_now.Alternate ? "I J K L" : "W A S D", "accept"), (T("language"), "language"), (T("back"), "pause")],
                TrailMode.Loading => [(T("cancel"), "pause")],
                TrailMode.Failed => [(T("retry"), "retry"), (T("goBack"), "pause"), (T("menu"), "menu")],
                TrailMode.Complete => [(T("menu"), "accept")],
                _ when Saved.Level != 1 || Saved.Taken != 0 =>
                    [(T("continue"), "accept"), (T("newGame"), "new"), (T("controls"), "options")],
                _ => [(T("play"), "accept"), (T("controls"), "options")],
            };
            double center = w < 610 ? w * .5 : w * .35;
            double step = small ? 40 : 52;
            double top = (h - options.Length * step) / 2 - (small ? 31 : 45);
            double titleHeight = small ? 52 : 80;
            double titleSize = small ? 30 : title.Length > 13 ? 42 : 52;
            if (w >= 610)
            {
                Add("tower", .79 * w, h * .42, h * .18, h * .22, art: Art.Beacon);
                Add("keeper", .09 * w, h * .66 + bob, h * .106, h * .13, art: Art.Keeper);
            }
            Add("title-shadow", center - w * .5 + 2, top + 3, w, titleHeight, text: title, size: titleSize, color: Ink);
            Add("title", center - w * .5, top, w, titleHeight, text: title, size: titleSize);
            for (int i = 0; i < options.Length; i++)
            {
                var option = options[i];
                var y = top + titleHeight + 10 + i * step;
                Add("btn-" + option.Action, center - 102, y, 204, step - 7, i == 0 ? Gold : Ink,
                    text: option.Text, size: small ? 16 : 18, color: i == 0 ? Ink : Cream, action: option.Action);
            }
        }
        if (_warning != "" || !_writer.IsCompleted)
            Add("save", (w - 208) / 2, h - 27, 208, 25, Ink, text: _warning != "" ? T(_warning) : T("saving"), size: 14);
        return new UiNode { Key = "trail", Children = nodes };
    }
}
