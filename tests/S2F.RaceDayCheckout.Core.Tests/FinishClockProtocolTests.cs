using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.Core.Tests;

public class FinishClockProtocolTests
{
    [Fact]
    public void Frame_UsesLiveHeader_AndStartIsNotBrightness()
    {
        Assert.Equal(new byte[] { 0x48, 0x4B, 0x28, 0x04 }, FinishClockProtocol.Frame(FinishClockProtocol.Power));
        Assert.Equal(new byte[] { 0x48, 0x4B, 0xA0, 0x04 }, FinishClockProtocol.Frame(FinishClockProtocol.Start));
        Assert.Equal(new byte[] { 0x48, 0x4B, 0x60, 0x04 }, FinishClockProtocol.Frame(FinishClockProtocol.Stop));
        Assert.Equal(new byte[] { 0x48, 0x4B, 0x50, 0x04 }, FinishClockProtocol.Frame(FinishClockProtocol.Brightness));
    }

    [Theory]
    [InlineData("EF8B", true)]
    [InlineData("ef8b", true)]
    [InlineData("RaceEF8B", true)]
    [InlineData("raceef8b", true)]
    [InlineData("EF8B\r", true)]
    [InlineData("EF8", false)]
    [InlineData("EF8B1", false)]
    [InlineData("AirPods", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsClockName_KeepsFourHexOrRacePrefix(string? name, bool clock)
    {
        Assert.Equal(clock, FinishClockProtocol.IsClockName(name));
    }

    [Fact]
    public void CountDown_ClearsUpModeThenProgramsTheDisplay_AndDoesNotStart()
    {
        var steps = FinishClockProtocol.CountDown(0, 0, 20);
        Assert.Equal(18, steps.Length);
        Assert.Equal(FinishClockProtocol.Up, steps[0].Key);
        Assert.Equal(FinishClockProtocol.Enter, steps[8].Key);
        Assert.Equal(FinishClockProtocol.Down, steps[9].Key);
        Assert.Equal(FinishClockProtocol.Enter, steps[^1].Key);
        Assert.DoesNotContain(steps, step => step.Key == FinishClockProtocol.Start);
        Assert.Equal(0xF8, steps[15].Key);
        Assert.Equal(0xAA, steps[16].Key);
    }

    [Fact]
    public void CountUp_IsNineKeysEndingAtEnter()
    {
        var steps = FinishClockProtocol.CountUp(0, 0, 5);
        Assert.Equal(9, steps.Length);
        Assert.Equal(FinishClockProtocol.Up, steps[0].Key);
        Assert.Equal(FinishClockProtocol.Enter, steps[^1].Key);
        Assert.Equal(0x88, steps[7].Key);
    }

    [Theory]
    [InlineData("", 59, 0, true)]
    [InlineData("5", 59, 5, true)]
    [InlineData("05", 59, 5, true)]
    [InlineData("99", 99, 99, true)]
    [InlineData("60", 59, 0, false)]
    [InlineData("100", 99, 0, false)]
    public void TryParsePart_AcceptsEmptyAndTwoDigits(string raw, int max, int value, bool ok)
    {
        Assert.Equal(ok, FinishClockProtocol.TryParsePart(raw, max, out var parsed, out _));
        Assert.Equal(value, parsed);
    }

    [Fact]
    public void IsAck_IsALeading04()
    {
        Assert.True(FinishClockProtocol.IsAck([0x04]));
        Assert.True(FinishClockProtocol.IsAck([0x04, 0x00]));
        Assert.False(FinishClockProtocol.IsAck([]));
        Assert.False(FinishClockProtocol.IsAck([0x48, 0x4B]));
    }
}
