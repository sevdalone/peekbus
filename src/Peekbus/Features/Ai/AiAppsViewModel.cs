using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Peekbus.Features.Connections;

namespace Peekbus.Features.Ai;

public sealed partial class AiAppsViewModel(Connection connection, string program, Action<bool> allow, Action close) : ObservableObject
{
    [ObservableProperty]
    private bool _isAllowed = connection.AiMayRead;

    public string Title => $"Let AI apps read {connection.Name}";
    public string SwitchLabel => $"AI apps can read {connection.Name}";
    public bool IsSample => connection.Kind == ConnectionKind.Sample;
    public bool IsReal => !IsSample;
    public IReadOnlyList<AiApp> Apps { get; } = AiApp.For(program);

    [ObservableProperty]
    private AiApp _app = AiApp.For(program)[0];

    partial void OnIsAllowedChanged(bool value) => allow(value);

    [RelayCommand]
    public void Close() => close();
}
