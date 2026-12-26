using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Peekbus.Features.Messages;

public sealed partial class SavedSearchesView : UserControl
{
    public SavedSearchesView()
    {
        InitializeComponent();
        Focusable = true;
        AttachedToVisualTree += (_, _) => FocusFirst();
    }

    public event Action? Finished;

    private void FocusFirst() => Dispatcher.UIThread.Post(() =>
    {
        var first = this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible);
        ((InputElement?)first ?? this).Focus(NavigationMethod.Tab);
    }, DispatcherPriority.Loaded);

    private void OnChanged(object? sender, RoutedEventArgs click) => FocusFirst();

    private void OnUse(object? sender, RoutedEventArgs click)
    {
        if (DataContext is not SavedSearchPicker picker || sender is not Control { DataContext: SavedSearch search }) return;
        Finished?.Invoke();
        picker.UseCommand.Execute(search);
    }
}
