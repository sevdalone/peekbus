using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Peekbus.Features.Connections;
using Peekbus.Platform;

namespace Peekbus.Features.Terminal;

internal static partial class TerminalStart
{
    private const int ParentProcess = -1;
    private const int AnyProcess = -1;
    private const int Refused = 2;
    private const string BundleFolder = ".app/Contents/MacOS";

    public static OpenRequest? Request { get; private set; }

    public static int? Finish(string[] args, string from)
    {
        var words = args.Where(a => !a.StartsWith("-psn_", StringComparison.Ordinal)).ToArray();
        if (words is ["--help" or "-h"]) return Say(OpenRequest.Help, 0);
        var folder = AppFolder.Default();
        var (request, problem) = OpenRequest.Read(words, from, words.Length == 0 ? [] : ConnectionStore.Saved(folder));
        if (request is null) return Say(problem, Refused);
        if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(AnyProcess);
        if (OpenWindow.HandOver(folder.Root, request))
        {
            if (Bundle() is { } running) Run("/usr/bin/open", running);
            return 0;
        }
        if (Bundle() is { } bundle && !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("PEEKBUS_HOME") is null or ""
            && Run("/usr/bin/open", [bundle, .. words.Length == 0 ? Array.Empty<string>() : ["--args", request.Folder.Length > 0 ? request.Folder : request.Name]])) return 0;
        Request = request;
        return null;
    }

    private static string? Bundle() =>
        OperatingSystem.IsMacOS() && Path.GetDirectoryName(Environment.ProcessPath) is { } place && place.EndsWith(BundleFolder, StringComparison.Ordinal) ? place[..^"/Contents/MacOS".Length] : null;

    private static bool Run(string tool, params string[] words)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(tool, words));
            process?.WaitForExit();
            return process?.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    private static int Say(string text, int code)
    {
        if (OperatingSystem.IsWindows()) AttachConsole(ParentProcess);
        (code == 0 ? Console.Out : Console.Error).WriteLine(text);
        return code;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int process);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int process);
}
