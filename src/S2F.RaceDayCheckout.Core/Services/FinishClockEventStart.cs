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
    /// <summary>Count up sends half the keys, so Start waits half as long.</summary>
    public const long CountUpMs = 10_000;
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
    /// Already fired, or inside that window: count up. Start waits 10 seconds, or
    /// until the gun if that is later. Whole seconds only — the LED has no hundredths.
    /// </summary>
    public static bool TryMatchGun(DateTime localNow, TimeSpan gunTime, out Plan? plan, out string? error)
    {
        plan = null;
        var eventLocal = RaceStartClock.TruncateToSecond(
            RaceStartClock.ResolveStartLocal(localNow, gunTime));
        var eventAt = ToUnixMs(eventLocal);
        var nowMs = ToUnixMs(localNow);
        var countdownAt = CeilSecond(nowMs + ProcessMs);
        var clock = eventLocal.ToString("HH:mm:ss");

        if (countdownAt < eventAt)
        {
            var remain = (int)((eventAt - countdownAt) / 1000L);
            if (remain > MaxSeconds)
            {
                error = "Countdown only goes to 99:59:59. The laptop clock still has it.";
                return false;
            }

            plan = new Plan(
                eventAt,
                countdownAt,
                remain / 3600,
                (remain % 3600) / 60,
                remain % 60,
                clock);
            error = null;
            return true;
        }

        var startAt = CeilSecond(nowMs + CountUpMs);
        if (startAt < eventAt)
            startAt = eventAt;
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

    /// <summary>
    /// Spin the last few milliseconds so Start is sent on the laptop second, not a timer tick later.
    /// </summary>
    public static async Task AlignStartAsync(long startAtMs, CancellationToken token)
    {
        var anchorMs = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Task.Run(() =>
        {
            while (anchorMs + watch.ElapsedMilliseconds < startAtMs)
            {
                token.ThrowIfCancellationRequested();
                Thread.SpinWait(64);
            }
        }, token);
    }

    /// <summary>
    /// Free-standing clock tool, same choice as the phone clock app.
    /// Count down uses the next time that clock time is still ahead, including tomorrow.
    /// Count up uses the latest time that clock time has already passed, including yesterday.
    /// A start inside the 20-second window is not a countdown. The event cards do not use this.
    /// </summary>
    public static ServiceStartChoice ServiceStart(DateTime localNow, int hours, int minutes, int seconds)
    {
        var clock = $"{hours:00}:{minutes:00}:{seconds:00}";
        var down = Direction(localNow, hours, minutes, seconds, clock, countingUp: false);
        var up = Direction(localNow, hours, minutes, seconds, clock, countingUp: true);
        var message = "The clock will be set from this laptop's time. Count down starts in 20 seconds. Count up starts in 10 seconds. Event at "
            + clock + ". " + down.Line + " " + up.Line;
        return new ServiceStartChoice(down.Plan, up.Plan, message);
    }

    public sealed record ServiceStartChoice(Plan? CountDown, Plan? CountUp, string Message);

    private readonly record struct DirectionResult(Plan? Plan, string Line);

    private static DirectionResult Direction(
        DateTime localNow,
        int hours,
        int minutes,
        int seconds,
        string clock,
        bool countingUp)
    {
        var nowMs = ToUnixMs(localNow);
        var today = TodayAtMs(localNow, hours, minutes, seconds);
        if (!countingUp)
        {
            var countdownStart = CeilSecond(nowMs + ProcessMs);
            if (today > nowMs && countdownStart >= today)
                return new DirectionResult(null, "Need at least 20 seconds before that start.");
            var eventAt = today > countdownStart ? today : ShiftDayMs(today, 1);
            if (countdownStart >= eventAt)
                return new DirectionResult(null, "Need at least 20 seconds before that start.");
            var remain = (int)((eventAt - countdownStart) / 1000L);
            if (remain > MaxSeconds)
                return new DirectionResult(null, "Countdown only goes to 99:59:59.");
            var plan = Parts(eventAt, countdownStart, remain, clock, countingUp: false);
            return new DirectionResult(plan, "Count Down " + plan.Display + ".");
        }

        var leadAt = CeilSecond(nowMs + CountUpMs);
        var countdownAt = CeilSecond(nowMs + ProcessMs);
        long upAt;
        long startAt;
        if (today <= leadAt)
        {
            upAt = today;
            startAt = leadAt;
        }
        else if (today <= countdownAt)
        {
            upAt = today;
            startAt = today;
        }
        else
        {
            upAt = ShiftDayMs(today, -1);
            startAt = leadAt;
        }
        var elapsed = (int)((startAt - upAt) / 1000L);
        if (elapsed < 0 || elapsed > MaxSeconds)
            return new DirectionResult(null, "Count up only goes to 99:59:59.");
        var up = Parts(upAt, startAt, elapsed, clock, countingUp: true);
        return new DirectionResult(up, "Count Up " + up.Display + ".");
    }

    private static Plan Parts(long eventAt, long startAt, int seconds, string clock, bool countingUp) =>
        new(eventAt, startAt, seconds / 3600, (seconds % 3600) / 60, seconds % 60, clock, countingUp);

    private static long TodayAtMs(DateTime localNow, int hours, int minutes, int seconds)
    {
        var at = localNow.Date.AddHours(hours).AddMinutes(minutes).AddSeconds(seconds);
        return ToUnixMs(at);
    }

    private static long ShiftDayMs(long ms, int days) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().AddDays(days).ToUnixTimeMilliseconds();

    private static long CeilSecond(long ms) => ((ms + 999L) / 1000L) * 1000L;

    private static long ToUnixMs(DateTime local) =>
        new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local)).ToUnixTimeMilliseconds();
}
