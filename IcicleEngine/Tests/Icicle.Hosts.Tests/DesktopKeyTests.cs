using System.Text;
using Icicle.Core;
using Icicle.Host.Desktop;

namespace Icicle.Hosts.Tests;

/// <summary>Every key GLFW can report has the name a browser gives it.</summary>
public sealed class DesktopKeyTests
{
    // glfw3.h names each key by its place on a US keyboard; the W3C UI Events code of the key in that place.
    private static readonly Dictionary<int, string> CodeByGlfwKey = Pairs(
        "32 Space 39 Quote 44 Comma 45 Minus 46 Period 47 Slash 59 Semicolon 61 Equal 91 BracketLeft 92 Backslash " +
        "93 BracketRight 96 Backquote 161 IntlBackslash 162 IntlBackslash 256 Escape 257 Enter 258 Tab 259 Backspace " +
        "260 Insert 261 Delete 262 ArrowRight 263 ArrowLeft 264 ArrowDown 265 ArrowUp 266 PageUp 267 PageDown 268 Home " +
        "269 End 280 CapsLock 281 ScrollLock 282 NumLock 283 PrintScreen 284 Pause 330 NumpadDecimal 331 NumpadDivide " +
        "332 NumpadMultiply 333 NumpadSubtract 334 NumpadAdd 335 NumpadEnter 336 NumpadEqual 340 ShiftLeft " +
        "341 ControlLeft 342 AltLeft 343 MetaLeft 344 ShiftRight 345 ControlRight 346 AltRight 347 MetaRight 348 ContextMenu",
        (48, "Digit", '0', 10), (65, "Key", 'A', 26), (320, "Numpad", '0', 10));

    private static Dictionary<int, string> Pairs(string listed, params (int First, string Prefix, char From, int Count)[] runs)
    {
        var words = listed.Split(' ');
        var codes = Enumerable.Range(0, words.Length / 2).ToDictionary(i => int.Parse(words[i * 2]), i => words[i * 2 + 1]);
        foreach (var (first, prefix, from, count) in runs)
        {
            for (var i = 0; i < count; i++) codes.Add(first + i, prefix + (char)(from + i));
        }
        for (var i = 1; i <= 25; i++) codes.Add(289 + i, $"F{i}");
        return codes;
    }

    private static KeyInputEvent Press(int glfwKey, int scancode = 0, string layoutName = "")
    {
        var text = Encoding.UTF8.GetBytes("main" + layoutName);
        IcicleDesktopEvent[] records =
        [
            new() { Kind = (byte)IcicleDesktopEventKind.Key, PointerId = glfwKey, Button = scancode, WindowLength = 4, Str1Offset = 4, Str1Length = text.Length - 4 },
        ];
        return Assert.IsType<KeyInputEvent>(Assert.Single(DesktopNativeAddon.DecodeBinaryEvents(records, text).Events));
    }

    [Fact]
    public void EveryGlfwKeyHasItsW3cCode()
    {
        Assert.Equal(120, CodeByGlfwKey.Count);
        Assert.Equal(CodeByGlfwKey, CodeByGlfwKey.ToDictionary(static k => k.Key, static k => Press(k.Key).Code));
    }

    [Theory]
    [InlineData(65, "a")]
    [InlineData(53, "5")]
    [InlineData(32, " ")]
    [InlineData(39, "'")]
    [InlineData(92, "\\")]
    [InlineData(96, "`")]
    [InlineData(257, "Enter")]
    [InlineData(262, "ArrowRight")]
    [InlineData(301, "F12")]
    [InlineData(327, "7")]
    [InlineData(330, ".")]
    [InlineData(334, "+")]
    [InlineData(335, "Enter")]
    [InlineData(344, "Shift")]
    [InlineData(347, "Meta")]
    [InlineData(348, "ContextMenu")]
    public void AKeyValueNamesTheKeyOnAUsKeyboard(int glfwKey, string value) => Assert.Equal(value, Press(glfwKey, 0, "x").Key);

    [Fact]
    public void AKeyThatAUsKeyboardLacksIsNamedByTheLayout()
    {
        Assert.Equal(("IntlBackslash", "<"), (Press(161, 94, "<").Code, Press(161, 94, "<").Key));
        Assert.Equal(("Scancode179", "Scancode179"), (Press(-1, 179).Code, Press(-1, 179).Key));
        Assert.Equal(("Scancode180", "é"), (Press(-1, 180, "é").Code, Press(-1, 180, "é").Key));
    }
}
