using System.Windows.Input;

namespace PeekLet.Services;

[Flags]
public enum HotkeyModifiers { None = 0, Alt = 1, Ctrl = 2, Shift = 4, Win = 8 }

// A key with its modifiers, as the settings file spells it ("Ctrl+Alt+P") and the keyboard hook compares it.
public readonly record struct Hotkey(int VirtualKey, HotkeyModifiers Modifiers)
{
    public static bool TryParse(string? text, out Hotkey hotkey)
    {
        hotkey = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var modifiers = HotkeyModifiers.None;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        foreach (var part in parts[..^1])
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= HotkeyModifiers.Ctrl; break;
                case "alt": modifiers |= HotkeyModifiers.Alt; break;
                case "shift": modifiers |= HotkeyModifiers.Shift; break;
                case "win": modifiers |= HotkeyModifiers.Win; break;
                default: return false;
            }
        }
        if (!Enum.TryParse<Key>(parts[^1], ignoreCase: true, out var key) || key == Key.None) return false;
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0 || IsModifier(virtualKey)) return false;
        // A bare letter or digit would fire while typing; the alternative key needs a modifier unless it is a function
        // key or Space (which Explorer's file list only uses to select).
        if (modifiers == HotkeyModifiers.None && !(key == Key.Space || (key >= Key.F1 && key <= Key.F24))) return false;
        hotkey = new Hotkey(virtualKey, modifiers);
        return true;
    }

    public static string Format(Key key, HotkeyModifiers modifiers)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(HotkeyModifiers.Ctrl)) parts.Add("Ctrl");
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(key.ToString());
        return string.Join('+', parts);
    }

    public static bool IsModifier(int virtualKey) => virtualKey is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;
}
