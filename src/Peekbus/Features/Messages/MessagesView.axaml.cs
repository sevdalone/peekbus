using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Peekbus.Features.Shell;

namespace Peekbus.Features.Messages;

public sealed partial class MessagesView : UserControl
{
    public MessagesView()
    {
        InitializeComponent();
        SizeChanged += (_, change) =>
        {
            Classes.Set("narrow", change.NewSize.Width < 620);
            SearchBox.Width = Math.Clamp(change.NewSize.Width - 236, 120, 260);
        };
        Table.AddHandler(KeyDownEvent, OnTableKey, RoutingStrategies.Tunnel);
        Table.SelectionChanged += (_, _) => Dispatcher.UIThread.Post(KeepFocus, DispatcherPriority.Loaded);
        Table.AddHandler(PointerPressedEvent, OnTablePress, RoutingStrategies.Tunnel);
        SearchBox.AddHandler(KeyDownEvent, OnSearchKey, RoutingStrategies.Tunnel);
    }

    public event Action? EditAsked;

    private void KeepFocus()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (IsEffectivelyVisible && Table.SelectedIndex >= 0 && (focused is null or TopLevel || focused == Table)) FocusTable();
    }

    public void FocusTable()
    {
        if (Table.SelectedIndex >= 0) Table.ContainerFromIndex(Table.SelectedIndex)?.Focus(NavigationMethod.Directional);
        else Table.Focus();
    }

    public void FocusSearch() => SearchBox.Focus();

    private void OnChip(object? sender, RoutedEventArgs click)
    {
        if (sender is Control { DataContext: ErrorChip chip } && DataContext is ShellViewModel shell) shell.Messages.ToggleChipCommand.Execute(chip);
    }

    private void OnTablePress(object? sender, PointerPressedEventArgs press)
    {
        if (press.KeyModifiers == KeyModifiers.Shift && (press.Source as Control)?.DataContext is MessageRow row) (DataContext as ShellViewModel)?.Messages.CheckThrough(row);
    }

    private void OnSearchKey(object? sender, KeyEventArgs key)
    {
        if (key.Key is not (Key.Escape or Key.Down or Key.Enter) || DataContext is not ShellViewModel shell) return;
        if (key.Key == Key.Escape) shell.Messages.Search = "";
        FocusTable();
        key.Handled = true;
    }

    private void OnTableKey(object? sender, KeyEventArgs key)
    {
        if (DataContext is not ShellViewModel shell) return;
        var command = Shortcuts.Command;
        switch (key.Key)
        {
            case Key.Space when key.KeyModifiers == KeyModifiers.None:
                shell.Messages.ToggleSelected();
                break;
            case Key.A when key.KeyModifiers == command && shell.Messages.CanChange:
                shell.Messages.CheckAll(true);
                break;
            case Key.Down or Key.Up when key.KeyModifiers == KeyModifiers.Shift:
                var next = Table.SelectedIndex + (key.Key == Key.Down ? 1 : -1);
                if (next < 0 || next >= shell.Messages.Rows.Count) return;
                shell.Messages.CheckThrough(shell.Messages.Rows[next]);
                Table.SelectedIndex = next;
                Table.ScrollIntoView(next);
                FocusTable();
                break;
            case Key.E when key.KeyModifiers == KeyModifiers.None:
                EditAsked?.Invoke();
                break;
            case Key.R when key.KeyModifiers == KeyModifiers.None:
                shell.PlanResend();
                break;
            case Key.Delete or Key.Back when key.KeyModifiers == KeyModifiers.None:
                shell.PlanDelete();
                break;
            default:
                return;
        }
        key.Handled = true;
    }
}
