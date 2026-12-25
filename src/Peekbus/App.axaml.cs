using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Peekbus.Features.Ai;
using Peekbus.Features.Connections;
using Peekbus.Features.Docker;
using Peekbus.Features.Settings;
using Peekbus.Features.Shell;
using Peekbus.Features.Terminal;
using Peekbus.Features.Updates;
using Peekbus.Platform;

namespace Peekbus;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var folder = AppFolder.Default();
            Show(new PreferenceStore(folder).Read().Look);
            var account = new MicrosoftSignIn(folder);
            var secrets = SecretStore.ForThisSystem();
            var store = new ConnectionStore(folder, secrets, ConnectionStore.Using(account));
            var shell = new ShellViewModel(store, folder, new NamespaceFinder(account, () => new SocketsHttpHandler()), account, new AiModels(secrets, folder, AiAddresses.Real), new Containers(), new GitHubReleases(() => new SocketsHttpHandler { AllowAutoRedirect = false }), typeof(App).Assembly.GetName().Version!, TimeProvider.System) { CrashPath = new CrashFile(folder).Take() };
            shell.LookChosen += Show;
            var window = new MainWindow { DataContext = shell };
            desktop.MainWindow = window;
            if (desktop.Args?.Contains(Program.MeasureStartup) == true) ExitAfterFirstFrame(window, desktop);
            else window.Opened += (_, _) => Listen(folder, window, shell);
            _ = shell.Start(TerminalStart.Request);
            _ = Task.Run(store.DeleteLeftovers);
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static void Listen(AppFolder folder, MainWindow window, ShellViewModel shell)
    {
        var closed = new CancellationTokenSource();
        window.Closed += (_, _) => closed.Cancel();
        _ = Task.Run(() => OpenWindow.Listen(folder.Root, request => Dispatcher.UIThread.Post(() =>
        {
            window.ComeForward();
            _ = shell.Follow(request);
        }), closed.Token));
    }

    private void OnAbout(object? sender, EventArgs click)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window }) window.ShowAbout();
    }

    private void OnSettings(object? sender, EventArgs click)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window }) window.ShowSettings();
    }

    private void Show(Look look) => RequestedThemeVariant = look switch { Look.Light => ThemeVariant.Light, Look.Dark => ThemeVariant.Dark, _ => ThemeVariant.Default };

    private static void ExitAfterFirstFrame(MainWindow window, IClassicDesktopStyleApplicationLifetime desktop) =>
        window.Opened += (_, _) => window.RequestAnimationFrame(_ => window.RequestAnimationFrame(_ =>
        {
            Console.WriteLine($"startup-ms {Program.MillisecondsSinceStart():F0}");
            desktop.Shutdown();
        }));
}
