using S2F.RaceDayCheckout.Core.Models;
using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.Core.Tests;

public class RaceStartsStoreTests
{
    [Fact]
    public void Save_Load_RoundTripsOrderedStarts()
    {
        var root = Path.Combine(Path.GetTempPath(), "s2f-race-starts-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            RaceStartsStore.Save(root,
            [
                new RaceStartEntry { Category = "10K", StartTimeOfDay = new TimeSpan(8, 30, 0) },
                new RaceStartEntry { Category = "5K", StartTimeOfDay = new TimeSpan(8, 0, 0) }
            ]);

            Assert.True(File.Exists(RaceStartsStore.GetPath(root)));
            var loaded = RaceStartsStore.Load(root);
            Assert.Equal(2, loaded.Count);
            Assert.Equal("5K", loaded[0].Category);
            Assert.Equal(new TimeSpan(8, 0, 0), loaded[0].StartTimeOfDay);
            Assert.Equal("10K", loaded[1].Category);
            Assert.Equal(Path.Combine("._checkin", "race-starts.json"), RaceStartsStore.RelativePath);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Normalize_TrimsDedupes_AndKeepsUnlabeledStarts()
    {
        var normalized = RaceStartsStore.Normalize(
        [
            new RaceStartEntry { Category = " 5K ", StartTimeOfDay = new TimeSpan(8, 0, 15) },
            new RaceStartEntry { Category = "5K", StartTimeOfDay = new TimeSpan(8, 0, 0) },
            new RaceStartEntry { Category = "  ", StartTimeOfDay = new TimeSpan(9, 0, 0) }
        ]);
        Assert.Equal(2, normalized.Count);
        Assert.Equal("5K", normalized[0].Category);
        Assert.Equal(new TimeSpan(8, 0, 0), normalized[0].StartTimeOfDay);
        Assert.Equal(string.Empty, normalized[1].Category);
        Assert.Equal(new TimeSpan(9, 0, 0), normalized[1].StartTimeOfDay);
    }

    [Fact]
    public void Normalize_KeepsUnlabeledClocks_WithDifferentGunsSameMinute()
    {
        // Rapid + / Capture Gun Start produced multiple unlabeled clocks in the same HH:MM;
        // old Category+HH:MM dedupe deleted all but one.
        var normalized = RaceStartsStore.Normalize(
        [
            new RaceStartEntry
            {
                Category = "",
                StartTimeOfDay = new TimeSpan(13, 40, 0),
                GunStartTimeOfDay = new TimeSpan(0, 13, 40, 1, 100)
            },
            new RaceStartEntry
            {
                Category = "",
                StartTimeOfDay = new TimeSpan(13, 40, 0),
                GunStartTimeOfDay = new TimeSpan(0, 13, 40, 2, 200)
            }
        ]);
        Assert.Equal(2, normalized.Count);
    }

    [Fact]
    public void Save_Load_PreservesGunStartWithCentiseconds()
    {
        var root = Path.Combine(Path.GetTempPath(), "s2f-race-starts-gun-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var gun = new TimeSpan(0, 8, 0, 17, 120); // 08:00:17.12
            RaceStartsStore.Save(root,
            [
                new RaceStartEntry
                {
                    Category = "5K",
                    StartTimeOfDay = new TimeSpan(8, 0, 0),
                    GunStartTimeOfDay = gun
                }
            ]);

            var loaded = RaceStartsStore.Load(root);
            Assert.Single(loaded);
            Assert.Equal(gun, loaded[0].GunStartTimeOfDay);
            Assert.Equal("08:00:17.12", RaceStartClock.FormatGunHhMmSs(loaded[0].GunStartTimeOfDay!.Value));
            Assert.Null(loaded[0].GunHistory);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Save_Load_KeepsNewestGunHistory_OmitsClocksWithNone()
    {
        var root = Path.Combine(Path.GetTempPath(), "s2f-race-starts-hist-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var older = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(-6));
            var history = new List<GunTimeRevision>();
            for (var i = 0; i < 21; i++)
            {
                history.Add(new GunTimeRevision
                {
                    At = older.AddSeconds(i),
                    GunStartTimeOfDay = new TimeSpan(0, 8, 0, i, 0)
                });
            }

            var deletedAt = older.AddMinutes(2);
            history.Add(new GunTimeRevision
            {
                At = deletedAt,
                GunStartTimeOfDay = new TimeSpan(0, 8, 0, 17, 120),
                Cleared = true
            });

            RaceStartsStore.Save(root,
            [
                new RaceStartEntry
                {
                    Category = "5K",
                    StartTimeOfDay = new TimeSpan(8, 0, 0),
                    GunHistory = history
                },
                new RaceStartEntry { Category = "10K", StartTimeOfDay = new TimeSpan(8, 30, 0) }
            ]);

            var json = File.ReadAllText(RaceStartsStore.GetPath(root));
            Assert.Equal(1, CountOf(json, "gunHistory"));

            var loaded = RaceStartsStore.Load(root);
            var five = Assert.Single(loaded, s => s.Category == "5K");
            Assert.NotNull(five.GunHistory);
            Assert.Equal(GunTimeHistory.MaxPerClock, five.GunHistory!.Count);
            Assert.True(five.GunHistory[0].Cleared);
            Assert.Equal(deletedAt, five.GunHistory[0].At);
            Assert.Equal(new TimeSpan(0, 8, 0, 17, 120), five.GunHistory[0].GunStartTimeOfDay);
            Assert.Equal(older.AddSeconds(2), five.GunHistory[^1].At);
            Assert.Null(Assert.Single(loaded, s => s.Category == "10K").GunHistory);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    private static int CountOf(string text, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }

        return count;
    }
}
