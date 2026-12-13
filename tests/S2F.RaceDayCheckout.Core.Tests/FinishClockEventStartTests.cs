using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.Core.Tests;

public class FinishClockEventStartTests
{
    [Fact]
    public void CountdownUsesTheCardStart_AndDoesNotPressStartInTheProgram()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        Assert.True(FinishClockEventStart.TryCountdownTo(now, new TimeSpan(11, 0, 0), out var plan, out _));
        Assert.NotNull(plan);
        Assert.Equal("00:59:40", plan!.Display);
        Assert.Equal("11:00:00", plan.EventClock);
        Assert.Equal(18, plan.Steps().Length);
        Assert.DoesNotContain(plan.Steps(), step => step.Key == FinishClockProtocol.Start);
    }

    [Fact]
    public void StartInsideTheProgrammingWindowStaysOnTheLaptop()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        Assert.False(FinishClockEventStart.TryCountdownTo(now, new TimeSpan(10, 0, 10), out _, out var error));
        Assert.Contains("20 seconds", error);
    }

    [Fact]
    public void AStartThatAlreadyPassedDoesNotRollToTomorrow()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        Assert.False(FinishClockEventStart.TryCountdownTo(now, new TimeSpan(9, 0, 0), out _, out var error));
        Assert.Contains("20 seconds", error);
    }

    [Fact]
    public void CoarseWaitLeavesTheLastSliceForASpin()
    {
        var start = 1_000_000L;
        Assert.Equal(250, FinishClockEventStart.CoarseWaitMs(start - 10_000, start));
        Assert.Equal(1, FinishClockEventStart.CoarseWaitMs(start - (FinishClockEventStart.StartAlignWindowMs + 1), start));
        Assert.Equal(0, FinishClockEventStart.CoarseWaitMs(start - FinishClockEventStart.StartAlignWindowMs, start));
        Assert.Equal(0, FinishClockEventStart.CoarseWaitMs(start - 10, start));
        Assert.Equal(0, FinishClockEventStart.CoarseWaitMs(start + 5, start));
    }

    [Fact]
    public void TwentyFourHundredIsTonightsMidnight()
    {
        var now = new DateTime(2026, 6, 15, 23, 50, 0, DateTimeKind.Local);
        Assert.True(FinishClockEventStart.TryCountdownTo(now, new TimeSpan(24, 0, 0), out var plan, out _));
        Assert.Equal("00:00:00", plan!.EventClock);
        Assert.Equal("00:09:40", plan.Display);
    }
}
