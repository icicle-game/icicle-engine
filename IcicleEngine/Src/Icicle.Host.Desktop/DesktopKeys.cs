namespace Icicle.Host.Desktop;

/// <summary>Names the keys GLFW reports as a browser does: the W3C <c>code</c>, and the <c>key</c> of a US keyboard.</summary>
internal static class DesktopKeys
{
    /// <param name="key">A <c>GLFW_KEY_*</c> value; negative for a key GLFW does not know.</param>
    /// <param name="layoutName">What the active layout prints on the key, or empty.</param>
    public static (string Code, string Key) NameOf(int key, int scancode, string layoutName) => key switch
    {
        >= 'A' and <= 'Z' => ($"Key{(char)key}", ((char)(key | 0x20)).ToString()),
        >= '0' and <= '9' => ($"Digit{(char)key}", ((char)key).ToString()),
        >= 290 and <= 314 => Named($"F{key - 289}"),
        >= 320 and <= 329 => ($"Numpad{key - 320}", $"{key - 320}"),
        32 => ("Space", " "),
        39 => ("Quote", "'"),
        44 => ("Comma", ","),
        45 => ("Minus", "-"),
        46 => ("Period", "."),
        47 => ("Slash", "/"),
        59 => ("Semicolon", ";"),
        61 => ("Equal", "="),
        91 => ("BracketLeft", "["),
        92 => ("Backslash", "\\"),
        93 => ("BracketRight", "]"),
        96 => ("Backquote", "`"),
        // The key beside the left Shift of an ISO keyboard, which GLFW numbers differently per platform.
        161 or 162 => ("IntlBackslash", layoutName.Length > 0 ? layoutName : "\\"),
        256 => Named("Escape"),
        257 => Named("Enter"),
        258 => Named("Tab"),
        259 => Named("Backspace"),
        260 => Named("Insert"),
        261 => Named("Delete"),
        262 => Named("ArrowRight"),
        263 => Named("ArrowLeft"),
        264 => Named("ArrowDown"),
        265 => Named("ArrowUp"),
        266 => Named("PageUp"),
        267 => Named("PageDown"),
        268 => Named("Home"),
        269 => Named("End"),
        280 => Named("CapsLock"),
        281 => Named("ScrollLock"),
        282 => Named("NumLock"),
        283 => Named("PrintScreen"),
        284 => Named("Pause"),
        330 => ("NumpadDecimal", "."),
        331 => ("NumpadDivide", "/"),
        332 => ("NumpadMultiply", "*"),
        333 => ("NumpadSubtract", "-"),
        334 => ("NumpadAdd", "+"),
        335 => ("NumpadEnter", "Enter"),
        336 => ("NumpadEqual", "="),
        340 => ("ShiftLeft", "Shift"),
        341 => ("ControlLeft", "Control"),
        342 => ("AltLeft", "Alt"),
        343 => ("MetaLeft", "Meta"),
        344 => ("ShiftRight", "Shift"),
        345 => ("ControlRight", "Control"),
        346 => ("AltRight", "Alt"),
        347 => ("MetaRight", "Meta"),
        348 => Named("ContextMenu"),
        < 0 => ($"Scancode{scancode}", layoutName.Length > 0 ? layoutName : $"Scancode{scancode}"),
        _ => throw new InvalidOperationException(
            $"The desktop library reported the key {key}, which GLFW does not have; rebuild it with Scripts/BuildNative.sh desktop."),
    };

    private static (string Code, string Key) Named(string name) => (name, name);
}
