using System.Globalization;
using System.Text.RegularExpressions;

namespace Flick;

/// <summary>Clip file names, matching the Linux app's rules.</summary>
internal static partial class ClipNames
{
    public const string DefaultTemplate = "{game}_{date}_{time}";

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex Token();

    public static string Slug(string name) =>
        string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_'));

    public static bool ValidTemplate(string template)
    {
        var tokens = Token().Matches(template).Select(m => m.Value).ToArray();
        var rest = Token().Replace(template, "");
        return !rest.Contains('{') && !rest.Contains('}')
            && tokens.All(t => t is "{game}" or "{date}" or "{time}")
            && tokens.Count(t => t == "{game}") == 1;
    }

    public static string Render(string template, string? game, DateTime now)
    {
        if (!ValidTemplate(template)) template = DefaultTemplate;
        var invalid = Path.GetInvalidFileNameChars();
        var literal = string.Concat(template.Select(c => invalid.Contains(c) ? '_' : c));
        var name = literal
            .Replace("{game}", Slug(string.IsNullOrWhiteSpace(game) ? "clip" : game))
            .Replace("{date}", now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Replace("{time}", now.ToString("HHmmss", CultureInfo.InvariantCulture));
        return name.StartsWith('.') ? "_" + name[1..] : name;
    }

    /// <summary>Moves a finished file to <c>name.mp4</c> or the next free <c>name-N.mp4</c>.</summary>
    public static string Publish(string temp, string folder, string name)
    {
        for (var n = 1; ; n++)
        {
            var path = Path.Combine(folder, n == 1 ? $"{name}.mp4" : $"{name}-{n}.mp4");
            if (File.Exists(path)) continue;
            try
            {
                File.Move(temp, path);
                return path;
            }
            catch (IOException) when (File.Exists(path)) { }
        }
    }
}
