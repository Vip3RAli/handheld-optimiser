using System.Globalization;
using System.Text.RegularExpressions;

namespace HandheldOptimiser.Services;

/// <summary>
/// Extracts a completion percentage (0 to 100) from console output or progress messages such as DISM,
/// SFC, or download readouts.
/// </summary>
public static partial class LogProgressParser
{
    [GeneratedRegex(@"(?<![\w-])(100(?:[.,]0+)?|\d{1,2}(?:[.,]\d+)?)\s*%")]
    private static partial Regex PercentPattern();

    public static bool TryParsePercent(string? text, out double percent)
    {
        percent = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var matches = PercentPattern().Matches(text);
        if (matches.Count == 0)
        {
            return false;
        }

        var raw = matches[^1].Groups[1].Value.Replace(',', '.');
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || value < 0
            || value > 100)
        {
            return false;
        }

        percent = value;
        return true;
    }
}
