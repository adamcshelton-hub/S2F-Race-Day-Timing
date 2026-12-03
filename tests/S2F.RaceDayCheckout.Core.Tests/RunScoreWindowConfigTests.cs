using System.Text.Json.Nodes;
using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.Core.Tests;

public class RunScoreWindowConfigTests
{
    [Fact]
    public void Ensure_AddsFlagAndKeepsWindowSizes()
    {
        using var dir = new TempDir();
        dir.Write("""
            {
              "browse_window": {
                "height": 673,
                "maximized": false,
                "minimized": false,
                "width": 1204
              },
              "enter_window": {
                "height": 640,
                "maximized": false,
                "minimized": false,
                "width": 919
              },
              "listing_window": {
                "height": 436,
                "width": 204
              }
            }
            """);

        Assert.True(RunScoreWindowConfig.EnsureKeepTimeFieldsOnSwap(dir.Path));

        var root = Parse(dir);
        var browse = root["browse_window"]!.AsObject();
        Assert.True(browse["keep_time_fields_on_swap"]!.GetValue<bool>());
        Assert.Equal(673, browse["height"]!.GetValue<int>());
        Assert.False(browse["maximized"]!.GetValue<bool>());
        Assert.Equal(1204, browse["width"]!.GetValue<int>());
        Assert.Equal(640, root["enter_window"]!["height"]!.GetValue<int>());
        Assert.Equal(204, root["listing_window"]!["width"]!.GetValue<int>());
        Assert.Null(browse["keep_selection_on_sort"]);
    }

    [Fact]
    public void Ensure_LeavesKeepSelectionUntouched()
    {
        using var dir = new TempDir();
        dir.Write("""
            {
              "browse_window": {
                "height": 618,
                "keep_selection_on_sort": false,
                "keep_time_fields_on_swap": false,
                "width": 1267
              }
            }
            """);

        Assert.True(RunScoreWindowConfig.EnsureKeepTimeFieldsOnSwap(dir.Path));

        var browse = Parse(dir)["browse_window"]!.AsObject();
        Assert.True(browse["keep_time_fields_on_swap"]!.GetValue<bool>());
        Assert.False(browse["keep_selection_on_sort"]!.GetValue<bool>());
        Assert.Equal(618, browse["height"]!.GetValue<int>());
    }

    [Fact]
    public void Ensure_DoesNotRewriteWhenAlreadyOn()
    {
        using var dir = new TempDir();
        const string original = """
            {
              "browse_window": {
                "keep_time_fields_on_swap": true,
                "width": 100
              }
            }
            """;
        dir.Write(original);

        Assert.False(RunScoreWindowConfig.EnsureKeepTimeFieldsOnSwap(dir.Path));
        Assert.Equal(original, File.ReadAllText(dir.FilePath));
    }

    [Fact]
    public void Ensure_CreatesMinimalFileWhenMissing()
    {
        using var dir = new TempDir();

        Assert.True(RunScoreWindowConfig.EnsureKeepTimeFieldsOnSwap(dir.Path));

        var root = Parse(dir);
        Assert.True(root["browse_window"]!["keep_time_fields_on_swap"]!.GetValue<bool>());
        Assert.Null(root["enter_window"]);
        Assert.Null(root["browse_window"]!["height"]);
    }

    [Fact]
    public void Ensure_LeavesInvalidJsonUntouched()
    {
        using var dir = new TempDir();
        dir.Write("{ not json");

        Assert.False(RunScoreWindowConfig.EnsureKeepTimeFieldsOnSwap(dir.Path));
        Assert.Equal("{ not json", File.ReadAllText(dir.FilePath));
    }

    [Fact]
    public void Ensure_LeavesNonObjectBrowseWindowUntouched()
    {
        using var dir = new TempDir();
        dir.Write("""{ "browse_window": 1 }""");

        Assert.False(RunScoreWindowConfig.EnsureKeepTimeFieldsOnSwap(dir.Path));
        Assert.Contains("\"browse_window\": 1", File.ReadAllText(dir.FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public void Ensure_MissingDirectoryDoesNothing()
    {
        var missing = Path.Combine(Path.GetTempPath(), "s2f-window-config-" + Guid.NewGuid().ToString("N"));
        Assert.False(RunScoreWindowConfig.EnsureKeepTimeFieldsOnSwap(missing));
        Assert.False(Directory.Exists(missing));
    }

    private static JsonObject Parse(TempDir dir) =>
        (JsonNode.Parse(File.ReadAllText(dir.FilePath)) as JsonObject)!;

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "s2f-window-config-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public string FilePath => System.IO.Path.Combine(Path, RunScoreWindowConfig.FileName);

        public void Write(string text) => File.WriteAllText(FilePath, text);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch { /* temp */ }
        }
    }
}
