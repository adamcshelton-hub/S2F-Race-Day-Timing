using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using S2F.RaceDayCheckout.Core.Services;
using S2F.RaceDayCheckout.Services;
using S2F.RaceDayCheckout.ViewModels;

namespace S2F.RaceDayCheckout;

public partial class FinishClockTestWindow : Window
{
    private readonly FinishClockRadio _radio;
    private readonly FinishClockColorList _colors;
    private readonly ObservableCollection<FinishClockRow> _clocks = new();
    private readonly Dictionary<ulong, FinishClockRow> _byAddress = new();
    private FinishClockEventStart.Plan? _down;
    private FinishClockEventStart.Plan? _up;
    private bool _busy;
    private bool _timing;
    private bool _choosing;
    private bool _pickerOpen;
    private bool _closing;
    private bool _colorDeclined;
    private byte _probeKey = FinishClockProtocol.Color;
    private ColorPhase _colorPhase;
    private CancellationTokenSource? _steps;

    public FinishClockTestWindow(FinishClockRadio radio, FinishClockColorList colors)
    {
        _radio = radio;
        _colors = colors;
        InitializeComponent();
        Owner = null;
        SourceInitialized += (_, _) =>
        {
            var helper = new WindowInteropHelper(this);
            helper.Owner = IntPtr.Zero;
        };
        Loaded += (_, _) =>
        {
            PlaceBottomLeft();
            var now = DateTime.Now;
            EventHour.Text = now.Hour.ToString();
            EventMinute.Text = now.Minute.ToString();
            if (_radio.IsConnected)
            {
                SetStatus("Connected to " + _radio.ConnectedName + ".");
                OfferColorSetup();
            }
            RefreshButtons();
            Activate();
        };
        ClockList.ItemsSource = _clocks;
        _radio.Sighted += OnSighted;
        _radio.LinkChanged += OnLinkChanged;
        RefreshButtons();
        _ = LoadColorsAsync();
    }

    private void Scan_Click(object sender, RoutedEventArgs e) => BeginScan();

