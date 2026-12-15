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
        var list = new FinishClockColorList(http, EmptyStore());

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
        var list = new FinishClockColorList(http, EmptyStore());

        Assert.True(await list.RefreshAsync());
        Assert.False(await list.RefreshAsync());
        Assert.Equal(FinishClockProtocol.MemChoice, list.Choices["AB12"]);
    }

    [Fact]
    public async Task Remember_KeepsTheCommand_AndPostsIt()
    {
        string? body = null;
        var posts = 0;
        var handler = new StubHandler(async (request, cancel) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                body = await request.Content!.ReadAsStringAsync(cancel);
                return posts == 1
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"clocks":{"AB12":"MEM"}}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });
        var path = EmptyStore();
        using var http = new HttpClient(handler);
        var list = new FinishClockColorList(http, path);
        Assert.True(await list.RefreshAsync());
        Assert.True(list.Remember("cd34", FinishClockProtocol.ColorChoice));
        await list.WhenPosted;

        Assert.Equal(FinishClockProtocol.Color, FinishClockProtocol.ColorKey("CD34", list.Choices));
        Assert.Equal(FinishClockProtocol.Mem, FinishClockProtocol.ColorKey("AB12", list.Choices));
        Assert.False(FinishClockProtocol.NeedsColorSetup("CD34", list.Choices));
        Assert.Contains("CD34", body);
        Assert.Contains("COLOR", body);
        Assert.Equal(1, posts);

        await list.FlushAsync();
        Assert.Equal(2, posts);

        var again = new FinishClockColorList(http, path);
        Assert.Equal(FinishClockProtocol.Color, FinishClockProtocol.ColorKey("CD34", again.Choices));
    }

    private static string EmptyStore() =>
        Path.Combine(Path.GetTempPath(), "s2f-color-" + Guid.NewGuid().ToString("N") + ".json");

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request)))
        {
        }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) =>
            _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            _respond(request, cancellationToken);
    }
}
