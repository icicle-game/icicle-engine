using System;
using Icicle.Core;
using Icicle.UI;

internal static class Art
{
    public static readonly UiImage Coast = Landscape(false);
    public static readonly UiImage Peaks = Landscape(true);
    public static readonly UiImage Keeper = Sprite("keeper",
        "      ####      ",
        "     #yyyy#     ",
        "    #ywwyyy#    ",
        "   #ywwyyyyy#   ",
        "  #yyyyyyyyyy#  ",
        " #yooooooooyyy# ",
        " #oo########oo# ",
        "  ##p#pp#pp#y#  ",
        "   #ppppprp#o#  ",
        "   ##ppppp##o#  ",
        "  #rrrrrrrrr#   ",
        " #rr##yyyyy##   ",
        " #r#yy#yyy#yy#  ",
        "  #oyy#ooo#yo#  ",
        "  #p#yywwyy#p#  ",
        "   ##yyyyyy##   ",
        "   #oooooooo#   ",
        "   ##bb##bb##   ",
        "   #### ####    ");
    public static readonly UiImage Lamp = Sprite("lantern",
        "      yyy      ",
        "     y   y     ",
        "     y   y     ",
        "    o#####o    ",
        "   oywwwwwyo   ",
        "   rywyoywyr   ",
        "  rywywwwywyr  ",
        "  rywwwwwwwyr  ",
        "   rywwwwwyr   ",
        "    ryyyyyr    ",
        "     o###o     ",
        "       y       ",
        "      o o      ");
    public static readonly UiImage Pine = Sprite("pine",
        "       #       ",
        "      #g#      ",
        "      #gg#     ",
        "     #ggt#     ",
        "    #ggttt#    ",
        "   #tgtddtt#   ",
        "    ##tdd##    ",
        "    #ggttt#    ",
        "   #ggttttd#   ",
        "  #ggttttddd#  ",
        " #ttttddddddd# ",
        "  ###tddd###   ",
        "   #ggtttd#    ",
        "  #gttttddd#   ",
        " #gtttdddddd#  ",
        "#ttdddddddddd# ",
        " ####oo####### ",
        "     #oo#      ",
        "     ####      ");
    public static readonly UiImage Beacon = Sprite("beacon",
        "       y       ",
        "       #       ",
        "     ##r##     ",
        "   ##rrrrr##   ",
        "  #rrrrrrrrr#  ",
        "   ##yyyyy##   ",
        "   #ywwwwwy#   ",
        "   #ywwwwwy#   ",
        "  ###########  ",
        "    #wwwpp#    ",
        "    #rrroo#    ",
        "   #rrrrooo#   ",
        "   #wwwwppp#   ",
        "   #wwwwwpp#   ",
        "  #rrr###ooo#  ",
        "  #www###ppp#  ",
        "  #www###ppp#  ",
        " ############# ");

    private static UiImage Sprite(string key, params string[] rows)
    {
        var pixels = new Pixels(rows[0].Length, rows.Length);
        for (int y = 0; y < rows.Length; y++)
        for (int x = 0; x < rows[y].Length; x++)
        {
            if (rows[y][x] == ' ') continue;
            pixels.Rect(x, y, 1, 1, rows[y][x] switch
            {
                'w' => 0xfffee3, 'y' => 0xffd154, 'o' => 0xe28336, 'r' => 0xef5244,
                'b' => 0x3b5376, 'p' => 0xffc9a0, 'g' => 0xa8d773, 't' => 0x3d9f76,
                'd' => 0x24616a, _ => 0x17273d,
            });
        }
        return pixels.Image(key);
    }

    private sealed class Pixels(int width, int height)
    {
        private readonly byte[] _pixels = new byte[width * height * 4];

