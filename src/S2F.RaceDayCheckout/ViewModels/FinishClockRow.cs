using System.ComponentModel;

namespace S2F.RaceDayCheckout.ViewModels;

public sealed class FinishClockRow : INotifyPropertyChanged
{
    public FinishClockRow(ulong address, string name, int rssi)
    {
        Address = address;
        Name = name;
        Rssi = rssi;
    }

    public ulong Address { get; }
    public string Name { get; private set; }
    public int Rssi { get; private set; }
    public string Label => Name + "    " + Rssi + " dBm";

    public void Update(string name, int rssi)
    {
        if (Name == name && Rssi == rssi)
            return;
        Name = name;
        Rssi = rssi;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Rssi)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
