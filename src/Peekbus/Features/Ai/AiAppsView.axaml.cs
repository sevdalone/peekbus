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

    private async void OnCopy(object? sender, RoutedEventArgs click)
    {
        if (sender is not Button { Tag: string text } button || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(text);
        button.Content = "Copied";
        await Task.Delay(CopiedShows);
        button.Content = "Copy";
    }
}
