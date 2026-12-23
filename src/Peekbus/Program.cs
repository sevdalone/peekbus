using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;

namespace Peekbus;

internal static class Program
{
    public const string MeasureStartup = "--measure-startup";

    [STAThread]
    public static int Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().UseFonts();

    public static AppBuilder UseFonts(this AppBuilder builder) => builder
        .With(new FontManagerOptions { DefaultFamilyName = "avares://Peekbus/Assets/Fonts#Instrument Sans" });

    public static double MillisecondsSinceStart()
    {
        using var process = Process.GetCurrentProcess();
        return (DateTime.Now - process.StartTime).TotalMilliseconds;
    }
}
