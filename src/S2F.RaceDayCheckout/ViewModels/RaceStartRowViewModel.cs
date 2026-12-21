using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using S2F.RaceDayCheckout.Core.Models;
using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.ViewModels;

public sealed class RaceStartRowViewModel : INotifyPropertyChanged
{
    private string _categoryText = string.Empty;
    private string _startHourText = string.Empty;
    private string _startMinuteText = string.Empty;
    private string _liveDisplay = string.Empty;
    private bool _isCountUp;
    private TimeSpan? _gunStartTimeOfDay;
    private string _gunHourText = string.Empty;
    private string _gunMinuteText = string.Empty;
    private string _gunSecondText = string.Empty;
    private string _gunFractionText = string.Empty;
    private string _gunTimeText = string.Empty;
    private bool _showGunCopyNotice;
    private bool _showGunHistory;
    private bool _scheduleReadOnly = true;
    private IReadOnlyList<GunTimeRevision> _gunHistory = Array.Empty<GunTimeRevision>();
    private RaceStartEntry _entry;
    private readonly Action<RaceStartRowViewModel>? _onCommit;
    private readonly Action<RaceStartRowViewModel>? _onRemove;

    private RaceStartRowViewModel(bool isAddTile)
    {
        IsAddTile = isAddTile;
        _entry = new RaceStartEntry { Category = "+", StartTimeOfDay = TimeSpan.Zero };
    }

    public RaceStartRowViewModel(
        RaceStartEntry entry,
        Action<RaceStartRowViewModel>? onCommit = null,
        Action<RaceStartRowViewModel>? onRemove = null,
        bool draftUnsetTime = false)
    {
        _entry = entry;
        _onCommit = onCommit;
        _onRemove = onRemove;
        _categoryText = entry.Category;
        _gunStartTimeOfDay = entry.GunStartTimeOfDay;
        _gunHistory = entry.GunHistory ?? Array.Empty<GunTimeRevision>();
        IsUnsavedNewClock = draftUnsetTime;
        _scheduleReadOnly = !draftUnsetTime;
        SyncGunTimeText();
        if (draftUnsetTime)
        {
            _startHourText = string.Empty;
            _startMinuteText = string.Empty;
        }
        else
            ApplyTimeOfDay(entry.StartTimeOfDay);
        Tick(DateTime.Now);
    }

    public static RaceStartRowViewModel CreateAddTile() => new(isAddTile: true);

    /// <summary>Blank category + unset time (UI shows 00:00 helper only).</summary>
    public static RaceStartRowViewModel CreateDraft(
        Action<RaceStartRowViewModel>? onCommit = null,
        Action<RaceStartRowViewModel>? onRemove = null) =>
        new(
            new RaceStartEntry { Category = string.Empty, StartTimeOfDay = TimeSpan.Zero },
            onCommit,
            onRemove,
            draftUnsetTime: true);

    public bool IsAddTile { get; }
    public bool IsClockTile => !IsAddTile;

    /// <summary>Added from the event screen and not saved yet. Name and start time stay open.</summary>
    public bool IsUnsavedNewClock { get; }

    /// <summary>Category name cannot be typed until the Admin PIN. Start time stays open.</summary>
    public bool ScheduleReadOnly => _scheduleReadOnly;

    /// <summary>Delete is open for a new unsaved clock, and for every clock after the Admin PIN.</summary>
    public bool CanRemoveClock => !_scheduleReadOnly;

    /// <summary>Saved clock names follow the Admin PIN. Start time and a new unsaved clock do not.</summary>
    public void ApplyScheduleLock(bool clocksLocked)
    {
        var readOnly = clocksLocked && !IsUnsavedNewClock;
        if (!Set(ref _scheduleReadOnly, readOnly))
            return;
        OnPropertyChanged(nameof(CanRemoveClock));
    }

    public RaceStartEntry Entry => _entry;

    public string CategoryText
    {
        get => _categoryText;
        set
        {
            if (!Set(ref _categoryText, value ?? string.Empty))
                return;
            OnPropertyChanged(nameof(Category));
        }
    }

    /// <summary>Display alias for bindings that expect Category.</summary>
    public string Category => _categoryText;

