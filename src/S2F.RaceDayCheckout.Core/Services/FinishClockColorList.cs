using System.Net.Http.Json;
using System.Text.Json;

namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// Color command per clock. Staffing is the shared list. A command confirmed on
/// this laptop is kept locally and posted, and it wins over staffing until the
/// built-in confirmed clocks in <see cref="FinishClockProtocol.ColorKey"/>.
/// </summary>
public sealed class FinishClockColorList
{
    public const string DefaultUrl = "https://staffing.s2fevents.com/api/clock-reports";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly HttpClient _http;
    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, string> _remote = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _local = new(StringComparer.OrdinalIgnoreCase);
    private List<ColorReport> _pending = new();
    private bool _flushQueued;
    private Task _flush = Task.CompletedTask;

    public FinishClockColorList(HttpClient? http = null, string? storePath = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _path = storePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "S2FRaceDayCheckout",
            "color-keys.json");
        Load();
        Apply();
        if (_pending.Count > 0)
        {
            _flushQueued = true;
            _flush = FlushAsync();
        }
    }

    public IReadOnlyDictionary<string, string> Choices { get; private set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The staffing post started by the latest save. Already done when nothing is waiting.</summary>
    public Task WhenPosted => _flush;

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
            lock (_gate)
            {
                _remote = new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
                Apply();
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Save a command the display kept cycling, then post it to staffing.</summary>
    public bool Remember(string clockId, string choice)
    {
        var id = clockId.Trim().ToUpperInvariant();
        var command = choice.Trim().ToUpperInvariant();
        if (id.Length != 4
            || (command != FinishClockProtocol.ColorChoice && command != FinishClockProtocol.MemChoice))
            return false;

        var start = false;
        lock (_gate)
        {
            _local[id] = command;
            _pending.Add(new ColorReport(id, command, DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")));
            Apply();
            Save();
            if (!_flushQueued)
            {
                _flushQueued = true;
                start = true;
            }
        }

        if (start)
            _flush = FlushAsync();
        return true;
    }

    public async Task FlushAsync()
    {
        while (true)
        {
            List<ColorReport> snapshot;
            lock (_gate)
            {
                snapshot = _pending.ToList();
                if (snapshot.Count == 0)
                {
                    _flushQueued = false;
                    return;
                }
            }

            var failed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var report in snapshot)
            {
                if (!await PostAsync(report).ConfigureAwait(false))
                    failed.Add(ReportKey(report));
            }

            lock (_gate)
            {
                var snapshotKeys = snapshot.Select(ReportKey).ToHashSet(StringComparer.Ordinal);
                _pending = _pending.Where(report =>
                {
                    var key = ReportKey(report);
                    return failed.Contains(key) || !snapshotKeys.Contains(key);
                }).ToList();
                Save();
                var hasNew = _pending.Any(report => !snapshotKeys.Contains(ReportKey(report)));
                if (!hasNew)
                {
                    _flushQueued = false;
                    return;
                }
            }
        }
    }

    private async Task<bool> PostAsync(ColorReport report)
    {
        try
        {
            using var response = await _http.PostAsJsonAsync(DefaultUrl, report, Json).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private void Apply() =>
        Choices = FinishClockProtocol.MergeColorChoices(_remote, _local);

    private void Load()
    {
        if (!File.Exists(_path))
            return;
        try
        {
            var raw = File.ReadAllText(_path);
            var stored = JsonSerializer.Deserialize<StoreFile>(raw, Json);
            if (stored is null)
                return;
            _local = new Dictionary<string, string>(
                FinishClockProtocol.MergeColorChoices(null, stored.Choices),
                StringComparer.OrdinalIgnoreCase);
            _pending = stored.Pending ?? new List<ColorReport>();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _local = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _pending = new List<ColorReport>();
        }
    }

    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var stored = new StoreFile
            {
                Choices = new Dictionary<string, string>(_local, StringComparer.OrdinalIgnoreCase),
                Pending = _pending.ToList()
            };
            File.WriteAllText(_path, JsonSerializer.Serialize(stored, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string ReportKey(ColorReport report) =>
        report.ClockId + "|" + report.Command + "|" + report.TestedAt;

    private sealed class StoreFile
    {
        public Dictionary<string, string> Choices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<ColorReport> Pending { get; set; } = new();
    }

    private sealed record ColorReport(string ClockId, string Command, string TestedAt);
}
