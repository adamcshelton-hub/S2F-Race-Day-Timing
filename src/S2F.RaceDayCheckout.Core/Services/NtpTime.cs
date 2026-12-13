using System.Buffers.Binary;

namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// SNTP request bytes and the offset from a reply. No socket. 2036 is the 32-bit NTP era roll.
/// </summary>
public static class NtpTime
{
    public const int PacketLength = 48;
    public static readonly DateTime Epoch = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A round trip longer than this is not a correction we trust.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(1500);

    public static byte[] CreateRequest(DateTimeOffset sentUtc)
    {
        var packet = new byte[PacketLength];
        packet[0] = 0x23;
        WriteTimestamp(packet, 40, sentUtc);
        return packet;
    }

    public static bool TryReadOffset(
        ReadOnlySpan<byte> request,
        ReadOnlySpan<byte> response,
        DateTimeOffset sentUtc,
        DateTimeOffset receivedUtc,
        out TimeSpan offset,
        out TimeSpan delay)
    {
        offset = default;
        delay = default;
        if (request.Length < PacketLength || response.Length < PacketLength)
            return false;

        var leap = response[0] >> 6;
        var mode = response[0] & 0x7;
        var stratum = response[1];
        if (leap == 3 || mode != 4 || stratum is 0 or > 15)
            return false;
        if (!request.Slice(40, 8).SequenceEqual(response.Slice(24, 8)))
            return false;

        var serverRx = ReadTimestamp(response, 32);
        var serverTx = ReadTimestamp(response, 40);
        if (serverRx is null || serverTx is null)
            return false;

        return TryOffset(sentUtc, serverRx.Value, serverTx.Value, receivedUtc, out offset, out delay);
    }

    public static bool TryOffset(
        DateTimeOffset sentUtc,
        DateTimeOffset serverRx,
        DateTimeOffset serverTx,
        DateTimeOffset receivedUtc,
        out TimeSpan offset,
        out TimeSpan delay)
    {
        offset = default;
        delay = (receivedUtc - sentUtc) - (serverTx - serverRx);
        if (delay < TimeSpan.Zero || delay > MaxDelay)
            return false;

        offset = TimeSpan.FromTicks(
            ((serverRx - sentUtc).Ticks + (serverTx - receivedUtc).Ticks) / 2);
        return true;
    }

    private static void WriteTimestamp(Span<byte> packet, int offset, DateTimeOffset utc)
    {
        var elapsed = utc.UtcDateTime - Epoch;
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;
        var whole = (uint)(elapsed.Ticks / TimeSpan.TicksPerSecond);
        var fracTicks = elapsed.Ticks % TimeSpan.TicksPerSecond;
        var fraction = (uint)((fracTicks * 0x1_0000_0000L) / TimeSpan.TicksPerSecond);
        BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(offset, 4), whole);
        BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(offset + 4, 4), fraction);
    }

    private static DateTimeOffset? ReadTimestamp(ReadOnlySpan<byte> packet, int offset)
    {
        var whole = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset, 4));
        var fraction = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset + 4, 4));
        if (whole == 0 && fraction == 0)
            return null;
        var ticks = (long)whole * TimeSpan.TicksPerSecond
            + ((long)fraction * TimeSpan.TicksPerSecond) / 0x1_0000_0000L;
        return new DateTimeOffset(Epoch.AddTicks(ticks), TimeSpan.Zero);
    }
}
