using S2F.RaceDayCheckout.Core.Models;

namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// Per-clock gun history stored on <c>race-starts.json</c>. Capped so the live upload stays small.
/// </summary>
public static class GunTimeHistory
{
    public const int MaxPerClock = 20;

    public static IReadOnlyList<GunTimeRevision>? Normalize(IEnumerable<GunTimeRevision>? items)
    {
        if (items is null)
            return null;

        var list = new List<GunTimeRevision>();
        foreach (var item in items)
        {
            if (item is null || item.At == default)
                continue;
            var gun = item.GunStartTimeOfDay is { } raw ? StripToCentisecond(raw) : (TimeSpan?)null;
            if (!item.Cleared && gun is null)
                continue;
            list.Add(new GunTimeRevision
            {
                At = item.At,
                GunStartTimeOfDay = gun,
                Cleared = item.Cleared
            });
        }

        if (list.Count == 0)
            return null;

        list.Sort(static (a, b) => b.At.CompareTo(a.At));
        if (list.Count > MaxPerClock)
            list.RemoveRange(MaxPerClock, list.Count - MaxPerClock);
        return list;
    }

    public static IReadOnlyList<GunTimeRevision> Prepend(
        IReadOnlyList<GunTimeRevision>? existing,
        GunTimeRevision item)
    {
        var combined = new List<GunTimeRevision> { item };
        if (existing is not null)
            combined.AddRange(existing);
        return Normalize(combined) ?? Array.Empty<GunTimeRevision>();
    }

    private static TimeSpan StripToCentisecond(TimeSpan tod)
    {
        var hours = (int)tod.TotalHours;
        if (hours is < 0 or > 23)
            hours = Math.Clamp(hours, 0, 23);
        var minutes = Math.Clamp(tod.Minutes, 0, 59);
        var seconds = Math.Clamp(tod.Seconds, 0, 59);
        var ms = Math.Clamp((tod.Milliseconds / 10) * 10, 0, 990);
        return new TimeSpan(0, hours, minutes, seconds, ms);
    }
}
