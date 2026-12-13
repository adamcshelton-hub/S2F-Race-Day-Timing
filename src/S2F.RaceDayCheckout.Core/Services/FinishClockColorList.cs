namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// Color command per clock from staffing. Confirmed clocks still win in <see cref="FinishClockProtocol.ColorKey"/>.
/// </summary>
public sealed class FinishClockColorList
{
    public const string DefaultUrl = "https://staffing.s2fevents.com/api/clock-reports";

    private readonly HttpClient _http;
    private IReadOnlyDictionary<string, string> _choices =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public FinishClockColorList(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public IReadOnlyDictionary<string, string> Choices => _choices;

    public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await _http.GetAsync(DefaultUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return false;
            var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = FinishClockProtocol.ParseColorListJson(raw);
            if (parsed.Count == 0)
                return false;
            _choices = parsed;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}
