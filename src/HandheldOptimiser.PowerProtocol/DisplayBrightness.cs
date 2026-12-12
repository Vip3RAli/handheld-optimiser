using System.Text.Json;

namespace HandheldOptimiser.PowerService;

/// <summary>
/// A display whose brightness can be read and set from the Game Bar widget: the handheld's built-in
/// screen (WMI) or an external monitor supporting DDC/CI (such as a USB-C/DisplayPort/HDMI display).
/// </summary>
internal sealed record DisplayBrightness(string Id, string Name, int Brightness, bool IsBuiltIn)
{
    /// <summary>The launcher argument used by TDP Engine to read or set display brightness.</summary>
    public const string Argument = "--brightness";

    /// <summary>Stable ID for the handheld's built-in panel.</summary>
    public const string BuiltInId = "builtin";

    private const int MaxIdLength = 64;

    public static bool IsValidId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength)
        {
            return false;
        }

        foreach (var ch in id)
        {
            var ok = (ch >= 'A' && ch <= 'Z')
                || (ch >= 'a' && ch <= 'z')
                || (ch >= '0' && ch <= '9')
                || ch == '-'
                || ch == '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidChange(string? id, int? level) =>
        IsValidId(id) && level is >= 0 and <= 100;

    /// <summary>Maps a raw DDC/CI range [<paramref name="min"/>..<paramref name="max"/>] to 0..100%.</summary>
    public static int ToPercent(uint min, uint current, uint max)
    {
        if (max <= min)
        {
            return 0;
        }

        var clamped = Math.Clamp(current, min, max);
        return (int)Math.Round((clamped - min) * 100.0 / (max - min));
    }

    /// <summary>Maps 0..100% back into a raw DDC/CI range [<paramref name="min"/>..<paramref name="max"/>].</summary>
    public static uint FromPercent(int percent, uint min, uint max)
    {
        if (max <= min)
        {
            return min;
        }

        var clamped = Math.Clamp(percent, 0, 100);
        return min + (uint)Math.Round(clamped * (max - min) / 100.0);
    }

    /// <summary>
    /// Builds a clean, stable ASCII identifier from a Win32 monitor device interface string such as
    /// <c>\\?\DISPLAY#PHL0947#5&amp;2c2dfc60&amp;0&amp;UID261#{e6f07b5f-...}</c>.
    /// </summary>
    public static string SanitiseExternalId(string? deviceId, int fallbackIndex)
    {
        var key = NormaliseInstanceKey(deviceId);
        if (key.Length == 0)
        {
            return $"ext-{fallbackIndex}";
        }

        var parts = key.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var model = parts.Length >= 2 ? parts[1] : parts[0];
        var instance = parts.Length >= 3 ? parts[2] : string.Empty;

        // Prefer the trailing UID token when present (e.g., "PHL0947-UID261") for a compact, readable ID.
        var uidIndex = instance.LastIndexOf("UID", StringComparison.OrdinalIgnoreCase);
        var suffix = uidIndex >= 0 ? instance[uidIndex..] : instance;
        var raw = suffix.Length > 0 ? $"{model}-{suffix}" : model;

        Span<char> buffer = stackalloc char[Math.Min(raw.Length, MaxIdLength)];
        var count = 0;
        foreach (var ch in raw)
        {
            if (count >= buffer.Length)
            {
                break;
            }

            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_')
            {
                buffer[count++] = ch;
            }
            else if (count > 0 && buffer[count - 1] != '-')
            {
                buffer[count++] = '-';
            }
        }

        var result = new string(buffer[..count]).Trim('-');
        return result.Length > 0 ? result : $"ext-{fallbackIndex}";
    }

    /// <summary>
    /// Normalises both Win32 <c>DISPLAY_DEVICE.DeviceID</c> (<c>\\?\DISPLAY#PHL0947#...#{guid}</c>) and
    /// WMI <c>InstanceName</c> (<c>DISPLAY\PHL0947\..._0</c>) to a shared uppercase <c>DISPLAY\MODEL\INSTANCE</c> key.
    /// </summary>
    public static string NormaliseInstanceKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var s = raw.Trim();
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            s = s[4..];
        }

        s = s.Replace('#', '\\');

        var brace = s.IndexOf('{');
        if (brace >= 0)
        {
            s = s[..brace];
        }

        s = s.TrimEnd('\\');
        if (s.EndsWith("_0", StringComparison.Ordinal))
        {
            s = s[..^2];
        }

        return s.ToUpperInvariant();
    }

    /// <summary>Picks a clean user-facing monitor label.</summary>
    public static string CleanDisplayName(string? friendlyName, string? fallback, bool isBuiltIn)
    {
        if (isBuiltIn)
        {
            return "Built-in screen";
        }

        static string? Clean(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var trimmed = text.Trim('\0', ' ', '\t', '\r', '\n');
            if (trimmed.Length == 0 || string.Equals(trimmed, "Generic PnP Monitor", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return trimmed;
        }

        return Clean(friendlyName) ?? Clean(fallback) ?? "External display";
    }

    public static string FormatLine(IReadOnlyList<DisplayBrightness> displays) =>
        JsonSerializer.Serialize(displays is DisplayBrightness[] arr ? arr : [.. displays],
            AutoTdpJsonContext.Default.DisplayBrightnessArray);

    public static DisplayBrightness[] ParseLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize(text.Trim(), AutoTdpJsonContext.Default.DisplayBrightnessArray) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
