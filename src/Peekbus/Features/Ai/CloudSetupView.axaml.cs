using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Peekbus.Features.Ai;

public sealed partial class CloudSetupView : UserControl
{
    public CloudSetupView()
    {
        InitializeComponent();
        foreach (var box in new[] { AddressBox, ModelBox, KeyBox }) box.KeyDown += OnBoxKey;
        Problem.SizeChanged += (_, _) => Problem.BringIntoView();
    }

    private void OnBoxKey(object? sender, KeyEventArgs key)
    {
        if (key.Key != Key.Enter || DataContext is not CloudSetupViewModel setup) return;
        if (setup.SaveKeyCommand.CanExecute(null)) setup.SaveKeyCommand.Execute(null);
        key.Handled = true;
    }

    private async void OnLink(object? sender, RoutedEventArgs click)
    {
        if (sender is Button { Tag: string address } && TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(new Uri(address));
    }
}
