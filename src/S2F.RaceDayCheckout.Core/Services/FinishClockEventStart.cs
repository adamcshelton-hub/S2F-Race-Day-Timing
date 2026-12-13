namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// Programs a finish clock so it hits zero at a race start already on a clock card.
/// Uses today's start only. A start that is already past, or inside the 20-second
/// programming window, is refused. The laptop clock is unchanged either way.
/// </summary>
public static class FinishClockEventStart
{
    public const long ProcessMs = 20_000;
    private const int MaxSeconds = 99 * 3600 + 59 * 60 + 59;

    public sealed record Plan(
        long EventAtMs,
        long StartAtMs,
        int ClockH,
        int ClockM,
        int ClockS,
        string EventClock)
    {
        public FinishClockProtocol.Step[] Steps() =>
            FinishClockProtocol.CountDown(ClockH, ClockM, ClockS);

        public string Display =>
            $"{ClockH:00}:{ClockM:00}:{ClockS:00}";
    }

    public static bool TryCountdownTo(DateTime localNow, TimeSpan startTime, out Plan? plan, out string? error)
    {
        plan = null;
        var eventLocal = RaceStartClock.ResolveStartLocal(localNow, startTime);
        var eventAt = new DateTimeOffset(DateTime.SpecifyKind(eventLocal, DateTimeKind.Local)).ToUnixTimeMilliseconds();
        var nowMs = new DateTimeOffset(DateTime.SpecifyKind(localNow, DateTimeKind.Local)).ToUnixTimeMilliseconds();
        var startAt = CeilSecond(nowMs + ProcessMs);
        if (startAt >= eventAt)
        {
            error = "Need at least 20 seconds before that start. The laptop clock still has it.";
            return false;
        }

        var remain = (int)((eventAt - startAt) / 1000L);
        if (remain > MaxSeconds)
        {
            error = "Countdown only goes to 99:59:59. The laptop clock still has it.";
            return false;
        }

        plan = new Plan(
            eventAt,
            startAt,
            remain / 3600,
            (remain % 3600) / 60,
            remain % 60,
            eventLocal.ToString("HH:mm:ss"));
        error = null;
        return true;
    }

    public static bool TooLate(long nowMs, long startAtMs) => nowMs > startAtMs + 250;

    public static int SecondsLeft(long nowMs, long startAtMs) =>
        (int)Math.Max(0, startAtMs - nowMs) / 1000;

    public static string FormatLead(int seconds) =>
        $"{seconds / 60}:{seconds % 60:00}";

    /// <summary>
    /// Last slice before Start is a spin, so a timer tick does not send the key late.
    /// </summary>
    public const int StartAlignWindowMs = 40;

    /// <summary>
    /// How long to <c>Task.Delay</c> before Start. 0 means spin until <paramref name="startAtMs"/>.
    /// </summary>
    public static int CoarseWaitMs(long nowMs, long startAtMs)
    {
        var left = startAtMs - nowMs;
        if (left <= StartAlignWindowMs)
            return 0;
        var delay = (int)Math.Min(250, left - StartAlignWindowMs);
        return Math.Max(1, delay);
    }

    private static long CeilSecond(long ms) => ((ms + 999L) / 1000L) * 1000L;
}
