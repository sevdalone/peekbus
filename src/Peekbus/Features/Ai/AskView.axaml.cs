using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Peekbus.Features.Ai;

public sealed partial class AskView : UserControl
{
    private const double NearEnd = 60;
    private AskViewModel? _followed;

    public AskView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Follow(DataContext as AskViewModel);
        DetachedFromVisualTree += (_, _) => Follow(null);
        QuestionBox.KeyDown += OnQuestionKey;
        KeyBox.KeyDown += OnKeyKey;
        Scroller.ScrollChanged += (_, change) =>
        {
            var wasAtEnd = Scroller.Offset.Y - change.OffsetDelta.Y + Scroller.Viewport.Height - change.ViewportDelta.Y >= Scroller.Extent.Height - change.ExtentDelta.Y - NearEnd;
            if (change.ExtentDelta.Y > 0 && wasAtEnd && _followed is { IsWorking: true }) Scroller.ScrollToEnd();
        };
    }

    private void Follow(AskViewModel? ask)
    {
        if (_followed is not null) _followed.PropertyChanged -= OnChanged;
        _followed = ask;
        if (ask is null) return;
        ask.PropertyChanged += OnChanged;
        FocusStep();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName is nameof(AskViewModel.CanAsk) or nameof(AskViewModel.IsSettingUp)) FocusStep();
        if (change.PropertyName == nameof(AskViewModel.IsWorking) && _followed is { IsWorking: true }) Dispatcher.UIThread.Post(Scroller.ScrollToEnd, DispatcherPriority.Loaded);
    }

    private void FocusStep() => Dispatcher.UIThread.Post(() =>
    {
        if (_followed is not { } ask) return;
        if (ask.CanAsk) QuestionBox.Focus();
        else if (ask.NeedsPermission) AllowButton.Focus();
    }, DispatcherPriority.Loaded);

    private void OnQuestionKey(object? sender, KeyEventArgs key)
    {
        if (key.Key != Key.Enter || _followed is not { } ask) return;
        if (ask.AskCommand.CanExecute(null)) ask.AskCommand.Execute(null);
        key.Handled = true;
    }

    private void OnKeyKey(object? sender, KeyEventArgs key)
    {
        if (key.Key != Key.Enter || _followed is not { } ask) return;
        if (ask.SaveKeyCommand.CanExecute(null)) ask.SaveKeyCommand.Execute(null);
        key.Handled = true;
    }

    private async void OnLink(object? sender, RoutedEventArgs click)
    {
        if (sender is Button { Tag: string address } && TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(new Uri(address));
    }
}
