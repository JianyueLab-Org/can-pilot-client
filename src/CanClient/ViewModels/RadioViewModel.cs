using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanClient.ViewModels;

/// <summary>
/// 单个无线电（COM1/COM2）的显示状态。点 TX 灯在模拟器里选它发话，点 RX 灯开 / 关它的接收；
/// 两个回调返回 null 表示成功，否则是要显示给用户的原因。
/// </summary>
public sealed partial class RadioViewModel(
    string name,
    string frequency,
    int radio = 0,
    Func<int, string?>? selectTransmit = null,
    Func<int, string?>? toggleReceive = null,
    Action<string>? error = null) : ViewModelBase
{
    public string Name { get; } = name;
    public int Radio { get; } = radio;

    [ObservableProperty]
    private string _frequency = frequency;

    [ObservableProperty]
    private bool _isTransmitting;

    [ObservableProperty]
    private bool _isReceiving;

    [ObservableProperty]
    private bool _isTransmitEnabled = true;

    /// <summary>模拟器音频面板上这一路的接收开着。</summary>
    [ObservableProperty]
    private bool _isReceiveEnabled = true;

    /// <summary>机模里的音量旋钮，"80%"；读不到时为空。</summary>
    [ObservableProperty]
    private string _volumeText = "";

    public string TransmitTip => $"发话电台（点击在模拟器里选 {Name} 发话）";
    public string ReceiveTip => $"接收（点击开 / 关 {Name} 的接收）";

    [RelayCommand]
    private void SelectTransmit()
    {
        if (selectTransmit?.Invoke(Radio) is { } problem)
            error?.Invoke(problem);
    }

    [RelayCommand]
    private void ToggleReceive()
    {
        if (toggleReceive?.Invoke(Radio) is { } problem)
            error?.Invoke(problem);
    }
}
