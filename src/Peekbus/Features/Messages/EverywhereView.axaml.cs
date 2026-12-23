using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Peekbus.Features.Messages;

public sealed partial class EverywhereView : UserControl
{
    public EverywhereView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            List.Focus();
            FocusSelected();
        }, DispatcherPriority.Loaded);
        List.SelectionChanged += (_, _) => Dispatcher.UIThread.Post(FocusSelected, DispatcherPriority.Loaded);
        List.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        List.DoubleTapped += (_, _) => (DataContext as EverywhereViewModel)?.OpenSelected();
    }

    private void FocusSelected()
    {
        if (List.IsFocused && List.SelectedIndex >= 0) List.ContainerFromIndex(List.SelectedIndex)?.Focus();
    }

    private void OnKey(object? sender, KeyEventArgs key)
    {
        if (key.Key != Key.Enter) return;
        (DataContext as EverywhereViewModel)?.OpenSelected();
        key.Handled = true;
    }
}
