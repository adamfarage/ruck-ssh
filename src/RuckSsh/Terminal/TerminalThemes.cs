using System.Text.Json;
using System.Windows.Media;
using EasyWindowsTerminalControl;
using Microsoft.Terminal.Wpf;

namespace RuckSsh.Terminal;

public static class TerminalThemes
{
    // Built-in theme; its background matches TermBgBrush in Themes/Dark.xaml. The padding, selected tab and splitters use AppSettings.TerminalBackground (the active scheme's background).
    public static TerminalTheme Dark { get; } = new()
    {
        DefaultBackground = C("#0D1014"),
        DefaultForeground = C("#D6DDE6"),
        DefaultSelectionBackground = C("#264F78"),
        CursorStyle = CursorStyle.BlinkingBar,
        ColorTable =
        [
            C("#484F58"), C("#FF7B72"), C("#3FB950"), C("#D29922"),
            C("#58A6FF"), C("#BC8CFF"), C("#39C5CF"), C("#B1BAC4"),
            C("#6E7681"), C("#FFA198"), C("#56D364"), C("#E3B341"),
            C("#79C0FF"), C("#D2A8FF"), C("#56D4DD"), C("#F0F6FC")
        ]
    };

    // Windows Terminal scheme keys in ColorTable order.
    private static readonly string[] TableKeys =
    [
        "black", "red", "green", "yellow", "blue", "purple", "cyan", "white",
        "brightBlack", "brightRed", "brightGreen", "brightYellow", "brightBlue", "brightPurple", "brightCyan", "brightWhite"
    ];

    /// <summary>A Windows Terminal "schemes" entry as a theme. Missing keys keep the built-in value. The theme type has no
    /// cursor color, so cursorColor is not used.</summary>
    public static TerminalTheme FromScheme(JsonElement scheme)
    {
        uint Get(string key, uint fallback) =>
            scheme.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? C(v.GetString()!) : fallback;

        return new TerminalTheme
        {
            DefaultBackground = Get("background", Dark.DefaultBackground),
            DefaultForeground = Get("foreground", Dark.DefaultForeground),
            DefaultSelectionBackground = Get("selectionBackground", Dark.DefaultSelectionBackground),
            CursorStyle = Dark.CursorStyle,
            ColorTable = TableKeys.Select((key, i) => Get(key, Dark.ColorTable[i])).ToArray()
        };
    }

    /// <summary>Back from the theme's 0x00BBGGRR value to a WPF color.</summary>
    public static Color ToColor(uint value) => Color.FromRgb((byte)value, (byte)(value >> 8), (byte)(value >> 16));

    private static uint C(string hex) => EasyTerminalControl.ColorToVal((Color)ColorConverter.ConvertFromString(hex));
}
