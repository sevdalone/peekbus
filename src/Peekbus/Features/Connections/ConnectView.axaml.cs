using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Peekbus.Features.Projects;

namespace Peekbus.Features.Connections;

public sealed partial class ConnectView : UserControl
{
    public ConnectView()
    {
        InitializeComponent();
        SizeChanged += (_, size) => Frame.Classes.Set("low", size.NewSize.Height < 680);
        AttachedToVisualTree += (_, _) => FocusStep();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not ConnectViewModel form) return;
            form.PropertyChanged += (_, change) =>
            {
                if (!IsArrowing() && change.PropertyName is nameof(ConnectViewModel.UsesConnectionString) or nameof(ConnectViewModel.UsesRabbit) or nameof(ConnectViewModel.UsesProject) or nameof(ConnectViewModel.Findings) or nameof(ConnectViewModel.TypesName) or nameof(ConnectViewModel.HasList))
                    Dispatcher.UIThread.Post(FocusStep);
                if (change.PropertyName == nameof(ConnectViewModel.Chosen) && form.Chosen is { } chosen) Found.ScrollIntoView(chosen);
            };
        };
        NamespaceFilter.AddHandler(KeyDownEvent, OnFilterKey, RoutingStrategies.Tunnel);
        foreach (var box in new[] { ConnectionBox, RabbitPasswordBox })
            box.LostFocus += (_, _) => Dispatcher.UIThread.Post(() => HideAgain(box));
    }

    private static void HideAgain(TextBox box)
    {
        if (!box.IsKeyboardFocusWithin && box.InnerRightContent is Button button) button.Content = "Show";
    }

    private bool IsArrowing() => new[] { StringWay, AccountWay }.Any(way => way.IsFocused && way.Classes.Contains(":focus-visible"));

    private void OnReveal(object? sender, RoutedEventArgs click)
    {
        if (sender is not Button button || button.FindAncestorOfType<TextBox>() is not { } box) return;
        var reveals = button.Content is "Show";
        box.Focus();
        box.RevealPassword = reveals;
        button.Content = reveals ? "Hide" : "Show";
    }

    private void FocusStep()
    {
        if (DataContext is not ConnectViewModel form) return;
        Control target = form.UsesConnectionString ? ConnectionBox : form.UsesRabbit ? RabbitAddressBox : form.HasFindings ? Findings : form.UsesProject ? FolderButton : form.IsNaming ? HostBox : form.IsEmpty ? RenewButton : form.IsChoosing ? NamespaceFilter : ConnectButton;
        target.Focus();
    }

    private void OnFilterKey(object? sender, KeyEventArgs key)
    {
        if (DataContext is not ConnectViewModel form || key.Key is not (Key.Up or Key.Down)) return;
        form.Move(key.Key == Key.Down ? 1 : -1);
        key.Handled = true;
    }

    private async void OnChooseFolder(object? sender, RoutedEventArgs click)
    {
        if (TopLevel.GetTopLevel(this) is not { } top || DataContext is not ConnectViewModel form) return;
        var chosen = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose the folder with your code" });
        if (chosen.Count > 0 && chosen[0].TryGetLocalPath() is { } folder) form.LookIn(folder);
    }

    private void OnFindingOpened(object? sender, TappedEventArgs tap)
    {
        if (DataContext is ConnectViewModel form && (tap.Source as Control)?.DataContext is Finding) form.ConnectCommand.Execute(null);
    }

    private void OnNamespaceOpened(object? sender, TappedEventArgs tap)
    {
        if (DataContext is ConnectViewModel form && (tap.Source as Control)?.DataContext is FoundNamespace) form.ConnectCommand.Execute(null);
    }
}
