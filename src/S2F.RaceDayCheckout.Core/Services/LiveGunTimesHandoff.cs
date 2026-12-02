using S2F.RaceDayCheckout.Core.Models;

namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// Which clocks a checkout should open with after a force takeover.
/// A fresh <c>race-starts.json</c> wins, including a clear.
/// When that file did not arrive, <c>guntimes.csv</c> is applied onto the local clocks
/// so a gun that reached OneDrive is not dropped.
/// </summary>
public static class LiveGunTimesHandoff
{
    public static IReadOnlyList<RaceStartEntry> Resolve(
        IReadOnlyList<RaceStartEntry>? localStarts,
        bool raceStartsUpdated,
        string? activeCsvText)
    {
        var starts = localStarts ?? Array.Empty<RaceStartEntry>();
        if (raceStartsUpdated)
            return RaceStartsStore.Normalize(starts);

        if (activeCsvText is null)
            return RaceStartsStore.Normalize(starts);

        if (!GunTimesCsv.TryParse(activeCsvText, out var guns))
            return RaceStartsStore.Normalize(starts);

        return RaceStartsStore.Normalize(ApplyGuns(starts, guns));
    }

    private static List<RaceStartEntry> ApplyGuns(
        IReadOnlyList<RaceStartEntry> starts,
        IReadOnlyList<(string Category, TimeSpan Gun)> guns)
    {
        var byCategory = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var (category, gun) in guns)
        {
            var key = category.Trim();
            if (key.Length == 0)
                continue;
            if (!byCategory.ContainsKey(key))
                order.Add(key);
            byCategory[key] = gun;
        }

        var result = new List<RaceStartEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var start in starts)
        {
            var category = (start.Category ?? string.Empty).Trim();
            if (category.Length == 0)
            {
                result.Add(start);
                continue;
            }

            if (byCategory.TryGetValue(category, out var gun))
            {
                result.Add(new RaceStartEntry
                {
                    Category = category,
                    StartTimeOfDay = start.StartTimeOfDay,
                    GunStartTimeOfDay = gun,
                    GunHistory = start.GunHistory
                });
                seen.Add(category);
                continue;
            }

            result.Add(new RaceStartEntry
            {
                Category = category,
                StartTimeOfDay = start.StartTimeOfDay,
                GunStartTimeOfDay = null,
                GunHistory = start.GunHistory
            });
        }

        foreach (var category in order)
        {
            if (seen.Contains(category))
                continue;
            var gun = byCategory[category];
            var minute = new TimeSpan((int)gun.TotalHours % 24, gun.Minutes, 0);
            result.Add(new RaceStartEntry
            {
                Category = category,
                StartTimeOfDay = minute,
                GunStartTimeOfDay = gun
            });
        }

        return result;
    }
}
