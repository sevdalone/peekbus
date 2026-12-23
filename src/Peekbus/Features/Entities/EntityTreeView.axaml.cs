using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Peekbus.Features.Entities;

public sealed partial class EntityTreeView : UserControl
{
    public EntityTreeView()
    {
        InitializeComponent();
        List.AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Bubble, true);
        List.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs click)
    {
        if (click.InitialPressMouseButton == MouseButton.Left && (click.Source as Control)?.DataContext is EntityRow row) (DataContext as EntityTreeViewModel)?.Toggle(row);
    }

    private void OnKey(object? sender, KeyEventArgs key)
    {
        if (DataContext is not EntityTreeViewModel { Selected: { } row } tree || key.Key is not (Key.Left or Key.Right or Key.Enter)) return;
        if (key.Key == Key.Enter) tree.Toggle(row);
        else tree.SetOpen(row, key.Key == Key.Right);
        key.Handled = true;
    }
}
