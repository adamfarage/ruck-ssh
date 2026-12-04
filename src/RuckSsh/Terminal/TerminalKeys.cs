using System.Text.RegularExpressions;

namespace RuckSsh.Terminal;

/// <summary>A key press as the terminal sends it to the app.</summary>
public readonly record struct TerminalKey(int VirtualKey, char Char, bool Ctrl, bool Shift, bool Alt = false);

/// <summary>
/// Decodes what TermPTY.InterceptInputToTermApp sees. With Win32InputMode (the control's default) every key is
/// ESC [ Vk ; Sc ; Uc ; Kd ; Cs ; Rc _ ; otherwise it is plain characters.
/// </summary>
public static partial class TerminalKeys
{
    private const int RightAlt = 0x01, LeftAlt = 0x02, RightCtrl = 0x04, LeftCtrl = 0x08, ShiftPressed = 0x10;

    [GeneratedRegex(@"\x1b\[(\d*);(\d*);(\d*);(\d*);(\d*);(\d*)_")]
    private static partial Regex Win32Key();

    public static List<TerminalKey> KeyDowns(ReadOnlySpan<char> input)
    {
        var text = input.ToString();
        var matches = Win32Key().Matches(text);
        if (matches.Count == 0)
            return text.Select(c => new TerminalKey(0, c, c is > '\0' and < ' ' and not '\r' and not '\t' and not '\x1b', false)).ToList();

        var keys = new List<TerminalKey>();
        foreach (Match m in matches)
        {
            int N(int group) => int.TryParse(m.Groups[group].Value, out var v) ? v : 0;
            if (N(4) != 1) continue;
            var state = N(5);
            // AltGr arrives as LeftCtrl + RightAlt: it is neither Ctrl nor Alt.
            var ctrlDown = (state & (LeftCtrl | RightCtrl)) != 0;
            var altDown = (state & (LeftAlt | RightAlt)) != 0;
            keys.Add(new TerminalKey(N(1), (char)N(3), ctrlDown && !altDown, (state & ShiftPressed) != 0, altDown && !ctrlDown));
        }
        return keys;
    }
}
