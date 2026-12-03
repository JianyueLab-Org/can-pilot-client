using Avalonia.Controls;
using Avalonia.Input;
using CanClient.ViewModels;

namespace CanClient.Views;

public partial class RadioPanel : UserControl
{
    public RadioPanel() => InitializeComponent();

    private void OnTransmitTapped(object? sender, TappedEventArgs e) =>
        (DataContext as RadioViewModel)?.SelectTransmitCommand.Execute(null);

    private void OnReceiveTapped(object? sender, TappedEventArgs e) =>
        (DataContext as RadioViewModel)?.ToggleReceiveCommand.Execute(null);
}
