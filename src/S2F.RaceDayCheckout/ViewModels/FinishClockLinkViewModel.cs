using System.ComponentModel;
using System.Runtime.CompilerServices;
using S2F.RaceDayCheckout.Services;

namespace S2F.RaceDayCheckout.ViewModels;

/// <summary>
/// Timing-page notice that a finish clock is connected. Scan and the other
/// clock controls live in the Finish Clock window.
/// </summary>
public sealed class FinishClockLinkViewModel : INotifyPropertyChanged
{
    private readonly FinishClockRadio _radio;
    private readonly SynchronizationContext _ui;
    private string _headline = "No finish clock connected.";
    private bool _showOnCards;
    private bool _detached;

    public FinishClockLinkViewModel(FinishClockRadio radio)
    {
        _radio = radio;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        _radio.LinkChanged += OnLinkChanged;
        ApplyLink();
    }

    public string Headline
    {
        get => _headline;
        private set => Set(ref _headline, value);
    }

    /// <summary>Cards offer Set LED Clock only while a finish clock is connected.</summary>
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
        _radio.LinkChanged -= OnLinkChanged;
    }

    private void OnLinkChanged(bool up)
    {
        _ui.Post(_ =>
        {
            if (_detached)
                return;
            ApplyLink();
        }, null);
    }

    private void ApplyLink()
    {
        var connected = _radio.IsConnected;
        ShowOnCards = connected;
        if (!connected)
        {
            Headline = "No finish clock connected.";
            return;
        }

        var name = _radio.ConnectedName;
        Headline = string.IsNullOrWhiteSpace(name) ? "Finish clock connected." : "Finish clock " + name;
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
