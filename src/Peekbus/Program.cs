using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Peekbus.Features.Ai;
using Peekbus.Features.Terminal;
using Peekbus.Platform;

namespace Peekbus;

internal static class Program
{
    public const string MeasureStartup = "--measure-startup";

    [STAThread]
    public static int Main(string[] args)
    {
        var from = Environment.CurrentDirectory;
        Environment.CurrentDirectory = AppContext.BaseDirectory;
        FindCommandLineTools();
        if (args.FirstOrDefault() is McpHost.Word or McpHost.EarlierSwitch)
        {
            McpHost.Run().GetAwaiter().GetResult();
            return 0;
        }
        if (!args.Contains(MeasureStartup) && TerminalStart.Finish(args, from) is { } answer) return answer;
        AppDomain.CurrentDomain.UnhandledException += (_, crash) =>
        {
            if (crash.ExceptionObject is Exception failure) new CrashFile(AppFolder.Default()).Save(failure, DateTimeOffset.Now);
        };
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static void FindCommandLineTools()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
        var missing = new[] { "/opt/homebrew/bin", "/usr/local/bin", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker/bin"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".orbstack/bin") }.Except(path.Split(':'));
        Environment.SetEnvironmentVariable("PATH", string.Join(':', missing.Prepend(path)));
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().UseFonts();

    public static AppBuilder UseFonts(this AppBuilder builder) => builder
        .With(new FontManagerOptions { DefaultFamilyName = "avares://Peekbus/Assets/Fonts#Instrument Sans" });

    public static double MillisecondsSinceStart()
    {
        using var process = Process.GetCurrentProcess();
        return (DateTime.Now - process.StartTime).TotalMilliseconds;
    }
}
