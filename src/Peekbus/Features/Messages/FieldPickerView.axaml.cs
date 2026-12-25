using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Peekbus.Features.Messages;

public sealed partial class FieldPickerView : UserControl
{
    public FieldPickerView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => FieldSearch.Focus(), DispatcherPriority.Loaded);
        FieldSearch.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        FieldList.SelectionChanged += (_, _) =>
        {
            if (FieldList.SelectedItem is { } chosen) FieldList.ScrollIntoView(chosen);
        };
        FieldList.AddHandler(PointerReleasedEvent, (_, release) =>
        {
            if (release.Source is Control { DataContext: FieldChoice choice }) Pick(choice);
        }, RoutingStrategies.Bubble, true);
    }

    public event Action? Finished;

    private void Pick(FieldChoice? choice)
    {
        if (DataContext is not FieldPicker picker || choice is not { MayPick: true }) return;
        picker.Pick(choice);
        if (picker.PicksOne) Finished?.Invoke();
    }

    private void OnKey(object? sender, KeyEventArgs key)
    {
        if (DataContext is not FieldPicker picker) return;
        switch (key.Key)
        {
            case Key.Down: picker.Move(1); break;
            case Key.Up: picker.Move(-1); break;
            case Key.Enter: Pick(picker.Selected); break;
            default: return;
        }
        key.Handled = true;
    }
}
