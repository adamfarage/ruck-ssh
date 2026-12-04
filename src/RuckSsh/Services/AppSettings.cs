using System.IO;
using System.Text.Json;
using System.Windows.Media;
using Microsoft.Terminal.Wpf;
using RuckSsh.Terminal;

namespace RuckSsh.Services;

/// <summary>
/// Terminal font. Order: config.json "terminal.font" → Windows Terminal's font (defaults + default profile) → Cascadia Mono 12.
/// config.json shape mirrors Windows Terminal: { "terminal": { "font": { "face": "CaskaydiaCove Nerd Font", "size": 11 } } }
/// Color scheme, same order: config.json "terminal.scheme" (a scheme name) → the default profile's colorScheme, both looked
/// up by name in Windows Terminal's "schemes" → the built-in theme. WT's built-in schemes aren't in settings.json, so they
/// fall back to the built-in theme.
/// </summary>
public static class AppSettings
{
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    static AppSettings()
    {
        var terminal = ConfigTerminal();
        var wt = WindowsTerminalSettings();

        var (cfgFace, cfgSize) = terminal is { } t ? Font(t) : (null, null);
        var (wtFace, wtSize) = FromWindowsTerminal(wt);

        var face = cfgFace ?? wtFace ?? "Cascadia Mono";
        var size = cfgSize ?? wtSize ?? 12;
        var source = cfgFace is not null || cfgSize is not null ? "config.json"
                   : wtFace is not null || wtSize is not null ? "Windows Terminal"
                   : "default";

        TerminalFont = new FontFamily(face);
        TerminalFontSize = (int)Math.Round(size);
        TerminalFontLabel = $"{face} {TerminalFontSize} · from {source}";

        var cfgScheme = terminal is { } c && c.TryGetProperty("scheme", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        var (theme, schemeLabel) = Scheme(wt, cfgScheme) is { } fromConfig ? (fromConfig, $"{cfgScheme} · from config.json")
                                 : SchemeName(wt) is { } wtScheme && Scheme(wt, wtScheme) is { } fromWt ? (fromWt, $"{wtScheme} · from Windows Terminal")
                                 : (TerminalThemes.Dark, "Ruck Dark · from default");
        TerminalTheme = theme;
        TerminalBackground = new SolidColorBrush(TerminalThemes.ToColor(theme.DefaultBackground));
        TerminalBackground.Freeze();
        TerminalSchemeLabel = schemeLabel;
    }

    public static FontFamily TerminalFont { get; }
    public static int TerminalFontSize { get; }
    public static string TerminalFontLabel { get; }

    public static TerminalTheme TerminalTheme { get; }
    /// <summary>The scheme's background, for the padding around the terminals, the selected tab and the splitters.</summary>
    public static SolidColorBrush TerminalBackground { get; }
    public static string TerminalSchemeLabel { get; }

    /// <summary>Best effort: any problem (bad JSON, wrong shape, unreadable file) just means "not set". This runs in a
    /// static constructor, so nothing may escape it.</summary>
    private static JsonElement? ConfigTerminal()
    {
        try
        {
            if (!File.Exists(ConfigStore.ConfigPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigStore.ConfigPath), JsonOptions);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("terminal", out var terminal) &&
                   terminal.ValueKind == JsonValueKind.Object
                ? terminal.Clone()
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static JsonElement? WindowsTerminalSettings()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var file = new[]
        {
            Path.Combine(local, @"Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json"),
            Path.Combine(local, @"Microsoft\Windows Terminal\settings.json")
        }.FirstOrDefault(File.Exists);
        if (file is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file), JsonOptions);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>profiles.defaults, then the default profile (later wins). "profiles" may also be the plain array form
    /// Windows Terminal still accepts (older settings.json files keep it).</summary>
    private static IEnumerable<JsonElement> DefaultProfile(JsonElement root)
    {
        if (!root.TryGetProperty("profiles", out var profiles)) yield break;
        var list = profiles;
        if (profiles.ValueKind == JsonValueKind.Object)
        {
            if (profiles.TryGetProperty("defaults", out var defaults) && defaults.ValueKind == JsonValueKind.Object) yield return defaults;
            if (!profiles.TryGetProperty("list", out list)) yield break;
        }
        if (!root.TryGetProperty("defaultProfile", out var defaultProfile) || list.ValueKind != JsonValueKind.Array) yield break;
        foreach (var profile in list.EnumerateArray())
        {
            if (profile.ValueKind == JsonValueKind.Object && profile.TryGetProperty("guid", out var guid) &&
                string.Equals(guid.GetString(), defaultProfile.GetString(), StringComparison.OrdinalIgnoreCase))
                yield return profile;
        }
    }

    private static (string? Face, double? Size) FromWindowsTerminal(JsonElement? wt)
    {
        if (wt is not { } root) return (null, null);
        try
        {
            string? face = null;
            double? size = null;
            foreach (var profile in DefaultProfile(root))
            {
                var (pFace, pSize) = Font(profile);
                face = pFace ?? face;
                size = pSize ?? size;
            }
            return (face, size);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    private static (string? Face, double? Size) Font(JsonElement owner)
    {
        if (!owner.TryGetProperty("font", out var font) || font.ValueKind != JsonValueKind.Object) return (null, null);
        var face = font.TryGetProperty("face", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        double? size = font.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : null;
        return (face, size);
    }

    /// <summary>The default profile's colorScheme: a name, or { "dark": ..., "light": ... } (we take dark).</summary>
    private static string? SchemeName(JsonElement? wt)
    {
        if (wt is not { } root) return null;
        try
        {
            string? name = null;
            foreach (var profile in DefaultProfile(root))
            {
                if (!profile.TryGetProperty("colorScheme", out var scheme)) continue;
                if (scheme.ValueKind == JsonValueKind.Object && scheme.TryGetProperty("dark", out var dark)) scheme = dark;
                if (scheme.ValueKind == JsonValueKind.String) name = scheme.GetString();
            }
            return name;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The scheme with this name in settings.json "schemes", as a terminal theme; null if it isn't there.</summary>
    private static TerminalTheme? Scheme(JsonElement? wt, string? name)
    {
        if (wt is not { } root || string.IsNullOrWhiteSpace(name) ||
            !root.TryGetProperty("schemes", out var schemes) || schemes.ValueKind != JsonValueKind.Array) return null;
        try
        {
            foreach (var scheme in schemes.EnumerateArray())
            {
                if (scheme.ValueKind == JsonValueKind.Object && scheme.TryGetProperty("name", out var n) &&
                    string.Equals(n.GetString(), name, StringComparison.OrdinalIgnoreCase))
                    return TerminalThemes.FromScheme(scheme);
            }
        }
        catch (Exception)
        {
        }
        return null;
    }
}
