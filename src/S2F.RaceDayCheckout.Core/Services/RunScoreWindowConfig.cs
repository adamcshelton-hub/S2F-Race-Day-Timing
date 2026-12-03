using System.Text.Json;
using System.Text.Json.Nodes;

namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// Per-race Browse options RunScore stores in <c>RUNSCORE\window_config.json</c>.
/// <c>keep_time_fields_on_swap</c> starts off. When it is on, <c>@swap</c> keeps
/// Time Fields on the original bib. Window sizes in the same file are left alone.
/// </summary>
public static class RunScoreWindowConfig
{
    public const string FileName = "window_config.json";
    public const string BrowseWindowProperty = "browse_window";
    public const string KeepTimeFieldsOnSwapProperty = "keep_time_fields_on_swap";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// Set <c>browse_window.keep_time_fields_on_swap</c> to true under
    /// <paramref name="runScoreDirectory"/>. A missing file gets only that flag.
    /// Returns false when the file was already set or could not be updated.
    /// </summary>
    public static bool EnsureKeepTimeFieldsOnSwap(string runScoreDirectory)
    {
        if (string.IsNullOrWhiteSpace(runScoreDirectory) || !Directory.Exists(runScoreDirectory))
            return false;

        var path = Path.Combine(runScoreDirectory, FileName);
        try
        {
            if (!File.Exists(path))
            {
                var created = new JsonObject
                {
                    [BrowseWindowProperty] = new JsonObject
                    {
                        [KeepTimeFieldsOnSwapProperty] = true
                    }
                };
                Write(path, created, crlf: true);
                return true;
            }

            var text = File.ReadAllText(path);
            if (JsonNode.Parse(text) is not JsonObject root)
                return false;

            if (root[BrowseWindowProperty] is not JsonObject browse)
            {
                // A non-object value is a schema we do not understand. Leave the file.
                if (root[BrowseWindowProperty] is not null)
                    return false;

                browse = new JsonObject();
                root[BrowseWindowProperty] = browse;
            }

            if (IsTrue(browse[KeepTimeFieldsOnSwapProperty]))
                return false;

            browse[KeepTimeFieldsOnSwapProperty] = true;
            Write(path, root, text.Contains("\r\n", StringComparison.Ordinal));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool IsTrue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var on) && on;

    private static void Write(string path, JsonObject root, bool crlf)
    {
        var json = root.ToJsonString(WriteOptions);
        var newline = crlf ? "\r\n" : "\n";
        if (crlf)
            json = json.Replace("\n", "\r\n", StringComparison.Ordinal);
        File.WriteAllText(path, json + newline);
    }
}
