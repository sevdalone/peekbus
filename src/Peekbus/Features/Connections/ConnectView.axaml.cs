using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace Peekbus.Features.Connections;

public sealed partial class ConnectView : UserControl
{
    public ConnectView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => FocusStep();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not ConnectViewModel form) return;
            form.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName is nameof(ConnectViewModel.UsesConnectionString) or nameof(ConnectViewModel.UsesRabbit) or nameof(ConnectViewModel.TypesName) or nameof(ConnectViewModel.HasList))
                    Dispatcher.UIThread.Post(FocusStep);
                if (change.PropertyName == nameof(ConnectViewModel.Chosen) && form.Chosen is { } chosen) Found.ScrollIntoView(chosen);
            };
        };
        NamespaceFilter.AddHandler(KeyDownEvent, OnFilterKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    private void FocusStep()
    {
        if (DataContext is not ConnectViewModel form) return;
        Control target = form.UsesConnectionString ? ConnectionBox : form.UsesRabbit ? RabbitAddressBox : form.IsNaming ? HostBox : form.IsEmpty ? RenewButton : form.IsChoosing ? NamespaceFilter : ConnectButton;
        target.Focus();
    }

    private void OnFilterKey(object? sender, KeyEventArgs key)
    {
        if (DataContext is not ConnectViewModel form || key.Key is not (Key.Up or Key.Down)) return;
        form.Move(key.Key == Key.Down ? 1 : -1);
        key.Handled = true;
    }

    private void OnNamespaceOpened(object? sender, TappedEventArgs tap)
    {
        if (DataContext is ConnectViewModel form && (tap.Source as Control)?.DataContext is FoundNamespace) form.ConnectCommand.Execute(null);
    }
}
