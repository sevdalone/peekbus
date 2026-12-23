using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Peekbus.Features.Entities;

public sealed partial class EntityTreeView : UserControl
{
    private EntityTreeViewModel? _tree;

    public EntityTreeView()
    {
        InitializeComponent();
        List.AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Bubble, true);
        List.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) =>
        {
            if (_tree is not null)
            {
                _tree.Sorted -= ShowTop;
                _tree.Revealed -= Reveal;
            }
            _tree = DataContext as EntityTreeViewModel;
            if (_tree is null) return;
            _tree.Sorted += ShowTop;
            _tree.Revealed += Reveal;
        };
    }

    private void Reveal(EntityRow row) => Dispatcher.UIThread.Post(() => List.ScrollIntoView(row), DispatcherPriority.Background);

    private void ShowTop() => Dispatcher.UIThread.Post(() => List.Scroll?.Offset = default, DispatcherPriority.Background);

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
