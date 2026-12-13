namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// Programs a finish clock from a card time.
/// A scheduled start that is already past, or inside the 20-second programming
/// window, is refused. An official gun that has already fired is sent as the
/// elapsed time, then Start, so the LED matches that gun. Today's time only —
/// nothing rolls to tomorrow. The laptop clock is unchanged either way.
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
        string EventClock,
        bool CountingUp = false)
    {
        public FinishClockProtocol.Step[] Steps() =>
            CountingUp
                ? FinishClockProtocol.CountUp(ClockH, ClockM, ClockS)
                : FinishClockProtocol.CountDown(ClockH, ClockM, ClockS);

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

    /// <summary>
    /// Official gun (captured or typed). Still 20 seconds ahead: countdown to that gun.
    /// Already fired, or inside the programming window: count up the seconds that
    /// will have elapsed when Start is pressed. Whole seconds only — the LED has no hundredths.
    /// </summary>
    public static bool TryMatchGun(DateTime localNow, TimeSpan gunTime, out Plan? plan, out string? error)
    {
        plan = null;
        var eventLocal = RaceStartClock.TruncateToSecond(
            RaceStartClock.ResolveStartLocal(localNow, gunTime));
        var eventAt = ToUnixMs(eventLocal);
        var nowMs = ToUnixMs(localNow);
        var startAt = CeilSecond(nowMs + ProcessMs);
        var clock = eventLocal.ToString("HH:mm:ss");

        if (startAt < eventAt)
        {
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
                clock);
            error = null;
            return true;
        }

        var elapsed = (int)((startAt - eventAt) / 1000L);
        if (elapsed > MaxSeconds)
        {
            error = "This gun is more than 99:59:59 ago. The laptop clock still has it.";
            return false;
        }

        plan = new Plan(
            eventAt,
            startAt,
            elapsed / 3600,
            (elapsed % 3600) / 60,
            elapsed % 60,
            clock,
            CountingUp: true);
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

    private static long ToUnixMs(DateTime local) =>
        new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local)).ToUnixTimeMilliseconds();
}
