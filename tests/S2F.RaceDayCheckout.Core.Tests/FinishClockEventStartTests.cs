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
    public void AGunThatAlreadyFiredCountsUpTheElapsedTime()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        var gun = new TimeSpan(9, 50, 0);
        Assert.True(FinishClockEventStart.TryMatchGun(now, gun, out var plan, out _));
        Assert.NotNull(plan);
        Assert.True(plan!.CountingUp);
        Assert.Equal("00:10:10", plan.Display);
        Assert.Equal("09:50:00", plan.EventClock);
        Assert.Equal(9, plan.Steps().Length);
        Assert.Equal(FinishClockProtocol.Up, plan.Steps()[0].Key);
        Assert.DoesNotContain(plan.Steps(), step => step.Key == FinishClockProtocol.Start);
        Assert.DoesNotContain(plan.Steps(), step => step.Key == FinishClockProtocol.Down);
    }

    [Fact]
    public void AFutureGunStillCountsDownToThatGun()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        var gun = new TimeSpan(0, 10, 30, 15);
        Assert.True(FinishClockEventStart.TryMatchGun(now, gun, out var plan, out _));
        Assert.NotNull(plan);
        Assert.False(plan!.CountingUp);
        Assert.Equal("00:29:55", plan.Display);
        Assert.Equal("10:30:15", plan.EventClock);
        Assert.Equal(18, plan.Steps().Length);
    }

    [Fact]
    public void AGunFifteenSecondsAheadStartsWhenTheGunFires()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        Assert.True(FinishClockEventStart.TryMatchGun(now, new TimeSpan(10, 0, 15), out var plan, out _));
        Assert.True(plan!.CountingUp);
        Assert.Equal("00:00:00", plan.Display);
    }

    [Fact]
    public void AGunInsideTheWindowCountsUpInsteadOfRefusing()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        var gun = new TimeSpan(10, 0, 10);
        Assert.True(FinishClockEventStart.TryMatchGun(now, gun, out var plan, out _));
        Assert.NotNull(plan);
        Assert.True(plan!.CountingUp);
        Assert.Equal("00:00:00", plan.Display);
    }

    [Fact]
    public void GunHundredthsAreDroppedToTheWholeSecondTheLedShows()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        var gun = new TimeSpan(0, 9, 50, 0, 800);
        Assert.True(FinishClockEventStart.TryMatchGun(now, gun, out var plan, out _));
        Assert.Equal("09:50:00", plan!.EventClock);
        Assert.Equal("00:10:10", plan.Display);
    }

    [Fact]
    public void APassedGunDoesNotRollToTomorrow()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        Assert.True(FinishClockEventStart.TryMatchGun(now, new TimeSpan(9, 0, 0), out var plan, out _));
        Assert.True(plan!.CountingUp);
        Assert.Equal("01:00:10", plan.Display);
        Assert.Equal("09:00:00", plan.EventClock);
    }

    [Fact]
    public void ServiceStartCountsDownToALaterTimeToday()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        var choice = FinishClockEventStart.ServiceStart(now, 11, 0, 0);
        Assert.NotNull(choice.CountDown);
        Assert.False(choice.CountDown!.CountingUp);
        Assert.Equal("00:59:40", choice.CountDown.Display);
        Assert.Equal("11:00:00", choice.CountDown.EventClock);
        Assert.NotNull(choice.CountUp);
        Assert.True(choice.CountUp!.CountingUp);
        Assert.Equal("23:00:10", choice.CountUp.Display);
    }

    [Fact]
    public void ServiceStartRollsAPassedTimeToTomorrowForCountDown()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        var choice = FinishClockEventStart.ServiceStart(now, 9, 0, 0);
        Assert.NotNull(choice.CountDown);
        Assert.Equal("22:59:40", choice.CountDown!.Display);
        Assert.Equal("09:00:00", choice.CountDown.EventClock);
        Assert.NotNull(choice.CountUp);
        Assert.Equal("01:00:10", choice.CountUp!.Display);
    }

    [Fact]
    public void ServiceStartRefusesACountdownInsideTheWindow()
    {
        var now = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Local);
        var choice = FinishClockEventStart.ServiceStart(now, 10, 0, 10);
        Assert.Null(choice.CountDown);
        Assert.Contains("20 seconds", choice.Message);
        Assert.NotNull(choice.CountUp);
        Assert.Equal("00:00:00", choice.CountUp!.Display);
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