    /// <summary>Hours digits only (0–23). Empty = helper "00", not a stored time.</summary>
    public string StartHourText
    {
        get => _startHourText;
        set
        {
            var digits = DigitsOnly(value, maxLen: 2);
            if (!Set(ref _startHourText, digits))
                return;
            OnPropertyChanged(nameof(StartTimeText));
            OnPropertyChanged(nameof(StartDisplay));
            OnPropertyChanged(nameof(ShowStartHourPlaceholder));
            OnPropertyChanged(nameof(HasStartTime));
            Tick(DateTime.Now);
        }
    }

    /// <summary>Minutes digits only (0–59). Empty = helper "00", not a stored time.</summary>
    public string StartMinuteText
    {
        get => _startMinuteText;
        set
        {
            var digits = DigitsOnly(value, maxLen: 2);
            if (!Set(ref _startMinuteText, digits))
                return;
            OnPropertyChanged(nameof(StartTimeText));
            OnPropertyChanged(nameof(StartDisplay));
            OnPropertyChanged(nameof(ShowStartMinutePlaceholder));
            OnPropertyChanged(nameof(HasStartTime));
            Tick(DateTime.Now);
        }
    }

    public bool ShowStartHourPlaceholder => string.IsNullOrEmpty(_startHourText);
    public bool ShowStartMinutePlaceholder => string.IsNullOrEmpty(_startMinuteText);
    public bool HasStartTime => TryReadTimeOfDay(out _);

    private bool _isLastLedSet;

    /// <summary>This card was the last one on the event to finish setting the LED clock.</summary>
    public bool IsLastLedSet
    {
        get => _isLastLedSet;
        set => Set(ref _isLastLedSet, value);
    }

    /// <summary>Category plus scheduled start, so the green tab survives a clock-list rebuild.</summary>
    public string LedSetKey
    {
        get
        {
            var category = (_categoryText ?? string.Empty).Trim();
            if (!TryReadTimeOfDay(out var tod))
                return category;
            return category + "\0" + RaceStartClock.FormatStartHhMm(tod);
        }
    }

    /// <summary>The start time currently in the boxes, including an edit that has not been saved yet.</summary>
    public bool TryGetScheduledStart(out TimeSpan timeOfDay) => TryReadTimeOfDay(out timeOfDay);

    /// <summary>
    /// Time Set LED Clock should program. A captured gun or a gun typed in the
    /// boxes wins over the scheduled start. Hundredths stay on the card; the LED uses whole seconds.
    /// </summary>
    public bool TryGetLedSource(out TimeSpan timeOfDay, out bool officialGun)
    {
        if (TryReadGunFields(out timeOfDay))
        {
            officialGun = true;
            return true;
        }

        if (_gunStartTimeOfDay is { } stored)
        {
            timeOfDay = stored;
            officialGun = true;
            return true;
        }

        officialGun = false;
        return TryGetScheduledStart(out timeOfDay);
    }

    public bool HasGunStart => _gunStartTimeOfDay is not null;

    /// <summary>
    /// Gun Time boxes already show a stored gun or typed digits. Capture overwrites this.
    /// </summary>
    public bool GunTimeFieldHasValue =>
        GunTimeConfirm.CaptureNeedsConfirm(
            HasGunStart, _gunHourText, _gunMinuteText, _gunSecondText, _gunFractionText);

    /// <summary>Brief “Copied!” on this card after the gun time is copied.</summary>
    public bool ShowGunCopyNotice => _showGunCopyNotice;

    public void ShowGunCopied()
    {
        if (_showGunCopyNotice)
            return;
        _showGunCopyNotice = true;
        OnPropertyChanged(nameof(ShowGunCopyNotice));
    }

    public void HideGunCopied()
    {
        if (!_showGunCopyNotice)
            return;
        _showGunCopyNotice = false;
        OnPropertyChanged(nameof(ShowGunCopyNotice));
    }

    /// <summary>History tab is open on this card. Clock face is the other tab.</summary>
    public bool ShowGunHistory
    {
        get => _showGunHistory;
        set
        {
            if (!Set(ref _showGunHistory, value))
                return;
            OnPropertyChanged(nameof(ShowClockFace));
        }
    }

