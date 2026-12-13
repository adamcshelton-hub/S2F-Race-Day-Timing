using System.Net;
using System.Net.Sockets;

namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// One-shot SNTP query. Short timeouts so a hotspot that blocks UDP 123 falls through to HTTPS Date.
/// </summary>
public static class NtpTimeProbe
{
    public static readonly string[] Hosts = ["time.cloudflare.com", "time.windows.com"];

    private static readonly TimeSpan DnsBudget = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan ReplyBudget = TimeSpan.FromMilliseconds(900);

    public static async Task<HttpDateProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMilliseconds(1200));
        var pending = Hosts.Select(host => QueryAsync(host, budget.Token)).ToList();
        string? last = null;
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            HttpDateProbeResult one;
            try
            {
                one = await done.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                continue;
            }

            if (one.Success)
            {
                budget.Cancel();
                return one;
            }

            last = one.Detail;
        }

        return new HttpDateProbeResult(false, null, null, last ?? "NTP did not answer.", Precise: true);
    }

    private static async Task<HttpDateProbeResult> QueryAsync(string host, CancellationToken cancellationToken)
    {
        IPAddress? ip;
        try
        {
            using var dns = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dns.CancelAfter(DnsBudget);
            var addresses = await Dns.GetHostAddressesAsync(host, dns.Token).ConfigureAwait(false);
            ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fail(host, "DNS timed out");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(host, ex.Message);
        }

        if (ip is null)
            return Fail(host, "no address");

        try
        {
            using var socket = new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            var endpoint = new IPEndPoint(ip, 123);
            var sentUtc = DateTimeOffset.UtcNow;
            var request = NtpTime.CreateRequest(sentUtc);
            await socket.SendToAsync(request, SocketFlags.None, endpoint, cancellationToken).ConfigureAwait(false);

            using var reply = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            reply.CancelAfter(ReplyBudget);
            var buffer = new byte[96];
            var read = await socket.ReceiveAsync(buffer, SocketFlags.None, reply.Token).ConfigureAwait(false);
            var receivedUtc = DateTimeOffset.UtcNow;
            if (!NtpTime.TryReadOffset(request, buffer.AsSpan(0, read), sentUtc, receivedUtc, out var offset, out var delay))
                return Fail(host, "reply was not usable");

            var reference = receivedUtc + offset;
            return new HttpDateProbeResult(
                true,
                reference,
                offset.Duration(),
                "NTP " + host + " delay " + (int)delay.TotalMilliseconds + "ms",
                Precise: true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fail(host, "timed out");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(host, ex.Message);
        }
    }

    private static HttpDateProbeResult Fail(string host, string detail) =>
        new(false, null, null, "NTP " + host + " " + detail, Precise: true);
}
