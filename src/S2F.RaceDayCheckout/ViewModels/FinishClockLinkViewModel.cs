using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using S2F.RaceDayCheckout.Services;

namespace S2F.RaceDayCheckout.ViewModels;

/// <summary>
/// Event-page link to one finish clock: scan, connect, and the live set readout.
/// </summary>
public sealed class FinishClockLinkViewModel : INotifyPropertyChanged
{
    private readonly FinishClockRadio _radio;
    private readonly SynchronizationContext _ui;
    private readonly ObservableCollection<FinishClockRow> _clocks = new();
    private readonly Dictionary<ulong, FinishClockRow> _byAddress = new();
    private string _headline = "No finish clock connected.";
    private bool _showScan = true;
    private bool _showStop;
    private bool _showDisconnect;
    private bool _showList;
    private bool _showOnCards;
    private bool _arming;
    private bool _connecting;
    private bool _detached;

    public FinishClockLinkViewModel(FinishClockRadio radio)
    {
        _radio = radio;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        _radio.Sighted += OnSighted;
        _radio.LinkChanged += OnLinkChanged;
        RefreshChrome();
    }

    public ObservableCollection<FinishClockRow> Clocks => _clocks;

    public string Headline
    {
        get => _headline;
        private set => Set(ref _headline, value);
    }

    public bool ShowScan
    {
        get => _showScan;
        private set => Set(ref _showScan, value);
    }

    public bool ShowStop
    {
        get => _showStop;
        private set => Set(ref _showStop, value);
    }

    public bool ShowDisconnect
    {
        get => _showDisconnect;
        private set => Set(ref _showDisconnect, value);
    }

    public bool ShowList
    {
        get => _showList;
        private set => Set(ref _showList, value);
    }

    /// <summary>Cards offer Set Finish Clock only while a finish clock is connected.</summary>
    public bool ShowOnCards
    {
        get => _showOnCards;
        private set => Set(ref _showOnCards, value);
    }

    public void Detach()
    {
        if (_detached)
            return;
        _detached = true;
        _radio.Sighted -= OnSighted;
        _radio.LinkChanged -= OnLinkChanged;
    }

    public void Scan()
    {
        if (_arming || _connecting || _radio.IsBusy)
            return;
        _clocks.Clear();
        _byAddress.Clear();
        var error = _radio.StartScan();
        Headline = error ?? "Scanning. Stand next to the clock.";
        RefreshChrome();
    }

    public void StopScan()
    {
        _radio.StopScan();
        if (!_arming && !_connecting)
        {
            Headline = _radio.IsConnected
                ? ConnectedHeadline()
                : _clocks.Count == 0
                    ? "No finish clock connected."
                    : "Tap a clock to connect.";
        }

        RefreshChrome();
    }

    public async Task ConnectAsync(FinishClockRow row)
    {
        if (_arming || _connecting || _radio.IsBusy)
            return;
        _connecting = true;
        Headline = "Connecting to " + row.Name + "…";
        RefreshChrome();
        try
        {
            var error = await _radio.ConnectAsync(row.Address, row.Name);
            if (_detached)
                return;
            Headline = error ?? ConnectedHeadline();
        }
        finally
        {
            _connecting = false;
            RefreshChrome();
        }
    }

    public async Task DisconnectAsync()
    {
        if (_arming || _connecting || _radio.IsBusy)
            return;
        await _radio.DisconnectAsync();
        if (_detached)
            return;
        Headline = "No finish clock connected.";
        RefreshChrome();
    }

    public void ShowArm(string headline)
    {
        _arming = true;
        Headline = headline;
        RefreshChrome();
    }

    public void ClearArm(string? hold = null)
    {
        _arming = false;
        Headline = hold ?? (_radio.IsConnected ? ConnectedHeadline() : "No finish clock connected.");
        RefreshChrome();
    }

    private string ConnectedHeadline()
    {
        var name = _radio.ConnectedName;
        return string.IsNullOrWhiteSpace(name) ? "Finish clock connected." : "Finish clock " + name;
    }

    private void OnSighted(ulong address, string name, int rssi)
    {
        _ui.Post(_ =>
        {
            if (_detached)
                return;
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

            if (!_arming && !_connecting && !_radio.IsConnected && _radio.IsScanning)
            {
                Headline = _clocks.Count == 1
                    ? "1 clock nearby. Tap it to connect."
                    : _clocks.Count + " clocks nearby. Tap one to connect.";
            }

            RefreshChrome();
        }, null);
    }

    private void OnLinkChanged(bool up)
    {
        _ui.Post(_ =>
        {
            if (_detached)
                return;
            if (!_arming && !_connecting)
            {
                if (!up && !_radio.IsConnected)
                    Headline = "Finish clock disconnected.";
                else if (_radio.IsConnected)
                    Headline = ConnectedHeadline();
            }

            RefreshChrome();
        }, null);
    }

    private void RefreshChrome()
    {
        var connected = _radio.IsConnected;
        var scanning = _radio.IsScanning;
        ShowScan = !_arming && !_connecting && !scanning && !connected;
        ShowStop = !_arming && !_connecting && scanning;
        ShowDisconnect = !_arming && !_connecting && connected;
        ShowList = !_arming && !_connecting && !connected && _clocks.Count > 0;
        ShowOnCards = connected;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