    public bool ShowClockFace => !_showGunHistory;

    public bool HasGunHistory => _gunHistory.Count > 0;

    public IReadOnlyList<GunHistoryLine> GunHistoryLines
    {
        get
        {
            if (_gunHistory.Count == 0)
                return Array.Empty<GunHistoryLine>();
            var lines = new GunHistoryLine[_gunHistory.Count];
            for (var i = 0; i < _gunHistory.Count; i++)
                lines[i] = GunHistoryLine.From(_gunHistory[i]);
            return lines;
        }
    }

    public string GunStartDisplay =>
        _gunStartTimeOfDay is { } gun
            ? "Gun " + RaceStartClock.FormatGunHhMmSs(gun)
            : string.Empty;

    /// <summary>Gun hour digits (0–23). Empty shows the 00 helper, same as Start Time.</summary>
    public string GunHourText
    {
        get => _gunHourText;
        set
        {
            var digits = DigitsOnly(value, maxLen: 2);
            if (!Set(ref _gunHourText, digits))
                return;
            OnPropertyChanged(nameof(ShowGunHourPlaceholder));
            OnPropertyChanged(nameof(GunTimeNeedsSave));
        }
    }

    /// <summary>Gun minute digits (0–59).</summary>
    public string GunMinuteText
    {
        get => _gunMinuteText;
        set
        {
            var digits = DigitsOnly(value, maxLen: 2);
            if (!Set(ref _gunMinuteText, digits))
                return;
            OnPropertyChanged(nameof(ShowGunMinutePlaceholder));
            OnPropertyChanged(nameof(GunTimeNeedsSave));
        }
    }

    /// <summary>Gun second digits (0–59). Empty means 00 once hour and minute are set.</summary>
    public string GunSecondText
    {
        get => _gunSecondText;
        set
        {
            var digits = DigitsOnly(value, maxLen: 2);
            if (!Set(ref _gunSecondText, digits))
                return;
            OnPropertyChanged(nameof(ShowGunSecondPlaceholder));
            OnPropertyChanged(nameof(GunTimeNeedsSave));
        }
    }

    /// <summary>Tenths then hundredths (00–99). One digit is tenths. Empty means 00.</summary>
    public string GunFractionText
    {
        get => _gunFractionText;
        set
        {
            var digits = DigitsOnly(value, maxLen: 2);
            if (!Set(ref _gunFractionText, digits))
                return;
            OnPropertyChanged(nameof(ShowGunFractionPlaceholder));
            OnPropertyChanged(nameof(GunTimeNeedsSave));
        }
    }

    public bool ShowGunHourPlaceholder => string.IsNullOrEmpty(_gunHourText);
    public bool ShowGunMinutePlaceholder => string.IsNullOrEmpty(_gunMinuteText);
    public bool ShowGunSecondPlaceholder => string.IsNullOrEmpty(_gunSecondText);
    public bool ShowGunFractionPlaceholder => string.IsNullOrEmpty(_gunFractionText);

    /// <summary>Formatted stored gun, including centiseconds from Capture.</summary>
    public string GunTimeText => _gunTimeText;

    /// <summary>True when hour and minute are typed and differ from the stored gun.</summary>
    public bool GunTimeNeedsSave =>
        TryReadGunFields(out var typed) && !HasSameClockTime(typed);

    /// <summary>Same hour, minute, second, and hundredths.</summary>
    public bool HasSameClockTime(TimeSpan gun) =>
        _gunStartTimeOfDay is { } current
        && (int)current.TotalHours % 24 == (int)gun.TotalHours % 24
        && current.Minutes == gun.Minutes
        && current.Seconds == gun.Seconds
        && current.Milliseconds / 10 == gun.Milliseconds / 10;

