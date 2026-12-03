using Avalonia.Controls;
using Avalonia.Input;
using CanClient.ViewModels;

namespace CanClient.Views;

public partial class RadioPanel : UserControl
{
    public RadioPanel() => InitializeComponent();

    // 灯在可拖动的工具栏里：按下就处理并标记 Handled，免得冒泡到工具栏开始拖窗口
    private void OnTransmitPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        e.Handled = true;
        (DataContext as RadioViewModel)?.SelectTransmitCommand.Execute(null);
    }

    private void OnReceivePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        e.Handled = true;
        (DataContext as RadioViewModel)?.ToggleReceiveCommand.Execute(null);
    }
}
