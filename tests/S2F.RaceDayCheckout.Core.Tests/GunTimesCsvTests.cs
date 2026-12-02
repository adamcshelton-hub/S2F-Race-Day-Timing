using S2F.RaceDayCheckout.Core.Models;
using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.Core.Tests;

public class GunTimesCsvTests
{
    [Fact]
    public void Format_WritesCategoryAndGun_SkipsBlankGunAndBlankCategory()
    {
        var csv = GunTimesCsv.Format(
        [
            new RaceStartEntry
            {
                Category = "5K",
                StartTimeOfDay = new TimeSpan(8, 0, 0),
                GunStartTimeOfDay = new TimeSpan(0, 8, 0, 17, 120),
                GunHistory =
                [
                    new GunTimeRevision
                    {
                        At = DateTimeOffset.Parse("2026-12-01T08:00:17-06:00"),
                        GunStartTimeOfDay = new TimeSpan(0, 8, 0, 1, 0),
                        Cleared = true
                    }
                ]
            },
            new RaceStartEntry
            {
                Category = "10K",
                StartTimeOfDay = new TimeSpan(8, 30, 0)
            },
            new RaceStartEntry
            {
                Category = "  ",
                StartTimeOfDay = new TimeSpan(9, 0, 0),
                GunStartTimeOfDay = new TimeSpan(9, 0, 1)
            }
        ]);

        Assert.Equal("5K,08:00:17.12\r\n", csv);
    }

    [Fact]
    public void Format_SameCategory_KeepsLatestGun()
    {
        var csv = GunTimesCsv.Format(
        [
            new RaceStartEntry
            {
                Category = "5K",
                StartTimeOfDay = new TimeSpan(8, 0, 0),
                GunStartTimeOfDay = new TimeSpan(8, 0, 0)
            },
            new RaceStartEntry
            {
                Category = "5k",
                StartTimeOfDay = new TimeSpan(8, 0, 0),
                GunStartTimeOfDay = new TimeSpan(0, 8, 5, 1, 0)
            }
        ]);

        Assert.Equal("5K,08:05:01.00\r\n", csv);
    }

    [Fact]
    public void Write_ReplacesStaleRowsWhenNoGunsRemain()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2f-guntimes-" + Guid.NewGuid().ToString("N"));
        try
        {
            GunTimesCsv.Write(dir,
            [
                new RaceStartEntry
                {
                    Category = "5K",
                    StartTimeOfDay = new TimeSpan(8, 0, 0),
                    GunStartTimeOfDay = new TimeSpan(8, 0, 1)
                }
            ]);
            GunTimesCsv.Write(dir,
            [
                new RaceStartEntry { Category = "5K", StartTimeOfDay = new TimeSpan(8, 0, 0) }
            ]);

            var text = File.ReadAllText(Path.Combine(dir, GunTimesCsv.FileName));
            Assert.Equal(string.Empty, text);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void TryParse_RoundTripsWrittenFile_AndRejectsABadLine()
    {
        var text = GunTimesCsv.Format(
        [
            new RaceStartEntry
            {
                Category = "5K, Open",
                StartTimeOfDay = new TimeSpan(8, 0, 0),
                GunStartTimeOfDay = new TimeSpan(0, 8, 0, 17, 120)
            }
        ]);

        Assert.True(GunTimesCsv.TryParse(text, out var rows));
        Assert.Equal("5K, Open", rows[0].Category);
        Assert.Equal(new TimeSpan(0, 8, 0, 17, 120), rows[0].Gun);

        Assert.False(GunTimesCsv.TryParse("5K,not-a-time\r\n", out _));
        Assert.True(GunTimesCsv.TryParse("", out var empty));
        Assert.Empty(empty);
    }
}

public class LiveGunTimesHandoffTests
{
    [Fact]
    public void FreshRaceStarts_WinOverCsv()
    {
        var local = new[]
        {
            new RaceStartEntry
            {
                Category = "5K",
                StartTimeOfDay = new TimeSpan(8, 0, 0),
                GunStartTimeOfDay = new TimeSpan(8, 1, 2)
            }
        };

        var resolved = LiveGunTimesHandoff.Resolve(local, raceStartsUpdated: true, activeCsvText: "5K,09:00:00.00\r\n");
        Assert.Equal(new TimeSpan(8, 1, 2), resolved[0].GunStartTimeOfDay);
    }

    [Fact]
    public void Csv_AppliesWhenRaceStartsDidNotArrive_AndAddsAMissingCategory()
    {
        var kept = new GunTimeRevision
        {
            At = new DateTimeOffset(2026, 12, 1, 7, 0, 0, TimeSpan.Zero),
            GunStartTimeOfDay = new TimeSpan(7, 0, 0)
        };
        var local = new[]
        {
            new RaceStartEntry
            {
                Category = "5K",
                StartTimeOfDay = new TimeSpan(8, 0, 0),
                GunStartTimeOfDay = new TimeSpan(7, 0, 0),
                GunHistory = [kept]
            },
            new RaceStartEntry
            {
                Category = "10K",
                StartTimeOfDay = new TimeSpan(9, 0, 0),
                GunStartTimeOfDay = new TimeSpan(9, 0, 0)
            }
        };

        var resolved = LiveGunTimesHandoff.Resolve(
            local,
            raceStartsUpdated: false,
            activeCsvText: "5K,08:15:01.00\r\nHalf,10:00:03.00\r\n");

        var five = Assert.Single(resolved, s => s.Category == "5K");
        Assert.Equal(new TimeSpan(8, 0, 0), five.StartTimeOfDay);
        Assert.Equal(new TimeSpan(0, 8, 15, 1, 0), five.GunStartTimeOfDay);
        var keptLine = Assert.Single(five.GunHistory!);
        Assert.Equal(kept.At, keptLine.At);
        Assert.Equal(kept.GunStartTimeOfDay, keptLine.GunStartTimeOfDay);
        Assert.False(keptLine.Cleared);
        Assert.DoesNotContain(resolved, s => s.Category == "10K" && s.GunStartTimeOfDay is not null);
        var half = Assert.Single(resolved, s => s.Category == "Half");
        Assert.Equal(new TimeSpan(0, 10, 0, 3, 0), half.GunStartTimeOfDay);
    }

    [Fact]
    public void CorruptCsv_KeepsLocalGuns()
    {
        var local = new[]
        {
            new RaceStartEntry
            {
                Category = "5K",
                StartTimeOfDay = new TimeSpan(8, 0, 0),
                GunStartTimeOfDay = new TimeSpan(8, 1, 2)
            }
        };

        var resolved = LiveGunTimesHandoff.Resolve(local, raceStartsUpdated: false, activeCsvText: "not,csv\r\n");
        Assert.Equal(new TimeSpan(8, 1, 2), resolved[0].GunStartTimeOfDay);
    }
}