    /// <summary>
    /// Hour and minute are required. Empty seconds or hundredths are 00.
    /// One fraction digit is tenths (<c>1</c> → <c>.10</c>).
    /// </summary>
    public bool TryReadGunFields(out TimeSpan gun)
    {
        gun = default;
        if (_gunHourText.Length == 0 || _gunMinuteText.Length == 0)
            return false;
        if (!int.TryParse(_gunHourText, NumberStyles.None, CultureInfo.InvariantCulture, out var hour)
            || !int.TryParse(_gunMinuteText, NumberStyles.None, CultureInfo.InvariantCulture, out var minute))
            return false;
        var second = 0;
        if (_gunSecondText.Length > 0
            && !int.TryParse(_gunSecondText, NumberStyles.None, CultureInfo.InvariantCulture, out second))
            return false;
        var centiseconds = 0;
        if (_gunFractionText.Length > 0
            && !int.TryParse(_gunFractionText, NumberStyles.None, CultureInfo.InvariantCulture, out centiseconds))
            return false;
        if (_gunFractionText.Length == 1)
            centiseconds *= 10;
        return RaceStartClock.TryNormalizeGun(hour, minute, second, centiseconds, out gun);
    }

    /// <summary>Put the boxes back to the stored gun, or empty when there is none.</summary>
    public void RestoreGunTimeText() => SyncGunTimeText();

    /// <summary>Composed <c>HH:MM</c> for lists / admin display.</summary>
    public string StartTimeText =>
        TryReadTimeOfDay(out var tod)
            ? RaceStartClock.FormatStartHhMm(tod)
            : string.Empty;

    public string StartDisplay => StartTimeText;

    public string LiveDisplay
    {
        get => _liveDisplay;
        private set => Set(ref _liveDisplay, value);
    }

    public bool IsCountUp
    {
        get => _isCountUp;
        private set => Set(ref _isCountUp, value);
    }

    public void Tick(DateTime localNow)
    {
        if (IsAddTile)
            return;
        if (!TryGetEffectiveStart(out var tod))
        {
            LiveDisplay = "—";
            IsCountUp = false;
            return;
        }

        // Live board shows whole seconds only; gun still stores HH:MM:SS.ff for truth.
        LiveDisplay = RaceStartClock.FormatRelative(localNow, tod, centiseconds: false);
        IsCountUp = RaceStartClock.IsCountUp(localNow, tod, centiseconds: false);
    }

    /// <summary>Stamp gun from wall clock (centisecond precision). Live clock switches to this time.</summary>
    public void ApplyGunStart(TimeSpan gunTimeOfDay)
    {
        var ms = (gunTimeOfDay.Milliseconds / 10) * 10;
        _gunStartTimeOfDay = new TimeSpan(
            0,
            (int)gunTimeOfDay.TotalHours % 24,
            gunTimeOfDay.Minutes,
            gunTimeOfDay.Seconds,
            ms);
        RememberGun(_gunStartTimeOfDay.Value, cleared: false);
        SyncGunTimeText();
        OnPropertyChanged(nameof(HasGunStart));
        OnPropertyChanged(nameof(GunStartDisplay));
        Tick(DateTime.Now);
    }

    /// <summary>Clear gun — live clock reverts to scheduled Start Time.</summary>
    public void ClearGunStart()
    {
        if (_gunStartTimeOfDay is null)
            return;
        RememberGun(_gunStartTimeOfDay.Value, cleared: true);
        _gunStartTimeOfDay = null;
        SyncGunTimeText();
        OnPropertyChanged(nameof(HasGunStart));
        OnPropertyChanged(nameof(GunStartDisplay));
        Tick(DateTime.Now);
    }

    private void RememberGun(TimeSpan gun, bool cleared)
    {
        _gunHistory = GunTimeHistory.Prepend(
            _gunHistory,
            new GunTimeRevision
            {
                At = DateTimeOffset.Now,
                GunStartTimeOfDay = gun,
                Cleared = cleared
            });
        OnPropertyChanged(nameof(HasGunHistory));
        OnPropertyChanged(nameof(GunHistoryLines));
    }

    /// <summary>Category label or scheduled start differs from the saved clock.</summary>
    public bool ScheduledIdentityChanged() => CategoryChanged() || StartTimeChanged();

    public bool CategoryChanged() =>
        !string.Equals(
            _categoryText.Trim(),
            (_entry.Category ?? string.Empty).Trim(),
            StringComparison.OrdinalIgnoreCase);

