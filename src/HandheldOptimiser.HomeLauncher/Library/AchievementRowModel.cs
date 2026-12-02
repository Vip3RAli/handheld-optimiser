using System.ComponentModel;
using System.Globalization;
using System.Windows.Media;

namespace HandheldOptimiser.HomeLauncher.Library;

internal enum AchievementFilter
{
    All,
    Unlocked,
    Locked,
}

/// <summary>View model for one row in the upgraded Achievements browser.</summary>
internal sealed class AchievementRowModel : INotifyPropertyChanged
{
    private ImageSource? _icon;

    public event PropertyChangedEventHandler? PropertyChanged;

    public AchievementRowModel(AchievementItem item, DateTimeOffset now)
    {
        Item = item;
        StatusText = FormatStatus(item, now);
        FullAbout = BuildFullAbout(item, now);
    }

    public AchievementItem Item { get; }

    public string Name => Item.Name;

    public string? Description => Item.Description;

    public bool HasDescription => !string.IsNullOrWhiteSpace(Item.Description);

    public bool Unlocked => Item.Unlocked;

    public string? GamerscoreText => Item.Gamerscore is { } g and > 0 ? $"{g} G" : null;

    public bool HasGamerscore => GamerscoreText is not null;

    public string StatusText { get; }

    public string FullAbout { get; }

    public double IconOpacity => Item.Unlocked ? 1.0 : Item.UsesUnlockedIconWhileLocked ? 0.45 : 0.72;

    public bool IconRequested { get; set; }

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (!ReferenceEquals(_icon, value))
            {
                _icon = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasIcon)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowFallback)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowLockBadge)));
            }
        }
    }

    public bool HasIcon => _icon is not null;

    public bool ShowFallback => _icon is null;

    public bool ShowLockBadge => Item.UsesUnlockedIconWhileLocked && _icon is not null;

    internal static List<AchievementItem> FilterAndSort(IReadOnlyList<AchievementItem> items, AchievementFilter filter) =>
        items
            .Where(item => filter switch
            {
                AchievementFilter.Unlocked => item.Unlocked,
                AchievementFilter.Locked => !item.Unlocked,
                _ => true,
            })
            .OrderByDescending(item => item.Unlocked)
            .ThenByDescending(item => item.Unlocked ? (item.UnlockedAt ?? DateTimeOffset.MinValue) : DateTimeOffset.MinValue)
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    internal static string FormatStatus(AchievementItem item, DateTimeOffset now)
    {
        if (!item.Unlocked)
        {
            return "Locked";
        }

        if (item.UnlockedAt is not { } at)
        {
            return "Unlocked";
        }

        var age = now - at;
        if (age >= TimeSpan.Zero && age < TimeSpan.FromDays(7))
        {
            var ago = PlayStats.Ago(age);
            return char.ToUpperInvariant(ago[0]) + ago[1..];
        }

        var local = at.ToLocalTime();
        var localNow = now.ToLocalTime();
        return local.Year == localNow.Year
            ? local.ToString("d MMM", CultureInfo.CurrentCulture)
            : local.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    private static string BuildFullAbout(AchievementItem item, DateTimeOffset now)
    {
        var parts = new List<string> { item.Name };
        if (!string.IsNullOrWhiteSpace(item.Description))
        {
            parts.Add(item.Description);
        }

        var meta = new List<string>();
        if (item.Unlocked)
        {
            meta.Add(item.UnlockedAt is { } at
                ? $"Unlocked {at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}"
                : "Unlocked");
        }
        else
        {
            meta.Add("Locked");
        }

        if (item.Gamerscore is { } g and > 0)
        {
            meta.Add($"{g} Gamerscore");
        }

        parts.Add(string.Join(" · ", meta));
        return string.Join(Environment.NewLine + Environment.NewLine, parts);
    }
}
