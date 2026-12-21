using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.Core.Tests;

public class GunTimeConfirmTests
{
    [Fact]
    public void CaptureNeedsConfirm_EmptyField_IsFalse()
    {
        Assert.False(GunTimeConfirm.CaptureNeedsConfirm(false, "", "", "", ""));
        Assert.False(GunTimeConfirm.CaptureNeedsConfirm(false, null, null, null, null));
    }

    [Fact]
    public void CaptureNeedsConfirm_StoredGun_IsTrue()
    {
        Assert.True(GunTimeConfirm.CaptureNeedsConfirm(true, "08", "00", "00", "00"));
        Assert.True(GunTimeConfirm.CaptureNeedsConfirm(true, "", "", "", ""));
    }

    [Theory]
    [InlineData("08", "", "", "")]
    [InlineData("", "00", "", "")]
    [InlineData("", "", "17", "")]
    [InlineData("", "", "", "12")]
    public void CaptureNeedsConfirm_TypedDigits_IsTrue(
        string hour, string minute, string second, string fraction)
    {
        Assert.True(GunTimeConfirm.CaptureNeedsConfirm(false, hour, minute, second, fraction));
    }

    [Fact]
    public void CaptureMessage_AsksToChangeToNewTime()
    {
        Assert.Equal(
            "Change the current gun time to 08:12:03.40?",
            GunTimeConfirm.CaptureMessage("08:12:03.40"));
    }

    [Fact]
    public void HistoryMessage_AsksToUseThatTime()
    {
        Assert.Equal(
            "Use 08:00:00.00 as the official gun time for this clock?",
            GunTimeConfirm.HistoryMessage("08:00:00.00"));
    }
}
