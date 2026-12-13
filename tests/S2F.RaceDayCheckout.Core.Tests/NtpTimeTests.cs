using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.Core.Tests;

public class NtpTimeTests
{
    [Fact]
    public void OffsetUsesTheRoundTripMidpoint()
    {
        var t0 = new DateTimeOffset(2026, 6, 15, 15, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMilliseconds(100);
        var t2 = t0.AddMilliseconds(110);
        var t3 = t0.AddMilliseconds(200);
        Assert.True(NtpTime.TryOffset(t0, t1, t2, t3, out var offset, out var delay));
        Assert.Equal(TimeSpan.FromMilliseconds(5), offset);
        Assert.Equal(TimeSpan.FromMilliseconds(190), delay);
    }

    [Fact]
    public void ASlowReplyIsRejected()
    {
        var t0 = new DateTimeOffset(2026, 6, 15, 15, 0, 0, TimeSpan.Zero);
        var t3 = t0.AddSeconds(2);
        Assert.False(NtpTime.TryOffset(t0, t0.AddMilliseconds(100), t0.AddMilliseconds(110), t3, out _, out _));
    }

    [Fact]
    public void ReplyMustEchoTheRequestAndBeAServerPacket()
    {
        var sent = new DateTimeOffset(2026, 6, 15, 15, 0, 0, TimeSpan.Zero);
        var request = NtpTime.CreateRequest(sent);
        var response = new byte[48];
        response[0] = 0x24;
        response[1] = 1;
        request.AsSpan(40, 8).CopyTo(response.AsSpan(24, 8));
        var server = NtpTime.CreateRequest(sent.AddMilliseconds(50));
        server.AsSpan(40, 8).CopyTo(response.AsSpan(32, 8));
        server.AsSpan(40, 8).CopyTo(response.AsSpan(40, 8));

        var received = sent.AddMilliseconds(80);
        Assert.True(NtpTime.TryReadOffset(request, response, sent, received, out _, out _));

        response[0] = 0x23;
        Assert.False(NtpTime.TryReadOffset(request, response, sent, received, out _, out _));
    }
}
