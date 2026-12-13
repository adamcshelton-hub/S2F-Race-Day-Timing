using System.Net;
using System.Net.Http;
using System.Text;
using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.Core.Tests;

public class FinishClockColorListTests
{
    [Fact]
    public async Task RefreshAsync_LoadsStaffingClocks()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"clocks":{"AB12":"MEM","7D2E":"COLOR"}}""",
                Encoding.UTF8,
                "application/json"),
        });
        using var http = new HttpClient(handler);
        var list = new FinishClockColorList(http);

        Assert.True(await list.RefreshAsync());
        Assert.Equal(FinishClockProtocol.MemChoice, list.Choices["AB12"]);
        Assert.Equal(FinishClockProtocol.Mem, FinishClockProtocol.ColorKey("7D2E", list.Choices));
        Assert.Equal(FinishClockProtocol.Mem, FinishClockProtocol.ColorKey("AB12", list.Choices));
    }

    [Fact]
    public async Task RefreshAsync_KeepsPreviousList_WhenStaffingFails()
    {
        var n = 0;
        var handler = new StubHandler(_ =>
        {
            n++;
            if (n == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"clocks":{"AB12":"MEM"}}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var http = new HttpClient(handler);
        var list = new FinishClockColorList(http);

        Assert.True(await list.RefreshAsync());
        Assert.False(await list.RefreshAsync());
        Assert.Equal(FinishClockProtocol.MemChoice, list.Choices["AB12"]);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
            _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(_respond(request));
    }
}
