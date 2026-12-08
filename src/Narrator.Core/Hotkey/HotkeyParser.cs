namespace Narrator.Core.Hotkey;

public static class HotkeyParser
{
    private static readonly Dictionary<string, HotkeyModifiers> ModifierMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = HotkeyModifiers.Control,
        ["control"] = HotkeyModifiers.Control,
        ["shift"] = HotkeyModifiers.Shift,
        ["alt"] = HotkeyModifiers.Alt,
        ["win"] = HotkeyModifiers.Win,
        ["windows"] = HotkeyModifiers.Win,
    };

    private static readonly Dictionary<string, uint> KeyMap = BuildKeyMap();

    private static bool AllowsModifierlessKey(uint virtualKey)
    {
        // Allow dedicated non-typing function/utility keys (F1-F24, Pause, ScrollLock) without modifiers.
        return (virtualKey >= 0x70 && virtualKey <= 0x87)
            || virtualKey == 0x13
            || virtualKey == 0x91;
    }

    public static bool TryParse(string? input, out HotkeyChord chord, out string? error)
    {
        chord = default;
        error = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Hotkey must be a non-empty string.";
            return false;
        }

        string trimmed = input.Trim();
        List<string> tokens = SplitTokens(trimmed);
        if (tokens.Count == 0)
        {
            error = "Hotkey must be a non-empty string.";
            return false;
        }

        HotkeyModifiers modifiers = HotkeyModifiers.None;
        uint? virtualKey = null;

        foreach (string rawToken in tokens)
        {
            string token = rawToken.Trim();
            if (token.Length == 0)
            {
                error = $"Hotkey '{input}' contains an empty token.";
                return false;
            }

            if (ModifierMap.TryGetValue(token, out HotkeyModifiers mod))
            {
                if ((modifiers & mod) != 0)
                {
                    error = $"Hotkey '{input}' contains duplicate modifier '{token}'.";
                    return false;
                }

                modifiers |= mod;
                continue;
            }

            if (KeyMap.TryGetValue(token, out uint vk))
            {
                if (virtualKey.HasValue)
                {
                    error = $"Hotkey '{input}' specifies more than one non-modifier key.";
                    return false;
                }

                virtualKey = vk;
                continue;
            }

            error = $"Hotkey '{input}' contains unsupported key or modifier '{token}'.";
            return false;
        }

        if (!virtualKey.HasValue)
        {
            error = $"Hotkey '{input}' must include a non-modifier key.";
            return false;
        }

        if (modifiers == HotkeyModifiers.None && !AllowsModifierlessKey(virtualKey.Value))
        {
            error = $"Hotkey '{input}' must include at least one modifier (Ctrl, Shift, Alt, or Win) unless using a standalone function key (F1-F24, Pause, or ScrollLock).";
            return false;
        }

        chord = new HotkeyChord(modifiers, virtualKey.Value, trimmed);
        return true;
    }

    private static List<string> SplitTokens(string input)
    {
        var tokens = new List<string>();
        int start = 0;

        for (int i = 0; i < input.Length; i++)
        {
            if (input[i] != '+')
            {
                continue;
            }

            // Support a literal trailing '+' key (e.g. "Ctrl+Shift++").
            if (i == input.Length - 1 && i > 0 && input[i - 1] == '+')
            {
                tokens.Add("+");
                start = input.Length;
                break;
            }

            tokens.Add(input[start..i]);
            start = i + 1;
        }

        if (start < input.Length)
        {
            tokens.Add(input[start..]);
        }
        else if (input.EndsWith('+') && (input.Length == 1 || input[^2] != '+'))
        {
            // Trailing separator like "Ctrl+" produces an empty token so validation rejects it.
            tokens.Add(string.Empty);
        }

        return tokens;
    }

    private static Dictionary<string, uint> BuildKeyMap()
    {
        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);

        for (char c = 'A'; c <= 'Z'; c++)
        {
            map[c.ToString()] = c;
        }

        for (char c = '0'; c <= '9'; c++)
        {
            map[c.ToString()] = c;
            map["D" + c] = c;
        }

        for (int f = 1; f <= 24; f++)
        {
            map["F" + f] = (uint)(0x6F + f);
        }

        map["Backspace"] = 0x08;
        map["Tab"] = 0x09;
        map["Enter"] = 0x0D;
        map["Return"] = 0x0D;
        map["Pause"] = 0x13;
        map["ScrollLock"] = 0x91;
        map["Scroll"] = 0x91;
        map["Escape"] = 0x1B;
        map["Esc"] = 0x1B;
        map["Space"] = 0x20;
        map["PageUp"] = 0x21;
        map["PageDown"] = 0x22;
        map["End"] = 0x23;
        map["Home"] = 0x24;
        map["Left"] = 0x25;
        map["Up"] = 0x26;
        map["Right"] = 0x27;
        map["Down"] = 0x28;
        map["Insert"] = 0x2D;
        map["Delete"] = 0x2E;

        map[";"] = 0xBA;
        map["Semicolon"] = 0xBA;
        map["Oem1"] = 0xBA;
        map["OemSemicolon"] = 0xBA;

        map["="] = 0xBB;
        map["+"] = 0xBB;
        map["Equals"] = 0xBB;
        map["Plus"] = 0xBB;
        map["OemPlus"] = 0xBB;

        map[","] = 0xBC;
        map["Comma"] = 0xBC;
        map["OemComma"] = 0xBC;

        map["-"] = 0xBD;
        map["Minus"] = 0xBD;
        map["OemMinus"] = 0xBD;

        map["."] = 0xBE;
        map["Period"] = 0xBE;
        map["OemPeriod"] = 0xBE;

        map["/"] = 0xBF;
        map["Slash"] = 0xBF;
        map["Oem2"] = 0xBF;
        map["OemQuestion"] = 0xBF;

        map["`"] = 0xC0;
        map["Backtick"] = 0xC0;
        map["OemTilde"] = 0xC0;
        map["Oem3"] = 0xC0;

        map["["] = 0xDB;
        map["OemOpenBrackets"] = 0xDB;
        map["Oem4"] = 0xDB;

        map["\\"] = 0xDC;
        map["Backslash"] = 0xDC;
        map["Oem5"] = 0xDC;
        map["OemPipe"] = 0xDC;

        map["]"] = 0xDD;
        map["OemCloseBrackets"] = 0xDD;
        map["Oem6"] = 0xDD;

        map["'"] = 0xDE;
        map["Quote"] = 0xDE;
        map["Oem7"] = 0xDE;
        map["OemQuotes"] = 0xDE;

        return map;
    }
}
