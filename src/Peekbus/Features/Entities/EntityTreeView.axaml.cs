using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Peekbus.Features.Entities;

public sealed partial class EntityTreeView : UserControl
{
    private static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(60);
    private EntityTreeViewModel? _tree;
    private EntityRow? _hovered;

    public EntityTreeView()
    {
        InitializeComponent();
        List.AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Bubble, true);
        List.PointerMoved += OnMoved;
        List.PointerExited += (_, _) => _hovered = null;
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

    private void OnMoved(object? sender, PointerEventArgs move)
    {
        var row = (move.Source as Control)?.DataContext as EntityRow;
        if (row == _hovered) return;
        _hovered = row;
        if (row is not null) DispatcherTimer.RunOnce(() => { if (_hovered == row) _tree?.Hover(row); }, Rest);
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
