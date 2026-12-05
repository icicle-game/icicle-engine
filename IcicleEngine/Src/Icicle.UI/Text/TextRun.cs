using Icicle.Text;

namespace Icicle.UI;

/// <summary>Emits glyph instances for a <see cref="TextLayout"/> with 4-bin horizontal subpixel selection and whole-pixel baselines.</summary>
public static class TextRun
{
    public static void PaintTextLayout(
        UiInstanceList list,
        GlyphAtlas atlas,
        TextLayout layout,
        double scale,
        double x,
        double y,
        UiColor color,
        int clip)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(atlas);
        ArgumentNullException.ThrowIfNull(layout);
        var glyphs = layout.Glyphs;
        for (var i = 0; i < glyphs.Count; i++)
        {
            var g = glyphs[i];
            var at = (x + g.X) * scale;
            var whole = Math.Floor(at);
            var bin = (int)UiPaint.JsRound((at - whole) * 4.0);
            if (bin == 4)
            {
                whole += 1.0;
                bin = 0;
            }
            var entry = atlas.Glyph(g.Instance, g.Glyph, (int)UiPaint.JsRound(g.Size * scale * 64.0), bin);
            if (entry is not { Width: > 0 } e)
            {
                continue;
            }
            list.Glyph(
                new DeviceRect(whole + e.Left, UiPaint.JsRound((y + g.Y) * scale) - e.Top, e.Width, e.Height),
                new Sides(e.X, e.Y, e.X + e.Width, e.Y + e.Height),
                color,
                clip,
                e.Page);
        }
    }
}
