using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Peekbus.Features.Commands;
using Peekbus.Features.Connections;
using Peekbus.Platform;

namespace Peekbus.Features.Shell;

public sealed partial class MainWindow : Window
{
    private const int LongestRepeatDelay = 2_000;
    private long _enterDown;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _live = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _pace = new() { Interval = TimeSpan.FromSeconds(0.5) };
    private static readonly TimeSpan LeastAway = TimeSpan.FromMinutes(1);
    private const int AwayPace = 3;
    private TimeSpan _sinceCounts;
    private bool _mayClose;

    public MainWindow()
    {
        InitializeComponent();
        TitleContent.Margin = OperatingSystem.IsMacOS() ? new Thickness(82, 0, 12, 0) : new Thickness(12, 0, 150, 0);
        Columns.ColumnDefinitions[0].MinWidth = 180;
        Columns.ColumnDefinitions[2].MinWidth = 340;
        Columns.ColumnDefinitions[4].MinWidth = 340;
        SizeChanged += (_, change) => CommandBox.Width = Math.Clamp(change.NewSize.Width - 630, 340, 520);
        CommandKey.Text = OperatingSystem.IsMacOS() ? "⌘K" : "Ctrl K";
        About.SettingsAsked += ShowSettings;
        SendKey.Text = OperatingSystem.IsMacOS() ? "⌘Enter" : "Ctrl Enter";
        CommandBox.GotFocus += (_, _) => Shell?.Commands.Open();
        CommandBox.LostFocus += (_, _) => Shell?.Commands.Close();
        CommandBox.AddHandler(KeyDownEvent, OnCommandKey, RoutingStrategies.Tunnel);
        CommandList.AddHandler(PointerPressedEvent, OnSuggestion, RoutingStrategies.Tunnel);
        Messages.EditAsked += () => Inspector.FocusEditor();
        AddHandler(KeyUpEvent, (_, key) => _enterDown = key.Key is Key.Enter or Key.LWin or Key.RWin ? 0 : _enterDown, RoutingStrategies.Tunnel, true);
        Deactivated += (_, _) => _enterDown = 0;
        AddHandler(KeyDownEvent, OnWindowKey, RoutingStrategies.Tunnel);
        TitleBar.PointerPressed += (_, press) =>
        {
            if (press.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else BeginMoveDrag(press);
        };
        DataContextChanged += (_, _) => Follow();
        Closing += OnClosing;
        _clock.Tick += OnTick;
        _pace.Tick += (_, _) => Shell?.CheckPace();
        _live.Tick += (_, _) =>
        {
            if (WindowState != WindowState.Minimized && Shell is { IsReadingEntity: true } shell) _ = shell.Messages.CatchUp();
        };
        Activated += (_, _) => Attention.Clear(this);
        Opened += (_, _) =>
        {
            _clock.Start();
            _pace.Start();
            _live.Start();
        };
        Closed += (_, _) =>
        {
            Shell?.Updates.Watch(false);
            _clock.Stop();
            Shell?.EndOpening();
            _pace.Stop();
            _live.Stop();
        };
    }

    public void ComeForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void ShowAbout() => AboutButton.Flyout?.ShowAt(AboutButton);

    public void ShowSettings()
    {
        AboutButton.Flyout?.Hide();
        Shell?.ShowSettingsCommand.Execute(null);
    }

    private ShellViewModel? Shell => DataContext as ShellViewModel;

    private void Follow()
    {
        if (Shell is not { } shell) return;
        shell.ExportAsked += () => Dispatcher.UIThread.Post(Messages.AskExport, DispatcherPriority.Background);
        shell.ImportAsked += () => Dispatcher.UIThread.Post(Messages.AskImport, DispatcherPriority.Background);
        shell.Alerted += alert =>
        {
            if (!IsActive) Attention.Ask(this, alert.Total, $"{shell.ConnectionName}: {alert.Text}");
        };
        shell.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(ShellViewModel.Plan) && shell.Plan is null || change.PropertyName == nameof(ShellViewModel.Compose) && shell.Compose is null || change.PropertyName == nameof(ShellViewModel.Settings) && shell.Settings is null) Dispatcher.UIThread.Post(ReturnFocus, DispatcherPriority.Loaded);
            if (change.PropertyName == nameof(ShellViewModel.Question) && shell.Question is not null) Dispatcher.UIThread.Post(() => StayButton.Focus(), DispatcherPriority.Loaded);
        };
    }

    private void ReturnFocus()
    {
        if (FocusManager?.GetFocusedElement() is null or Window) Messages.FocusTable();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs closing)
    {
        if (_mayClose || Shell is not { } shell || closing.CloseReason == WindowCloseReason.OSShutdown) return;
        closing.Cancel = !shell.MayLeave("Quit anyway", () =>
        {
            _mayClose = true;
            Close();
        });
    }

    private void OnTick(object? sender, EventArgs tick)
    {
        if (Shell is not { } shell) return;
        shell.Tick();
        _sinceCounts += _clock.Interval;
        var pace = shell.CountsEvery * AwayPace;
        if (!IsActive && !shell.IsWatching || _sinceCounts < (IsActive ? shell.CountsEvery : pace > LeastAway ? pace : LeastAway) || shell.IsRefreshing || shell.Plan is { IsRunning: true }) return;
        _sinceCounts = TimeSpan.Zero;
        _ = shell.RefreshCounts();
    }

    private bool IsHeldEnter(KeyEventArgs key)
    {
        if (key.Key != Key.Enter) return false;
        var isHeld = _enterDown != 0 && Environment.TickCount64 - _enterDown < LongestRepeatDelay;
        _enterDown = Environment.TickCount64;
        return isHeld && (key.KeyModifiers != KeyModifiers.None || key.Source is not AvaloniaEdit.Editing.TextArea);
    }

    private void OnWindowKey(object? sender, KeyEventArgs key)
    {
        if (IsHeldEnter(key))
        {
            key.Handled = true;
            return;
        }
        if (Shell is not { } shell) return;
        if (key.Key == Key.Escape && (key.Source as Control)?.FindLogicalAncestorOfType<ComboBox>(true) is { IsDropDownOpen: true }) return;
        var command = Shortcuts.Command;
        switch (key.Key)
        {
            case Key.K when key.KeyModifiers == command && shell.IsConnected:
                CommandBox.Focus();
                break;
            case Key.F when key.KeyModifiers == command && shell.IsWorking:
                Messages.FocusSearch();
                break;
            case Key.R when key.KeyModifiers == command:
                shell.RefreshCommand.Execute(null);
                break;
            case Key.N when key.KeyModifiers == command && shell is { IsConnected: true, IsWorking: true, Compose: null }:
                shell.NewMessage();
                break;
            case Key.E when key.KeyModifiers == command && shell.CanExport:
                Messages.AskExport();
                break;
            case Key.I when key.KeyModifiers == command && shell.CanImport:
                Messages.AskImport();
                break;
            case Key.OemComma when key.KeyModifiers == command:
                ShowSettings();
                break;
            case Key.Enter when key.KeyModifiers == command && shell is { IsWorking: true, Compose: { } draft }:
                draft.RunCommand.Execute(null);
                break;
            case Key.Escape when shell.Commands.IsOpen:
                Messages.FocusTable();
                break;
            case Key.Escape when shell.IsAsking:
                shell.DismissQuestionCommand.Execute(null);
                break;
            case Key.Escape when shell.AiApps is { } page:
                page.Close();
                if (shell.IsWorking) Messages.FocusTable();
                break;
            case Key.Escape when shell.Settings is { } settings:
                settings.Close();
                break;
            case Key.Escape when shell.Connect is { IsChecking: true } busy:
                busy.StopCommand.Execute(null);
                break;
            case Key.Escape when shell is { IsConnected: true, Connect: { IsChecking: false } form }:
                form.CancelCommand.Execute(null);
                break;
            case Key.Escape when shell.Everywhere is { } everywhere:
                everywhere.Close();
                Messages.FocusTable();
                break;
            case Key.Escape when shell is { Removed: not null, Plan: { IsRunning: false } sending }:
                sending.Close();
                break;
            case Key.Escape when shell is { Removed: { } removed, Plan: null }:
                removed.Close();
                Messages.FocusTable();
                break;
            case Key.Escape when shell.Compare is { } comparison:
                comparison.Close();
                Messages.FocusTable();
                break;
            case Key.Escape when shell.Pair is { } pair:
                pair.Close();
                Messages.FocusTable();
                break;
            case Key.Escape when shell.Flow is { } map:
                if (map.Selected is not null) map.Selected = null;
                else if (map.HasTrace) map.ClearTraceCommand.Execute(null);
                else
                {
                    map.Close();
                    Messages.FocusTable();
                }
                break;
            case Key.Escape when shell.Ask is { } ask:
                if (ask.IsWorking) ask.Stop();
                else if (ask.WantsSetup) ask.WantsSetup = false;
                else
                {
                    ask.Close();
                    Messages.FocusTable();
                }
                break;
            case Key.Escape when shell.Compose is { } open:
                open.Close();
                Messages.FocusTable();
                break;
            case Key.Escape when shell.Plan is { IsRunning: false } plan:
                plan.Close();
                Messages.FocusTable();
                break;
            case Key.Escape when shell.Messages.IsBulkEditing:
                shell.LeaveTogether();
                if (!shell.IsAsking) Messages.FocusTable();
                break;
            case Key.Escape when shell is { IsShowingDetails: true, Details: { } details }:
                details.Close();
                Messages.FocusTable();
                break;
            case Key.Escape when Inspector.IsKeyboardFocusWithin:
                Messages.FocusTable();
                break;
            default:
                return;
        }
        key.Handled = true;
    }

    private void OnCommandKey(object? sender, KeyEventArgs key)
    {
        if (Shell is not { } shell) return;
        switch (key.Key)
        {
            case Key.Down:
                shell.Commands.Move(1);
                break;
            case Key.Up:
                shell.Commands.Move(-1);
                break;
            case Key.Enter:
                shell.Commands.RunSelected();
                Messages.FocusTable();
                break;
            default:
                return;
        }
        key.Handled = true;
    }

    private void OnSuggestion(object? sender, PointerPressedEventArgs press)
    {
        if ((press.Source as Control)?.DataContext is not Suggestion suggestion || Shell is not { } shell) return;
        press.Handled = true;
        shell.Commands.Run(suggestion);
        Messages.FocusTable();
    }

    private async void OnShowCrash(object? sender, RoutedEventArgs click)
    {
        if (Shell is { HasCrashed: true } shell) await Launcher.LaunchFileInfoAsync(new FileInfo(shell.CrashPath));
    }

    private async void OnOpenVersion(object? sender, RoutedEventArgs click)
    {
        if (Shell?.Updates.Page is { } page) await Launcher.LaunchUriAsync(page);
    }

    private async void OnOpenExport(object? sender, RoutedEventArgs click)
    {
        if (Shell?.Export.Result is { IsDone: true } done && Path.GetDirectoryName(done.File) is { } folder) await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder));
    }

    private void OnConnection(object? sender, RoutedEventArgs click)
    {
        if (sender is Control { DataContext: Connection connection } && Shell is { } shell) shell.UseCommand.Execute(connection);
        ConnectionButton.Flyout?.Hide();
    }

    private void OnAddNamespace(object? sender, RoutedEventArgs click) => RunFromMenu(shell => shell.ShowConnectCommand.Execute(null));

    private void OnAiApps(object? sender, RoutedEventArgs click) => RunFromMenu(shell => shell.ShowAiAppsCommand.Execute(null));

    private void OnCompare(object? sender, RoutedEventArgs click) => RunFromMenu(shell => shell.ShowCompareCommand.Execute(null));

    private void OnMarkProduction(object? sender, RoutedEventArgs click) => RunFromMenu(shell => shell.ToggleProductionCommand.Execute(null));

    private void OnForgetNamespace(object? sender, RoutedEventArgs click) => RunFromMenu(shell => shell.RemoveConnectionCommand.Execute(null));

    private void RunFromMenu(Action<ShellViewModel> action)
    {
        ConnectionButton.Flyout?.Hide();
        if (Shell is { } shell) action(shell);
    }
}
