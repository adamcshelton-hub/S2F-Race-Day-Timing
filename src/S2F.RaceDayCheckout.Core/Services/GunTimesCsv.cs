using System.Text;
using S2F.RaceDayCheckout.Core.Models;

namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// <c>RUNSCORE\guntimes.csv</c> for RunScore <c>[data] .Include</c>.
/// One row per category that has a captured gun. Blank guns are omitted.
/// </summary>
public static class GunTimesCsv
{
    public const string FileName = "guntimes.csv";

    public static string Format(IEnumerable<RaceStartEntry>? starts)
    {
        var times = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        if (starts is not null)
        {
            foreach (var start in starts)
            {
                if (start.GunStartTimeOfDay is not { } gun)
                    continue;
                var category = (start.Category ?? string.Empty).Trim();
                if (category.Length == 0)
                    continue;

                if (!times.ContainsKey(category))
                    order.Add(category);
                times[category] = RaceStartClock.FormatGunHhMmSs(gun);
            }
        }

        var sb = new StringBuilder();
        foreach (var category in order)
        {
            sb.Append(CsvField(category));
            sb.Append(',');
            sb.Append(CsvField(times[category]));
            sb.Append("\r\n");
        }

        return sb.ToString();
    }

    public static void Write(string runScoreDirectory, IEnumerable<RaceStartEntry>? starts)
    {
        Directory.CreateDirectory(runScoreDirectory);
        var path = Path.Combine(runScoreDirectory, FileName);
        File.WriteAllText(path, Format(starts), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>
    /// Read a file we wrote. Empty text is a real clear (no rows).
    /// A line that is not <c>category,time</c> fails the whole file so a bad download
    /// cannot wipe stored guns.
    /// </summary>
    public static bool TryParse(string? text, out IReadOnlyList<(string Category, TimeSpan Gun)> rows)
    {
        var parsed = new List<(string Category, TimeSpan Gun)>();
        rows = parsed;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        foreach (var raw in text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (!TrySplitRow(line, out var category, out var timeText)
                || !RaceStartClock.TryParseGun(timeText, out var gun))
            {
                rows = Array.Empty<(string, TimeSpan)>();
                return false;
            }

            parsed.Add((category, gun));
        }

        return true;
    }

    private static bool TrySplitRow(string line, out string category, out string timeText)
    {
        category = string.Empty;
        timeText = string.Empty;
        if (!TryReadField(line, 0, out category, out var next))
            return false;
        if (next >= line.Length || line[next] != ',')
            return false;
        if (!TryReadField(line, next + 1, out timeText, out var end))
            return false;
        category = category.Trim();
        timeText = timeText.Trim();
        return category.Length > 0 && timeText.Length > 0 && end == line.Length;
    }

    private static bool TryReadField(string text, int start, out string value, out int next)
    {
        value = string.Empty;
        next = start;
        if (start >= text.Length)
            return false;
        if (text[start] == '"')
            return TryReadQuoted(text, start, out value, out next);

        var comma = text.IndexOf(',', start);
        if (comma < 0)
        {
            value = text[start..];
            next = text.Length;
            return true;
        }

        value = text[start..comma];
        next = comma;
        return true;
    }

    private static bool TryReadQuoted(string text, int start, out string value, out int next)
    {
        value = string.Empty;
        next = start;
        if (start >= text.Length || text[start] != '"')
            return false;
        var sb = new StringBuilder();
        for (var i = start + 1; i < text.Length; i++)
        {
            if (text[i] != '"')
            {
                sb.Append(text[i]);
                continue;
            }

            if (i + 1 < text.Length && text[i + 1] == '"')
            {
                sb.Append('"');
                i++;
                continue;
            }

            value = sb.ToString();
            next = i + 1;
            return true;
        }

        return false;
    }

    private static string CsvField(string value)
    {
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
            return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