    public bool StartTimeChanged()
    {
        if (!TryReadTimeOfDay(out var typed))
            return _startHourText.Length > 0
                || _startMinuteText.Length > 0
                || _entry.StartTimeOfDay != TimeSpan.Zero;

        return RaceStartClock.FormatStartHhMm(typed)
            != RaceStartClock.FormatStartHhMm(_entry.StartTimeOfDay);
    }

    /// <summary>Put the category label back. Leave a start time the timer just typed.</summary>
    public void RevertCategory()
    {
        _categoryText = _entry.Category ?? string.Empty;
        OnPropertyChanged(nameof(CategoryText));
        OnPropertyChanged(nameof(Category));
    }

    /// <summary>Put the name and scheduled start back to the saved clock.</summary>
    public void RevertScheduledIdentity()
    {
        _categoryText = _entry.Category ?? string.Empty;
        if (_entry.StartTimeOfDay == TimeSpan.Zero && string.IsNullOrEmpty(_entry.Category))
        {
            _startHourText = string.Empty;
            _startMinuteText = string.Empty;
        }
        else
            ApplyTimeOfDay(_entry.StartTimeOfDay);

        OnPropertyChanged(nameof(CategoryText));
        OnPropertyChanged(nameof(Category));
        OnPropertyChanged(nameof(StartHourText));
        OnPropertyChanged(nameof(StartMinuteText));
        OnPropertyChanged(nameof(StartTimeText));
        OnPropertyChanged(nameof(ShowStartHourPlaceholder));
        OnPropertyChanged(nameof(ShowStartMinutePlaceholder));
        OnPropertyChanged(nameof(HasStartTime));
        OnPropertyChanged(nameof(StartDisplay));
        Tick(DateTime.Now);
    }

    public void CommitFromUi()
    {
        if (IsAddTile)
            return;
        _onCommit?.Invoke(this);
    }

    public void RequestRemove()
    {
        if (IsAddTile)
            return;
        _onRemove?.Invoke(this);
    }

    public bool TryBuildEntry(out RaceStartEntry entry, out string? error)
    {
        entry = _entry;
        error = null;
        var category = _categoryText.Trim();
        var hasTime = TryReadTimeOfDay(out var tod);
        var hasGun = _gunStartTimeOfDay is not null;

        // Label is optional — start time and/or gun are enough to keep the clock.
        if (!hasTime && !hasGun)
        {
            // Still empty helper fields — stay on the board quietly.
            return false;
        }

        if (!hasTime)
        {
            // Capture Gun without typed Start Time — seed scheduled HH:MM from gun.
            var g = _gunStartTimeOfDay!.Value;
            if (!RaceStartClock.TryNormalizeHourMinute(
                    (int)g.TotalHours % 24, g.Minutes, out tod))
            {
                error = "Couldn't derive start time from gun.";
                return false;
            }
        }

        entry = new RaceStartEntry
        {
            Category = category,
            StartTimeOfDay = tod,
            GunStartTimeOfDay = _gunStartTimeOfDay,
            GunHistory = GunTimeHistory.Normalize(_gunHistory)
        };
        _entry = entry;
        _categoryText = category;
        ApplyTimeOfDay(tod);
        OnPropertyChanged(nameof(CategoryText));
        OnPropertyChanged(nameof(StartHourText));
        OnPropertyChanged(nameof(StartMinuteText));
        OnPropertyChanged(nameof(StartTimeText));
        OnPropertyChanged(nameof(ShowStartHourPlaceholder));
        OnPropertyChanged(nameof(ShowStartMinutePlaceholder));
        OnPropertyChanged(nameof(HasStartTime));
        OnPropertyChanged(nameof(HasGunStart));
        OnPropertyChanged(nameof(GunStartDisplay));
        OnPropertyChanged(nameof(Category));
        OnPropertyChanged(nameof(StartDisplay));
        Tick(DateTime.Now);
        return true;
    }

    private bool TryGetEffectiveStart(out TimeSpan tod)
    {
        if (_gunStartTimeOfDay is { } gun)
        {
            tod = gun;
            return true;
        }

        return TryReadTimeOfDay(out tod);
    }

