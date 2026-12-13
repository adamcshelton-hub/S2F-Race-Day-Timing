using System.Windows;
using System.Windows.Controls;
using S2F.RaceDayCheckout.ViewModels;

namespace S2F.RaceDayCheckout.Controls;

public partial class FinishClockLinkBar : UserControl
{
    private bool _pickOpen;

    public FinishClockLinkBar()
    {
        InitializeComponent();
    }

    private FinishClockLinkViewModel? Link => DataContext as FinishClockLinkViewModel;

    private void Scan_Click(object sender, RoutedEventArgs e) => Link?.Scan();

    private void StopScan_Click(object sender, RoutedEventArgs e) => Link?.StopScan();

    private void ClockPick_DropDownOpened(object sender, EventArgs e) => _pickOpen = true;

    private async void ClockPick_DropDownClosed(object sender, EventArgs e)
    {
        if (!_pickOpen)
            return;
        _pickOpen = false;
        if (ClockPick.SelectedItem is FinishClockRow row)
            await (Link?.ConnectAsync(row) ?? Task.CompletedTask);
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e) =>
        await (Link?.DisconnectAsync() ?? Task.CompletedTask);
}
