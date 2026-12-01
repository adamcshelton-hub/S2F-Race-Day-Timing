using S2F.RaceDayCheckout.Core.Models;
using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.Core.Tests;

public class LibraryScannerTests
{
    [Fact]
    public void ListsSessionLeaves_FlatAndNested_OnlyAllowedOffices()
    {
        var root = Path.Combine(Path.GetTempPath(), "s2f-lib-" + Guid.NewGuid().ToString("N"));
        // Flat event
        Directory.CreateDirectory(Path.Combine(root, "Memphis", "2026 - Heavens Cradle", "RUNSCORE"));
        File.WriteAllText(Path.Combine(root, "Memphis", "2026 - Heavens Cradle", "Heavens Cradle.event"), "e");
        // Nested multi-day
        Directory.CreateDirectory(Path.Combine(root, "Memphis", "2026 - LRM Weekend", "Sunday", "RUNSCORE"));
        Directory.CreateDirectory(Path.Combine(root, "Memphis", "2026 - LRM Weekend", "Saturday", "RUNSCORE"));
        Directory.CreateDirectory(Path.Combine(root, "Memphis", "2026 - LRM Weekend", "Expo", "RUNSCORE"));
        File.WriteAllText(Path.Combine(root, "Memphis", "2026 - LRM Weekend", "Sunday", "26 LRM Sunday.event"), "e");
        File.WriteAllText(Path.Combine(root, "Memphis", "2026 - LRM Weekend", "Sunday", "26 LRM Sunday-S2F-MEM-3.event"), "a");
        Directory.CreateDirectory(Path.Combine(root, "Charlotte", "2026 - Sample", "RUNSCORE"));
        Directory.CreateDirectory(Path.Combine(root, "Templates", "5K", "RUNSCORE"));
        Directory.CreateDirectory(Path.Combine(root, "Past Races", "Memphis Past Races", "RUNSCORE"));
        Directory.CreateDirectory(Path.Combine(root, "Nashville", "Should Not Show", "RUNSCORE"));
        Directory.CreateDirectory(Path.Combine(root, "Test Office", "Sandbox 5K", "RUNSCORE"));

        var paths = new PathService();
        var scanner = new LibraryScanner(paths, new CheckoutLockService(paths, new MachineIdentity()));

        var offices = scanner.ListOffices(root);
        Assert.Equal(new[] { "Charlotte", "Memphis", "Past Races", "Test Office" },
            offices.Select(o => o.Name).ToArray());

        var sessions = scanner.ListSessions(root, officeFilter: "Memphis");
        Assert.Equal(4, sessions.Count); // Heavens + Expo + Saturday + Sunday
        Assert.Contains(sessions, s => s.DisplayName == "2026 - Heavens Cradle");
        Assert.Contains(sessions, s => s.DisplayName == "2026 - LRM Weekend / Sunday");
        Assert.Contains(sessions, s => s.PrimaryEventFile == "26 LRM Sunday.event");

        var sunday = Path.Combine(root, "Memphis", "2026 - LRM Weekend", "Sunday");
        SessionRoleStore.Save(sunday, new SessionRoles
        {
            PrimaryEventFile = "26 LRM Sunday-S2F-MEM-3.event"
        });
        File.WriteAllText(Path.Combine(sunday, "26 LRM Sunday-announcer.event"), "a");
        var assigned = scanner.ListSessions(root, officeFilter: "Memphis")
            .Single(s => s.SessionName == "Sunday");
        Assert.Equal("26 LRM Sunday-S2F-MEM-3.event", assigned.PrimaryEventFile);
        Assert.True(SecondaryEventSelector.HasSecondary(assigned.EventFiles, assigned.PrimaryEventFile));

        var search = scanner.ListSessions(root, search: "Sunday");
        Assert.Single(search);
        Assert.Equal("Sunday", search[0].SessionName);
    }

