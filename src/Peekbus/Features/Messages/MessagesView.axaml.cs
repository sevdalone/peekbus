using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
            SearchBox.Width = Math.Clamp(change.NewSize.Width - 270, 120, 260);
        };
        Table.AddHandler(KeyDownEvent, OnTableKey, RoutingStrategies.Tunnel);
    }

    public event Action? EditAsked;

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
