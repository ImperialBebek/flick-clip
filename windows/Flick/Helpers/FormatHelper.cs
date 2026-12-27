using System.Text;
using System.Text.RegularExpressions;

namespace Flick.App.Helpers;

public static partial class FormatHelper
{
    public const string DefaultTemplate = "{game}_{date}_{time}";

    private static readonly string[] ExportSuffixes =
        ["trim", "discord", "whatsapp", "telegram", "x", "reddit", "youtube", "custom", "gif"];

    public static string FormatDuration(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            return "0:00";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    public static string FormatDurationPrecise(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            return "0:00.0";
        var ts = TimeSpan.FromSeconds(seconds);
        var tenths = ts.Milliseconds / 100;
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}.{tenths}"
            : $"{ts.Minutes}:{ts.Seconds:D2}.{tenths}";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000.0;
            unit++;
        }
        return unit <= 1 ? $"{value:0} {units[unit]}" : $"{value:0.0} {units[unit]}";
    }

    /// <summary>"Today 14:52", "Yesterday 22:14", "Mon 20:03", "Nov 02", "Nov 02 2025".</summary>
    public static string FormatWhen(DateTimeOffset time)
    {
        var at = time.LocalDateTime;
        return (DateTime.Today - at.Date).Days switch
        {
            0 => $"Today {at:HH:mm}",
            1 => $"Yesterday {at:HH:mm}",
            > 1 and < 7 => $"{at:ddd HH:mm}",
            _ => at.Year == DateTime.Today.Year ? $"{at:MMM dd}" : $"{at:MMM dd yyyy}"
        };
    }

    public static string Initial(string name) =>
        name.FirstOrDefault(char.IsLetterOrDigit) is var c and not '\0' ? char.ToUpperInvariant(c).ToString() : "?";

    public static string Slug(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_');
        return sb.Length == 0 ? "clip" : sb.ToString();
    }

    public static string? ValidateTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
            return "Template cannot be empty";
        int games = 0;
        int i = 0;
        while (i < template.Length)
        {
            int open = template.IndexOf('{', i);
            if (open < 0)
            {
                if (template.IndexOf('}', i) >= 0)
                    return "Unmatched '}'";
                break;
            }
            if (template.IndexOf('}', i) is int strayClose && strayClose >= 0 && strayClose < open)
                return "Unmatched '}'";
            int close = template.IndexOf('}', open);
            if (close < 0)
                return "Unclosed '{'";
            string token = template[open..(close + 1)];
            switch (token)
            {
                case "{game}": games++; break;
                case "{date}":
                case "{time}": break;
                default: return $"Unknown token {token}";
            }
            i = close + 1;
        }
        return games switch
        {
            1 => null,
            0 => "Template must include {game}",
            _ => "Only one {game} token is allowed"
        };
    }

    public static string PreviewTemplate(string? template)
    {
        var t = ValidateTemplate(template) is null ? template! : DefaultTemplate;
        var now = DateTime.Now;
        var name = t
            .Replace("{game}", Slug("Elden Ring"), StringComparison.Ordinal)
            .Replace("{date}", now.ToString("yyyy-MM-dd"), StringComparison.Ordinal)
            .Replace("{time}", now.ToString("HHmmss"), StringComparison.Ordinal);
        return SanitizeFileName(name) + ".mp4";
    }

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch) ? '_' : ch);
        var result = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrEmpty(result) ? "clip" : result;
    }

    public static (string GameKey, string Title, bool IsExported) ParseClipStem(string stem)
    {
        var (stripped, isExported) = StripExportSuffixes(stem);
        var dateMatch = DateRegex().Match(stripped);
        string gameKey;
        if (dateMatch.Success && dateMatch.Index > 0)
        {
            gameKey = stripped[..dateMatch.Index].TrimEnd('_', ' ', '-');
        }
        else
        {
            gameKey = stripped;
            // Strip uniqueness suffix -N if trailing
            int dash = gameKey.LastIndexOf('-');
            if (dash > 0 && int.TryParse(gameKey[(dash + 1)..], out _))
                gameKey = gameKey[..dash];
        }

        if (string.IsNullOrWhiteSpace(gameKey))
            gameKey = "clip";

        string title = string.Join(' ', gameKey.Split(['_', ' '], StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrEmpty(title) || title.Equals("clip", StringComparison.OrdinalIgnoreCase))
            title = "Clip";

        return (gameKey, title, isExported);
    }

    private static (string Stripped, bool Exported) StripExportSuffixes(string stem)
    {
        string s = stem;
        bool exported = false;
        while (true)
        {
            bool matched = false;
            foreach (var suffix in ExportSuffixes)
            {
                if (s.EndsWith("_" + suffix, StringComparison.OrdinalIgnoreCase))
                {
                    s = s[..^(suffix.Length + 1)];
                    exported = true;
                    matched = true;
                    break;
                }
                int dash = s.LastIndexOf('-');
                if (dash > 0 && int.TryParse(s[(dash + 1)..], out _))
                {
                    string prefix = s[..dash];
                    if (prefix.EndsWith("_" + suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        s = prefix[..^(suffix.Length + 1)];
                        exported = true;
                        matched = true;
                        break;
                    }
                }
            }
            if (!matched)
                break;
        }
        return (s, exported);
    }

    public static string UniqueFilePath(string directory, string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        string candidate = Path.Combine(directory, fileName);
        int n = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{stem}-{n}{ext}");
            n++;
        }
        return candidate;
    }

    public static string FormatHotkeyDisplay(string? combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return "";
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(" + ", parts.Select(p => p.ToUpperInvariant() switch
        {
            "CTRL" or "CONTROL" => "Ctrl",
            "ALT" => "Alt",
            "SHIFT" => "Shift",
            "WIN" or "SUPER" or "META" => "Win",
            var k => k
        }));
    }

    public static string FormatFfmpegTime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}";
    }

    [GeneratedRegex(@"_?\d{4}-\d{2}-\d{2}")]
    private static partial Regex DateRegex();
}