    private void ShowClocks_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        _pickerOpen = true;
        BeginScan();
    }

    private void StopScan_Click(object sender, RoutedEventArgs e)
    {
        _radio.StopScan();
        if (!_radio.IsConnected && _clocks.Count == 0)
            _pickerOpen = false;
        SetStatus(_radio.IsConnected
            ? "Connected to " + _radio.ConnectedName + "."
            : _clocks.Count == 0
                ? "Scan stopped."
                : _clocks.Count == 1 ? "1 clock nearby." : _clocks.Count + " clocks nearby.");
        RefreshButtons();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e) => await ConnectSelectedAsync();

    private async void ClockList_DoubleClick(object sender, MouseButtonEventArgs e) => await ConnectSelectedAsync();

    private void ClockList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        RefreshButtons();

    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        _busy = true;
        RefreshButtons();
        try
        {
            await _radio.DisconnectAsync();
            if (_closing)
                return;
            _busy = false;
            _pickerOpen = false;
            _colorDeclined = false;
            HideColorSetup();
            SetStatus("Disconnected. Scan for a finish clock.");
        }
        finally
        {
            _busy = false;
            RefreshButtons();
        }
    }

    private async void Power_Click(object sender, RoutedEventArgs e) =>
        await SendKeyAsync(FinishClockProtocol.Power, "Power");

    private async void Start_Click(object sender, RoutedEventArgs e) =>
        await SendKeyAsync(FinishClockProtocol.Start, "Start");

    private async void Stop_Click(object sender, RoutedEventArgs e) =>
        await SendKeyAsync(FinishClockProtocol.Stop, "Stop");

    private async void Brightness_Click(object sender, RoutedEventArgs e) =>
        await SendKeyAsync(FinishClockProtocol.Brightness, "Brightness");

    private async void Color_Click(object sender, RoutedEventArgs e)
    {
        var key = FinishClockProtocol.ColorKey(_radio.ConnectedName, _colors.Choices);
        if (key is null)
        {
            SetStatus("Color is not set for this clock yet.");
            return;
        }

        await SendKeyAsync(key.Value, "Color");
    }

    private async void SetDown_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadClockTime(out var hours, out var minutes, out var seconds))
            return;
        await SendStepsAsync(FinishClockProtocol.CountDown(hours, minutes, seconds), "Set Count Down");
    }

    private async void SetUp_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadClockTime(out var hours, out var minutes, out var seconds))
            return;
        await SendStepsAsync(FinishClockProtocol.CountUp(hours, minutes, seconds), "Set Count Up");
    }

    private async void Clear_Click(object sender, RoutedEventArgs e) =>
        await SendStepsAsync(FinishClockProtocol.CountUp(0, 0, 0), "Clear to 00:00:00");

    private void EventStart_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        if (!FinishClockProtocol.TryParsePart(EventHour.Text, 23, out var hours, out var error)
            || !FinishClockProtocol.TryParsePart(EventMinute.Text, 59, out var minutes, out error)
            || !FinishClockProtocol.TryParsePart(EventSecond.Text, 59, out var seconds, out error))
        {
            SetStatus(error ?? "Check the event time.");
            return;
        }

        ShowChoice(FinishClockEventStart.ServiceStart(DateTime.Now, hours, minutes, seconds));
    }

    private async void ChoiceDown_Click(object sender, RoutedEventArgs e)
    {
        if (_down is { } plan)
            await RunServiceStartAsync(plan);
    }

    private async void ChoiceUp_Click(object sender, RoutedEventArgs e)
    {
        if (_up is { } plan)
            await RunServiceStartAsync(plan);
    }

    private void ChoiceBack_Click(object sender, RoutedEventArgs e)
    {
        _choosing = false;
        RefreshButtons();
    }

    private void CancelTimed_Click(object sender, RoutedEventArgs e) => _steps?.Cancel();

    private void Window_Closed(object sender, EventArgs e)
    {
        _closing = true;
        _steps?.Cancel();
        _radio.StopScan();
        _radio.Sighted -= OnSighted;
        _radio.LinkChanged -= OnLinkChanged;
    }

    private void BeginScan()
    {
        if (_busy || _radio.IsBusy)
        {
            SetStatus("The finish clock is already being set.");
            return;
        }

        _pickerOpen = true;
        _clocks.Clear();
        _byAddress.Clear();
        var error = _radio.StartScan();
        SetStatus(error ?? "Looking for clocks…");

        RefreshButtons();
    }

    private async Task ConnectSelectedAsync()
    {
        if (_busy || ClockList.SelectedItem is not FinishClockRow row)
            return;
        _busy = true;
        RefreshButtons();
        SetStatus("Connecting to " + row.Name + "…");
        try
        {
            var error = await _radio.ConnectAsync(row.Address, row.Name);
            if (_closing)
                return;
            if (error is not null)
                SetStatus(error);
            else
            {
                _pickerOpen = false;
                _colorDeclined = false;
                SetStatus("Connected to " + row.Name + ".");
                OfferColorSetup();
            }
        }
        finally
        {
            _busy = false;
            RefreshButtons();
        }
    }

    private bool TryReadClockTime(out int hours, out int minutes, out int seconds)
    {
        hours = minutes = seconds = 0;
        if (!FinishClockProtocol.TryParsePart(HourBox.Text, 99, out hours, out var error)
            || !FinishClockProtocol.TryParsePart(MinuteBox.Text, 59, out minutes, out error)
            || !FinishClockProtocol.TryParsePart(SecondBox.Text, 59, out seconds, out error))
        {
            SetStatus(error ?? "Check the clock time.");
            return false;
        }

        return true;
    }

    private void ShowChoice(FinishClockEventStart.ServiceStartChoice choice)
    {
        _down = choice.CountDown;
        _up = choice.CountUp;
        if (_down is null && _up is null)
        {
            _choosing = false;
            SetStatus(choice.Message);
            RefreshButtons();
            return;
        }

        _choosing = true;
        ChoiceText.Text = choice.Message;
        ChoiceDownButton.Visibility = _down is null ? Visibility.Collapsed : Visibility.Visible;
        ChoiceUpButton.Visibility = _up is null ? Visibility.Collapsed : Visibility.Visible;
        if (_down is not null)
            ChoiceDownButton.Content = "Count Down " + _down.Display;
        if (_up is not null)
            ChoiceUpButton.Content = "Count Up " + _up.Display;
        SetStatus(choice.Message);
        RefreshButtons();
    }

    private async Task RunServiceStartAsync(FinishClockEventStart.Plan plan)
    {
        if (_busy || !_radio.IsConnected || !_radio.TryBeginWork())
        {
            if (_radio.IsBusy)
                SetStatus("The finish clock is already being set.");
            return;
        }

        _busy = true;
        _timing = true;
        _choosing = false;
        _steps = new CancellationTokenSource();
        RefreshButtons();
        var token = _steps.Token;
        try
        {
            var steps = plan.Steps();
            Report("Setting the clock, step 1 of " + steps.Length + ".");
            var programmed = await _radio.SendStepsAsync(
                steps,
                "Set to Start",
                (current, total) => Report("Setting the clock, step " + current + " of " + total + "."),
                token);
            if (_closing || token.IsCancellationRequested)
            {
                Report("Timed start cancelled. The laptop clock is unchanged.");
                return;
            }

            if (programmed != "Set to Start finished.")
            {
                Report(programmed + " The laptop clock is unchanged.");
                return;
            }

            while (true)
            {
                var now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                if (FinishClockEventStart.TooLate(now, plan.StartAtMs))
                {
                    Report("Clock is set, but Start time already passed. The laptop clock is unchanged.");
                    return;
                }

                if (now >= plan.StartAtMs)
                    break;
                var wait = FinishClockEventStart.CoarseWaitMs(now, plan.StartAtMs);
                if (wait == 0)
                {
                    await FinishClockEventStart.AlignStartAsync(plan.StartAtMs, token);
                    var aligned = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                    if (FinishClockEventStart.TooLate(aligned, plan.StartAtMs))
                    {
                        Report("Clock is set, but Start time already passed. The laptop clock is unchanged.");
                        return;
                    }

                    break;
                }

                Report("Start in " + FinishClockEventStart.FormatLead(
                    FinishClockEventStart.SecondsLeft(now, plan.StartAtMs)));
                await Task.Delay(wait, token);
            }

            if (!_radio.IsConnected)
            {
                Report("Finish clock disconnected before Start. The laptop clock is unchanged.");
                return;
            }

            await _radio.SendAsync(FinishClockProtocol.Start, "Start");
            var done = plan.CountingUp
                ? "Finish clock is counting up from " + plan.EventClock + "."
                : "Finish clock will hit zero at " + plan.EventClock + ".";
            Report(done);
        }
        catch (OperationCanceledException)
        {
            Report("Timed start cancelled. The laptop clock is unchanged.");
        }
        finally
        {
            _steps.Dispose();
            _steps = null;
            _busy = false;
            _timing = false;
            _radio.EndWork();
            RefreshButtons();
        }
    }

    private async Task SendStepsAsync(IReadOnlyList<FinishClockProtocol.Step> steps, string label)
    {
        if (_busy || !_radio.IsConnected || !_radio.TryBeginWork())
        {
            if (_radio.IsBusy)
                SetStatus("The finish clock is already being set.");
            return;
        }

        _busy = true;
        _choosing = false;
        _steps = new CancellationTokenSource();
        RefreshButtons();
        SetStatus(label + "…");
        try
        {
            var result = await _radio.SendStepsAsync(
                steps,
                label,
                (current, total) => Report(label + ", step " + current + " of " + total + "."),
                _steps.Token);
            if (_closing)
                return;
            SetStatus(result);
        }
        finally
        {
            _steps.Dispose();
            _steps = null;
            _busy = false;
            _radio.EndWork();
            RefreshButtons();
        }
    }

    private async Task SendKeyAsync(byte key, string label)
    {
        if (_busy || !_radio.IsConnected || !_radio.TryBeginWork())
        {
            if (_radio.IsBusy)
                SetStatus("The finish clock is already being set.");
            return;
        }

        _busy = true;
        _choosing = false;
        RefreshButtons();
        try
        {
            var result = await _radio.SendAsync(key, label);
            if (_closing)
                return;
            SetStatus(result);
        }
        finally
        {
            _busy = false;
            _radio.EndWork();
            RefreshButtons();
        }
    }

    private void OnSighted(ulong address, string name, int rssi)
    {
        if (_closing)
            return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnSighted(address, name, rssi));
            return;
        }

        if (_byAddress.TryGetValue(address, out var row))
            row.Update(name, rssi);
        else
        {
            row = new FinishClockRow(address, name, rssi);
            _byAddress[address] = row;
            _clocks.Add(row);
        }

        var ordered = _clocks.OrderByDescending(c => c.Rssi).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var current = _clocks.IndexOf(ordered[i]);
            if (current != i)
                _clocks.Move(current, i);
        }

        if (ClockList.SelectedItem is null && _clocks.Count > 0)
            ClockList.SelectedIndex = 0;

        if (!_radio.IsConnected)
            SetStatus(_clocks.Count == 1 ? "1 clock nearby." : _clocks.Count + " clocks nearby.");
        RefreshButtons();
    }

    private void OnLinkChanged(bool up)
    {
        if (_closing)
            return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnLinkChanged(up));
            return;
        }

        if (!up && !_radio.IsConnected && !_busy)
        {
            _colorDeclined = false;
            HideColorSetup();
            SetStatus("Disconnected.");
        }
        RefreshButtons();
    }

    private void RefreshButtons()
    {
        var scanning = _radio.IsScanning;
        var connected = _radio.IsConnected;
        var keys = !_busy && !_choosing && connected;
        StartButton.IsEnabled = keys;
        StopButton.IsEnabled = keys;
        ScanButton.IsEnabled = !_busy && !scanning;
        ScanButton.Visibility = scanning ? Visibility.Collapsed : Visibility.Visible;
        StopScanButton.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        StopScanButton.IsEnabled = !_busy && scanning;
        ConnectButton.IsEnabled = !_busy && ClockList.SelectedItem is FinishClockRow;
        DisconnectButton.IsEnabled = !_busy && _radio.CanDisconnect;
        NameButton.IsEnabled = !_busy && connected;
        NameButton.Content = string.IsNullOrWhiteSpace(_radio.ConnectedName) ? "Finish Clock" : _radio.ConnectedName;
        LinkRow.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        PickerPanel.Visibility = !connected || _pickerOpen ? Visibility.Visible : Visibility.Collapsed;
        ClockResults.Visibility = _pickerOpen && _clocks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PowerButton.IsEnabled = keys;
        BrightnessButton.IsEnabled = keys;
        ColorButton.IsEnabled = keys
            && FinishClockProtocol.ColorKey(_radio.ConnectedName, _colors.Choices) is not null;
        SetDownButton.IsEnabled = keys;
        SetUpButton.IsEnabled = keys;
        ClearButton.IsEnabled = keys;
        EventStartButton.IsEnabled = keys;
        ChoicePanel.Visibility = _choosing ? Visibility.Visible : Visibility.Collapsed;
        ChoiceDownButton.IsEnabled = _choosing && _down is not null;
        ChoiceUpButton.IsEnabled = _choosing && _up is not null;
        CancelTimedButton.Visibility = _timing ? Visibility.Visible : Visibility.Collapsed;
        ColorSetupPanel.Visibility = _colorPhase == ColorPhase.Off ? Visibility.Collapsed : Visibility.Visible;
        ColorSetupYes.IsEnabled = !_busy;
        ColorSetupNo.IsEnabled = !_busy;
        KeepOnScreen();
    }

    private async Task LoadColorsAsync()
    {
        await _colors.RefreshAsync();
        if (_closing)
            return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (_colorPhase == ColorPhase.NewClock)
                OfferColorSetup();
            RefreshButtons();
        });
    }

    private void Report(string text)
    {
        if (_closing)
            return;
        if (Dispatcher.CheckAccess())
            SetStatus(text);
        else
            Dispatcher.Invoke(() =>
            {
                if (!_closing)
                    SetStatus(text);
            });
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private void OfferColorSetup()
    {
        if (!_radio.IsConnected || _colorDeclined)
            return;
        if (!FinishClockProtocol.NeedsColorSetup(_radio.ConnectedName, _colors.Choices))
        {
            if (_colorPhase == ColorPhase.NewClock)
                HideColorSetup();
            return;
        }

        if (_colorPhase != ColorPhase.Off)
            return;
        var id = FinishClockProtocol.ClockId(_radio.ConnectedName);
        ShowColorSetup(
            ColorPhase.NewClock,
            "Clock " + id + " has not been set up. Watch the display. Test Color presses the C/F key three times. A new color on each press is a yes.",
            "Test Color",
            "Not Now");
    }

    private async void ColorSetupYes_Click(object sender, RoutedEventArgs e)
    {
        switch (_colorPhase)
        {
            case ColorPhase.NewClock:
                await ProbeColorAsync(FinishClockProtocol.Color);
                break;
            case ColorPhase.Usual:
            case ColorPhase.Other:
                AcceptColor();
                break;
            case ColorPhase.Failed:
                await ProbeColorAsync(_probeKey);
                break;
        }
    }

    private async void ColorSetupNo_Click(object sender, RoutedEventArgs e)
    {
        switch (_colorPhase)
        {
            case ColorPhase.Usual:
                await ProbeColorAsync(FinishClockProtocol.Mem);
                break;
            case ColorPhase.NewClock:
            case ColorPhase.Failed:
            case ColorPhase.Other:
                DeclineColor();
                break;
        }
    }

    private async Task ProbeColorAsync(byte key)
    {
        if (_busy || !_radio.IsConnected || !_radio.TryBeginWork())
        {
            if (_radio.IsBusy)
                SetStatus("The finish clock is already being set.");
            return;
        }

        _busy = true;
        _probeKey = key;
        _steps = new CancellationTokenSource();
        RefreshButtons();
        var label = key == FinishClockProtocol.Mem ? "Other Color" : "Color";
        try
        {
            var result = await _radio.SendStepsAsync(
                FinishClockProtocol.ColorProbe(key),
                label,
                (current, total) => Report(label + ", press " + current + " of " + total + "."),
                _steps.Token);
            if (_closing)
                return;
            SetStatus(result);
            var id = FinishClockProtocol.ClockId(_radio.ConnectedName);
            if (result.EndsWith(" finished.", StringComparison.Ordinal))
            {
                var other = key == FinishClockProtocol.Mem;
                ShowColorSetup(
                    other ? ColorPhase.Other : ColorPhase.Usual,
                    other
                        ? "The other color command was pressed three times. A new color on each press is a yes. One change that stays is not a yes."
                        : "C/F was pressed three times. A new color on each press is a yes. One change that stays is not a yes.",
                    "New Color Each Press",
                    other ? "Neither Scrolled" : "Try the Other Command");
            }
            else
            {
                ShowColorSetup(
                    ColorPhase.Failed,
                    "The clock did not confirm that key for " + id + ".",
                    "Try Again",
                    "Not Now");
            }
        }
        finally
        {
            _steps.Dispose();
            _steps = null;
            _busy = false;
            _radio.EndWork();
            RefreshButtons();
        }
    }

    private void AcceptColor()
    {
        var id = FinishClockProtocol.ClockId(_radio.ConnectedName);
        var other = _probeKey == FinishClockProtocol.Mem;
        var choice = other ? FinishClockProtocol.MemChoice : FinishClockProtocol.ColorChoice;
        if (!_colors.Remember(id, choice))
        {
            DeclineColor();
            return;
        }

        HideColorSetup();
        SetStatus(other
            ? "Saved the other color command for " + id + "."
            : "Saved color for " + id + ".");
        RefreshButtons();
    }

    private void DeclineColor()
    {
        var id = FinishClockProtocol.ClockId(_radio.ConnectedName);
        _colorDeclined = true;
        HideColorSetup();
        SetStatus("Color is not set for " + id + " yet.");
        RefreshButtons();
    }

    private void ShowColorSetup(ColorPhase phase, string text, string yes, string no)
    {
        _colorPhase = phase;
        ColorSetupText.Text = text;
        ColorSetupYes.Content = yes;
        ColorSetupNo.Content = no;
        RefreshButtons();
    }

    private void HideColorSetup() => _colorPhase = ColorPhase.Off;

    private enum ColorPhase
    {
        Off,
        NewClock,
        Usual,
        Other,
        Failed
    }

    /// <summary>Pull the window up if a scan list would hang below the taskbar.</summary>
    private void KeepOnScreen()
    {
        if (!IsLoaded)
            return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing)
                return;
            var work = SystemParameters.WorkArea;
            var bottom = Top + ActualHeight;
            if (bottom > work.Bottom - 8)
                Top = Math.Max(work.Top, work.Bottom - ActualHeight - 8);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Default open: bottom-left, so it does not cover Manual Backup.</summary>
    private void PlaceBottomLeft()
    {
        const double margin = 12;
        if (ActualWidth <= 0 || ActualHeight <= 0)
            UpdateLayout();

        var work = SystemParameters.WorkArea;
        var left = work.Left + margin;
        var top = work.Bottom - ActualHeight - margin;
        if (top < work.Top)
            top = work.Top;
        Left = left;
        Top = top;
    }
}