        public void Rect(int x, int y, int w, int h, int rgb)
        {
            for (int j = Math.Max(0, y); j < Math.Min(height, y + h); j++)
            for (int i = Math.Max(0, x); i < Math.Min(width, x + w); i++)
            {
                int offset = (j * width + i) * 4;
                _pixels[offset] = (byte)(rgb >> 16);
                _pixels[offset + 1] = (byte)(rgb >> 8);
                _pixels[offset + 2] = (byte)rgb;
                _pixels[offset + 3] = 255;
            }
        }

        public UiImage Image(string key, bool cover = false) =>
            new(UiImageSource.FromPixels(new RgbaImage(width, height, _pixels), "trail-" + key),
                cover ? UiImageFit.Cover : UiImageFit.Fill, UiImageSampling.Nearest, Opaque: cover);
    }

    private static UiImage Landscape(bool night)
    {
        var p = new Pixels(320, 180);
        var rng = new Random(17);
        int[] sky = night ? [0x152840, 0x233959, 0x315078, 0x4e6e9b, 0x7a8ead, 0xc9baba]
                          : [0x2d5976, 0x417794, 0x64a1b5, 0xffb08d, 0xffcf8a, 0xffebad];
        for (int i = 0; i < sky.Length; i++) p.Rect(0, i * 19, 320, 19, sky[i]);
        for (int i = 0; i < 60; i++)
        {
            int x = rng.Next(320), y = rng.Next(3, 57);
            p.Rect(x, y, 1, 1, i % 3 == 0 ? 0xffebad : 0xb8dae0);
        }
        for (int y = -25; y <= 25; y++)
        {
            int w = (int)Math.Sqrt(625 - y * y);
            p.Rect(235 - w, 66 + y, 2 * w + 1, 1, night ? 0xe3f2ec : 0xfff5bc);
        }
        for (int i = 0; i < 14; i++)
        {
            int x = rng.Next(320), y = rng.Next(48, 88);
            p.Rect(x - 15, y, rng.Next(25, 58), 2, night ? 0x577295 : 0xffcc9b);
            p.Rect(x, y - 3, rng.Next(8, 26), 3, night ? 0x577295 : 0xffcc9b);
        }
        for (int layer = 0; layer < 3; layer++)
        {
            int shade = layer switch { 0 => 0x776887, 1 => 0x435976, _ => 0x27445d };
            for (int x = 0; x < 320; x++)
            {
                int ridge = (int)(Math.Sin(x * .05 + layer * 4) * 11 + Math.Sin(x * .13 + layer) * 4);
                int top = 83 + ridge + layer * 11 + rng.Next(3);
                p.Rect(x, top, 1, 120 - top, shade);
            }
        }
        p.Rect(0, 113, 320, 67, night ? 0x264663 : 0x316e84);
        for (int i = 0; i < 440; i++)
        {
            int x = rng.Next(320), y = rng.Next(113, 180);
            var shine = Math.Abs(x - 235) < rng.Next(6, y - 94);
            p.Rect(x, y, rng.Next(2, 15), 1, shine ? (night ? 0x87b9cd : 0xffc27c) :
                (i % 2 == 0 ? 0x375872 : 0x4f8da0));
        }
        for (int x = 0; x < 320; x++)
        {
            int cliff = 170 - (int)(55 * Math.Exp(-Math.Pow((x - 269) / 35.0, 2))) + rng.Next(4);
            if (x < 104) cliff = 126 + x / 2 + rng.Next(6);
            else if (x < 184) continue;
            p.Rect(x, cliff, 1, 180 - cliff, 0x192c43);
            p.Rect(x, cliff - 3, 1, 4, 0x265064);
        }
        for (int i = 0; i < 24; i++)
        {
            int x = i < 12 ? rng.Next(63) : rng.Next(291, 320);
            int ground = i < 12 ? 133 + x / 2 : x / 2;
            int h = rng.Next(12, 65);
            for (int y = 0; y < h; y++)
            {
                int w = (int)((y + 3) * .16) + y % 8 / 3;
                p.Rect(x - w, ground - h + y, w * 2 + 1, 1, 0x17273d);
            }
        }
        return p.Image(night ? "night" : "coast", cover: true);
    }
}
