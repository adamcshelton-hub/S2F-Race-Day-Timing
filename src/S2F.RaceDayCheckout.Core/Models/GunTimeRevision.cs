namespace S2F.RaceDayCheckout.Core.Models;

/// <summary>
/// One capture, typed save, or delete on a start clock.
/// Newest stays first. Not written to <c>guntimes.csv</c>.
/// </summary>
public sealed class GunTimeRevision
{
    /// <summary>Local moment the gun was set or deleted.</summary>
    public DateTimeOffset At { get; init; }

    /// <summary>Gun time of day. On a delete, the time that was removed.</summary>
    public TimeSpan? GunStartTimeOfDay { get; init; }

    /// <summary>True when this row is a delete, not a new gun.</summary>
    public bool Cleared { get; init; }
}