    private void SyncGunTimeText()
    {
        if (_gunStartTimeOfDay is { } gun)
        {
            _gunHourText = ((int)gun.TotalHours % 24).ToString("00", CultureInfo.InvariantCulture);
            _gunMinuteText = gun.Minutes.ToString("00", CultureInfo.InvariantCulture);
            _gunSecondText = gun.Seconds.ToString("00", CultureInfo.InvariantCulture);
            _gunFractionText = (gun.Milliseconds / 10).ToString("00", CultureInfo.InvariantCulture);
            _gunTimeText = RaceStartClock.FormatGunHhMmSs(gun);
        }
        else
        {
            _gunHourText = string.Empty;
            _gunMinuteText = string.Empty;
            _gunSecondText = string.Empty;
            _gunFractionText = string.Empty;
            _gunTimeText = string.Empty;
        }

        OnPropertyChanged(nameof(GunHourText));
        OnPropertyChanged(nameof(GunMinuteText));
        OnPropertyChanged(nameof(GunSecondText));
        OnPropertyChanged(nameof(GunFractionText));
        OnPropertyChanged(nameof(ShowGunHourPlaceholder));
        OnPropertyChanged(nameof(ShowGunMinutePlaceholder));
        OnPropertyChanged(nameof(ShowGunSecondPlaceholder));
        OnPropertyChanged(nameof(ShowGunFractionPlaceholder));
        OnPropertyChanged(nameof(GunTimeText));
        OnPropertyChanged(nameof(GunTimeNeedsSave));
    }

    private void ApplyTimeOfDay(TimeSpan tod)
    {
        _startHourText = ((int)tod.TotalHours).ToString("00", CultureInfo.InvariantCulture);
        _startMinuteText = tod.Minutes.ToString("00", CultureInfo.InvariantCulture);
    }

    private bool TryReadTimeOfDay(out TimeSpan tod)
    {
        tod = default;
        // Both parts required — empty fields are helper text, not midnight.
        if (_startHourText.Length == 0 || _startMinuteText.Length == 0)
            return false;
        if (!int.TryParse(_startHourText, NumberStyles.None, CultureInfo.InvariantCulture, out var hour)
            || !int.TryParse(_startMinuteText, NumberStyles.None, CultureInfo.InvariantCulture, out var minute))
            return false;
        return RaceStartClock.TryNormalizeHourMinute(hour, minute, out tod);
    }

    private static string DigitsOnly(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        var sb = new StringBuilder(maxLen);
        foreach (var ch in value)
        {
            if (!char.IsDigit(ch))
                continue;
            sb.Append(ch);
            if (sb.Length >= maxLen)
                break;
        }

        return sb.ToString();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>One row on the clock History tab. Tap a time to make it official.</summary>
    public sealed class GunHistoryLine
    {
        public string TimeText { get; init; } = string.Empty;
        public string WhenText { get; init; } = string.Empty;
        public bool Cleared { get; init; }
        public TimeSpan? GunStartTimeOfDay { get; init; }

        /// <summary>Row has a gun stamp that can be put back on the clock.</summary>
        public bool CanRestore => GunStartTimeOfDay is not null;

        public static GunHistoryLine From(GunTimeRevision revision)
        {
            var local = revision.At.ToLocalTime();
            var when = local.Date == DateTime.Today
                ? local.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                : local.ToString("M/d HH:mm", CultureInfo.InvariantCulture);
            var gun = revision.GunStartTimeOfDay is { } stored
                ? RaceStartClock.FormatGunHhMmSs(stored)
                : string.Empty;
            if (revision.Cleared)
            {
                return new GunHistoryLine
                {
                    TimeText = "Deleted",
                    WhenText = gun.Length == 0 ? when : gun + " at " + when,
                    Cleared = true,
                    GunStartTimeOfDay = revision.GunStartTimeOfDay
                };
            }

            return new GunHistoryLine
            {
                TimeText = gun,
                WhenText = when,
                Cleared = false,
                GunStartTimeOfDay = revision.GunStartTimeOfDay
            };
        }
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