    [Fact]
    public void ListOffices_PutsPastRacesAndTestOfficeLast()
    {
        var root = Path.Combine(Path.GetTempPath(), "s2f-off-" + Guid.NewGuid().ToString("N"));
        foreach (var name in new[] { "Test Office", "St. Louis", "Past Races", "Atlanta", "Memphis" })
            Directory.CreateDirectory(Path.Combine(root, name));

        try
        {
            var paths = new PathService();
            var scanner = new LibraryScanner(paths, new CheckoutLockService(paths, new MachineIdentity()));
            Assert.Equal(
                new[] { "Atlanta", "Memphis", "St. Louis", "Past Races", "Test Office" },
                scanner.ListOffices(root).Select(o => o.Name).ToArray());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void ChoosePrimary_PrefersNonS2FSuffix()
    {
        var primary = EventFileSelector.ChoosePrimary(new[]
        {
            "26 LRM Sunday-S2F-MEM-3.event",
            "26 LRM Sunday.event"
        });
        Assert.Equal("26 LRM Sunday.event", primary);
    }

    [Fact]
    public void HidesCheckinBackupTimestampFolders()
    {
        var root = Path.Combine(Path.GetTempPath(), "s2f-lib-" + Guid.NewGuid().ToString("N"));
        var sunday = Path.Combine(root, "Memphis", "2026 - LRM Weekend", "Sunday");
        Directory.CreateDirectory(Path.Combine(sunday, "RUNSCORE"));
        File.WriteAllText(Path.Combine(sunday, "26 LRM Sunday.event"), "e");

        // Finish/check-in creates …/._checkin/backup/yyyyMMdd_HHmmss/RUNSCORE — must not appear as a session.
        var stamp = Path.Combine(sunday, "._checkin", "backup", "20261016_152737");
        Directory.CreateDirectory(Path.Combine(stamp, "RUNSCORE"));
        File.WriteAllText(Path.Combine(stamp, "26 LRM Sunday.event"), "e");
        File.WriteAllText(Path.Combine(sunday, "._checkin", "_checkout.json"), "{}");

        var paths = new PathService();
        var scanner = new LibraryScanner(paths, new CheckoutLockService(paths, new MachineIdentity()));
        var sessions = scanner.ListSessions(root, officeFilter: "Memphis");

        Assert.Single(sessions);
        Assert.Equal("2026 - LRM Weekend / Sunday", sessions[0].DisplayName);
        Assert.DoesNotContain(sessions, s => s.SessionName.Contains("20261016", StringComparison.Ordinal));
    }

    [Fact]
    public void ListEmptyRaceGroups_ShowsBareFolder_SkipsRacesAndHidden()
    {
        var root = Path.Combine(Path.GetTempPath(), "s2f-empty-group-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Memphis", "2026 - Rocket City Marathon"));
            Directory.CreateDirectory(Path.Combine(root, "Memphis", "2026 - Boulevard Bolt", "RUNSCORE"));
            Directory.CreateDirectory(Path.Combine(root, "Memphis", "2026 - LRM Weekend", "Sunday", "RUNSCORE"));
            Directory.CreateDirectory(Path.Combine(root, "Memphis", "._s2f"));

            var scanner = new LibraryScanner(new PathService(), new CheckoutLockService(new PathService(), new MachineIdentity()));
            var groups = scanner.ListEmptyRaceGroups(root, "Memphis");
            var sessions = scanner.ListSessions(root, officeFilter: "Memphis");

            Assert.Single(groups);
            Assert.Equal("2026 - Rocket City Marathon", groups[0].DisplayName);
            Assert.True(groups[0].IsEmptyRaceGroup);
            Assert.DoesNotContain(sessions, s => s.IsEmptyRaceGroup);
            Assert.Contains(sessions, s => s.DisplayName == "2026 - Boulevard Bolt");
            Assert.Contains(sessions, s => s.DisplayName == "2026 - LRM Weekend / Sunday");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void HidesAutosaveFoldersEvenWhenTheyContainRunScore()
    {
        var root = Path.Combine(Path.GetTempPath(), "s2f-lib-" + Guid.NewGuid().ToString("N"));
        try
        {
            var race = Path.Combine(root, "Memphis", "2026 - Test Single");
            Directory.CreateDirectory(Path.Combine(race, "RUNSCORE"));
            File.WriteAllText(Path.Combine(race, "Test.event"), "e");

            // Misplaced mid-race overlay (or bad mirror) must not list as "Test Single / _autosave".
            Directory.CreateDirectory(Path.Combine(race, PathService.AutosaveFolderName, "RUNSCORE"));
            Directory.CreateDirectory(Path.Combine(
                race, PathService.AutosaveFolderName + PathService.AutosaveTombstoneSuffix, "RUNSCORE"));

            var paths = new PathService();
            var scanner = new LibraryScanner(paths, new CheckoutLockService(paths, new MachineIdentity()));
            var sessions = scanner.ListSessions(root, officeFilter: "Memphis");

            Assert.Single(sessions);
            Assert.Equal("2026 - Test Single", sessions[0].DisplayName);
            Assert.DoesNotContain(sessions, s =>
                s.SessionName.Equals(PathService.AutosaveFolderName, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }
}
