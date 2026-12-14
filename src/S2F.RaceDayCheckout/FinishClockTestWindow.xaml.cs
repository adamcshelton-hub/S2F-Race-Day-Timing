using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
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
    private bool _busy;
    private bool _closing;
    private CancellationTokenSource? _steps;

    public FinishClockTestWindow(FinishClockRadio radio, FinishClockColorList colors)
    {
        _radio = radio;
        _colors = colors;
        InitializeComponent();
        ClockList.ItemsSource = _clocks;
        _radio.Sighted += OnSighted;
        _radio.Logged += OnLogged;
        _radio.LinkChanged += OnLinkChanged;
        RefreshButtons();
        _ = LoadColorsAsync();
    }

    private void Scan_Click(object sender, RoutedEventArgs e)
    {
        _clocks.Clear();
        _byAddress.Clear();
        var error = _radio.StartScan();
        if (error is not null)
        {
            SetStatus(error);
            AppendLog(error);
        }
        else
        {
            SetStatus("Scanning. Stand next to the clock.");
            AppendLog("Scanning.");
        }

        RefreshButtons();
    }

    private void StopScan_Click(object sender, RoutedEventArgs e)
    {
        _radio.StopScan();
        SetStatus(_radio.IsConnected
            ? "Connected to " + _radio.ConnectedName + "."
            : "Scan stopped.");
        AppendLog("Scan stopped.");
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
            SetStatus("Disconnected.");
            AppendLog("Disconnected.");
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

    private void Window_Closed(object sender, EventArgs e)
    {
        _closing = true;
        _steps?.Cancel();
        _radio.Sighted -= OnSighted;
        _radio.Logged -= OnLogged;
        _radio.LinkChanged -= OnLinkChanged;
    }

    private async Task ConnectSelectedAsync()
    {
        if (_busy || ClockList.SelectedItem is not FinishClockRow row)
            return;
        _busy = true;
        RefreshButtons();
        SetStatus("Connecting to " + row.Name + "…");
        AppendLog("Connecting to " + row.Name + ".");
        try
        {
            var error = await _radio.ConnectAsync(row.Address, row.Name);
            if (_closing)
                return;
            if (error is not null)
            {
                SetStatus(error);
                AppendLog(error);
            }
            else
                SetStatus("Connected to " + row.Name + ". Enter a time, then Set Count Down.");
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

    private async Task SendStepsAsync(IReadOnlyList<FinishClockProtocol.Step> steps, string label)
    {
        if (_busy || !_radio.IsConnected || !_radio.TryBeginWork())
        {
            if (_radio.IsBusy)
                SetStatus("The finish clock is already being set.");
            return;
        }
        _busy = true;
        _steps = new CancellationTokenSource();
        RefreshButtons();
        SetStatus(label + "…");
        AppendLog(label + ".");
        try
        {
            var result = await _radio.SendStepsAsync(
                steps,
                label,
                (current, total) => Dispatcher.BeginInvoke(() =>
                {
                    if (!_closing)
                        SetStatus(label + ", step " + current + " of " + total + ".");
                }),
                _steps.Token);
            if (_closing)
                return;
            SetStatus(result);
            AppendLog(result);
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
        RefreshButtons();
        try
        {
            var result = await _radio.SendAsync(key, label);
            if (_closing)
                return;
            SetStatus(result);
            AppendLog(result);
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

    private void OnLogged(string line)
    {
        if (_closing)
            return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnLogged(line));
            return;
        }

        AppendLog(line);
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

        if (!up && !_radio.IsConnected && StatusText.Text.StartsWith("Connected", StringComparison.Ordinal))
            SetStatus("Disconnected.");
        RefreshButtons();
    }

    private void RefreshButtons()
    {
        var scanning = _radio.IsScanning;
        var connected = _radio.IsConnected;
        ScanButton.IsEnabled = !_busy && !scanning;
        StopScanButton.IsEnabled = !_busy && scanning;
        ConnectButton.IsEnabled = !_busy && ClockList.SelectedItem is FinishClockRow;
        DisconnectButton.IsEnabled = !_busy && _radio.CanDisconnect;
        var keys = !_busy && connected;
        PowerButton.IsEnabled = keys;
        StartButton.IsEnabled = keys;
        StopButton.IsEnabled = keys;
        BrightnessButton.IsEnabled = keys;
        ColorButton.IsEnabled = keys
            && FinishClockProtocol.ColorKey(_radio.ConnectedName, _colors.Choices) is not null;
        SetDownButton.IsEnabled = keys;
        SetUpButton.IsEnabled = keys;
        ClearButton.IsEnabled = keys;
    }

    private async Task LoadColorsAsync()
    {
        var ok = await _colors.RefreshAsync();
        if (_closing)
            return;
        await Dispatcher.InvokeAsync(() =>
        {
            AppendLog(ok
                ? "Loaded clock colors from staffing."
                : "Could not load clock colors from staffing. Known clocks still work.");
            RefreshButtons();
        });
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private void AppendLog(string line)
    {
        LogBox.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }
}
