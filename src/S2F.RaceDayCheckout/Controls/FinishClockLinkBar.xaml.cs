using System.Windows;
using System.Windows.Controls;
using S2F.RaceDayCheckout.ViewModels;

namespace S2F.RaceDayCheckout.Controls;

public partial class FinishClockLinkBar : UserControl
{
    public FinishClockLinkBar()
    {
        InitializeComponent();
    }

    private FinishClockLinkViewModel? Link => DataContext as FinishClockLinkViewModel;

    private void Scan_Click(object sender, RoutedEventArgs e) => Link?.Scan();

    private void StopScan_Click(object sender, RoutedEventArgs e) => Link?.StopScan();

    private async void Clock_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FinishClockRow row })
            await (Link?.ConnectAsync(row) ?? Task.CompletedTask);
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e) =>
        await (Link?.DisconnectAsync() ?? Task.CompletedTask);
}
