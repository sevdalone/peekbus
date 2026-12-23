using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace Peekbus.Features.Ai;

public sealed partial class AiAppsView : UserControl
{
    private static readonly TimeSpan CopiedShows = TimeSpan.FromSeconds(2);

    public AiAppsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => DoneButton.Focus();
    }

    private void OnAppShown(object? sender, Avalonia.VisualTreeAttachmentEventArgs shown)
    {
        if (sender is RadioButton { DataContext: AiApp app } button && DataContext is AiAppsViewModel apps) button.IsChecked = app == apps.App;
    }

    private void OnApp(object? sender, RoutedEventArgs change)
    {
        if (sender is RadioButton { IsChecked: true, DataContext: AiApp app } && DataContext is AiAppsViewModel apps) apps.App = app;
    }

    private async void OnCopy(object? sender, RoutedEventArgs click)
    {
        if (sender is not Button { Tag: string text } button || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(text);
        button.Content = "Copied";
        await Task.Delay(CopiedShows);
        button.Content = "Copy";
    }
}
