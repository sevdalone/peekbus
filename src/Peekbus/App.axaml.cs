using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Peekbus.Features.Ai;
using Peekbus.Features.Connections;
using Peekbus.Features.Shell;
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
            var account = new MicrosoftSignIn(folder);
            var secrets = SecretStore.ForThisSystem();
            var store = new ConnectionStore(folder, secrets, ConnectionStore.Using(account));
            var shell = new ShellViewModel(store, folder, new NamespaceFinder(account, () => new SocketsHttpHandler()), account, new AiModels(secrets, folder, AiAddresses.Real), TimeProvider.System);
            var window = new MainWindow { DataContext = shell };
            desktop.MainWindow = window;
            if (desktop.Args?.Contains(Program.MeasureStartup) == true) ExitAfterFirstFrame(window, desktop);
            _ = shell.Start();
            _ = Task.Run(store.DeleteLeftovers);
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void OnAbout(object? sender, EventArgs click)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window }) window.ShowAbout();
    }

    private static void ExitAfterFirstFrame(MainWindow window, IClassicDesktopStyleApplicationLifetime desktop) =>
        window.Opened += (_, _) => window.RequestAnimationFrame(_ => window.RequestAnimationFrame(_ =>
        {
            Console.WriteLine($"startup-ms {Program.MillisecondsSinceStart():F0}");
            desktop.Shutdown();
        }));
}
